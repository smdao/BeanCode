using BeanCode.Harness.Core.Events;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Tools;

namespace BeanCode.Harness.Core.Scheduling;

// Execution, response conversion, the persistence gate and completion
// (`attemptExecutionOfScheduledCalls`, `runConcurrently`, `executeSingleToolCall`, `_executeToolCallBody`, `checkAndNotifyCompletion`,
// `maybePersistLargeToolResult`; `core/coreToolScheduler.ts:5568-5805, 6029-7888, 7888-8247`).
public sealed partial class CoreToolScheduler
{
    private readonly record struct ScheduledEntry(int Slot, ScheduledToolCall Call);

    /// <summary>
    /// Runs every scheduled call: consecutive concurrency-safe calls (read, search, fetch, <c>agent</c>) in parallel up to the cap, everything
    /// else one at a time, in request order. Returns when nothing is left to run.
    /// </summary>
    private async Task AttemptExecutionOfScheduledCallsAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            List<ScheduledEntry> toExecute;
            lock (_gate)
            {
                // Something is still waiting (cannot happen here: approvals are answered one at a time before execution starts).
                if (_toolCalls.Any(call => call is not (ScheduledToolCall or CompletedToolCall)))
                {
                    return;
                }

                toExecute = [];
                for (var slot = 0; slot < _toolCalls.Count; slot++)
                {
                    if (_toolCalls[slot] is ScheduledToolCall scheduled)
                    {
                        toExecute.Add(new ScheduledEntry(slot, scheduled));
                    }
                }
            }

            if (toExecute.Count == 0)
            {
                return;
            }

            var batches = ToolConcurrency.PartitionByConcurrencySafety(
                toExecute,
                entry => ToolConcurrency.IsToolCallConcurrencySafe(entry.Call.Request.Name, entry.Call.Tool?.Kind, entry.Call.Request.Args));

            foreach (var batch in batches)
            {
                if (batch.Concurrent && batch.Calls.Count > 1)
                {
                    await RunConcurrentlyAsync(batch.Calls, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                foreach (var entry in batch.Calls)
                {
                    if (LaunchRefused(entry))
                    {
                        continue;
                    }

                    await ExecuteSingleToolCallAsync(entry.Slot, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// Asks the owner whether the call may be launched (<c>beforeToolLaunch</c>); a refusal — or a gate that throws — cancels the call as not
    /// started. Always asked from the one scheduling flow, in request order, and never under the lock.
    /// </summary>
    private bool LaunchRefused(ScheduledEntry entry)
    {
        if (_options.BeforeToolLaunch is not { } gate)
        {
            return false;
        }

        bool allowed;
        try
        {
            allowed = gate(entry.Call);
        }
        catch (Exception e)
        {
            Logger.Warn($"BeforeToolLaunch failed for {entry.Call.Request.CallId}: {e.Message}");
            allowed = false;
        }

        if (allowed)
        {
            return false;
        }

        SetCancelled(entry.Slot, SchedulerMessages.NotStarted, ToolExecutionStatus.NotStarted);
        return true;
    }

    /// <summary>
    /// Executes a concurrent batch with at most <see cref="ToolConcurrency.MaxToolConcurrency"/> calls in flight (read when the batch starts).
    /// The admission loop is upstream's: ask the owner for each call, admit it, and launch the admitted calls once the cap is reached — so
    /// every call that fits in flight is asked before any is launched. A <see cref="SemaphoreSlim"/> enforces the cap on the launched tasks
    /// themselves, whatever the bookkeeping does.
    /// </summary>
    private async Task RunConcurrentlyAsync(IReadOnlyList<ScheduledEntry> calls, CancellationToken cancellationToken)
    {
        var maxConcurrency = ToolConcurrency.MaxToolConcurrency();
        using var limiter = new SemaphoreSlim(maxConcurrency, maxConcurrency);
        var executing = new List<Task>();
        var admitted = new List<ScheduledEntry>();

        void LaunchAdmitted()
        {
            foreach (var entry in admitted)
            {
                // On the pool: a tool that blocks its thread synchronously must not stop its siblings from starting.
                executing.Add(Task.Run(() => ExecuteLimitedAsync(entry, limiter, cancellationToken), CancellationToken.None));
            }

            admitted.Clear();
        }

        foreach (var entry in calls)
        {
            if (LaunchRefused(entry))
            {
                continue;
            }

            admitted.Add(entry);
            if (executing.Count + admitted.Count >= maxConcurrency)
            {
                LaunchAdmitted();
                await Task.WhenAny(executing).ConfigureAwait(false);
                executing.RemoveAll(task => task.IsCompleted);
            }
        }

        LaunchAdmitted();
        await Task.WhenAll(executing).ConfigureAwait(false);
    }

    private async Task ExecuteLimitedAsync(ScheduledEntry entry, SemaphoreSlim limiter, CancellationToken cancellationToken)
    {
        await limiter.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await ExecuteSingleToolCallAsync(entry.Slot, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            limiter.Release();
        }
    }

    private async Task ExecuteSingleToolCallAsync(int slot, CancellationToken cancellationToken)
    {
        if (GetCall(slot) is not ScheduledToolCall { Invocation: not null, Tool: not null } scheduledCall)
        {
            return;
        }

        try
        {
            await ExecuteToolCallBodyAsync(slot, scheduledCall, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // A throw from the body's prelude must not leave the call 'scheduled' forever (completion would never see a final state). A call that
            // is already final is untouched (SetStatusInternal refuses it).
            var executing = GetCall(slot) is ExecutingToolCall;
            SetErrored(slot, SchedulerMessages.CreateErrorResponse(
                scheduledCall.Request,
                e,
                ErrorTypeOf(e) ?? ToolErrorType.UnhandledException,
                executing ? ToolExecutionStatus.Error : ToolExecutionStatus.NotStarted));
        }
    }

    private async Task ExecuteToolCallBodyAsync(int slot, ScheduledToolCall scheduledCall, CancellationToken cancellationToken)
    {
        var request = scheduledCall.Request;
        var invocation = scheduledCall.Invocation!;
        var tool = scheduledCall.Tool!;

        // 9. Cancelled before it started: the tool is never invoked.
        if (cancellationToken.IsCancellationRequested)
        {
            SetCancelled(slot, SchedulerMessages.CreateCancelledResponse(request, SchedulerMessages.CancelledBeforeExecution, ToolExecutionStatus.NotStarted));
            return;
        }

        // `Action`, not a delegate that touches the lock: it runs on the tool's thread and calls out to the host, so it takes no lock itself.
        Action<ToolResultDisplay>? liveOutput = tool.CanUpdateOutput ? chunk => OnLiveOutput(slot, request.CallId, chunk) : null;

        // TODO(port): S-95 the per-call execution timeout (createToolTimeoutResult) — skipped because it is experimental and off by default; the shell tool has its own timeout
        // TODO(port): S-68 exec/tool_search run under the code-mode tool-call runtime (runWithToolCallRuntime, dispatchCodeModeTool) — skipped because code mode is a non-goal
        // TODO(port): S-98 onToolExecutionStarted/onToolExecutionSettled lifecycle observers, the memory monitor and the sleep inhibitor around a run — skipped because they only feed host statistics and OS power management
        var executionStatus = ToolExecutionStatus.NotStarted;
        var executionSettled = false;
        try
        {
            if (!SetExecuting(slot))
            {
                return; // no longer scheduled (already final): nothing to run
            }

            executionStatus = ToolExecutionStatus.Error;

            var toolResult = await invocation.ExecuteAsync(cancellationToken, liveOutput).ConfigureAwait(false);
            ArgumentNullException.ThrowIfNull(toolResult);

            // A tool-produced timeout stays an error even if the batch is cancelled afterwards; any other result of a cancelled batch is a cancel.
            var isTimeout = toolResult.Error?.Type == ToolErrorType.ExecutionTimeout;
            var parentAbortedAtExecutionSettle = cancellationToken.IsCancellationRequested;
            var aborted = parentAbortedAtExecutionSettle && !isTimeout;
            var executionErrorType = toolResult.Error is { } resultError ? resultError.Type ?? ToolErrorType.Unknown : (ToolErrorType?)null;
            executionStatus = aborted
                ? ToolExecutionStatus.Cancelled
                : toolResult.Error is not null ? ToolExecutionStatus.Error : ToolExecutionStatus.Success;
            executionSettled = true;

            if (aborted)
            {
                // `execute()` returned a result, but that alone does not mean the work finished: a producer that signals interruption by returning
                // (the shell tool on a user cancel) says so, and what it reported of how far it got is kept.
                var interrupted = toolResult.InterruptedBeforeCompletion;
                SetCancelled(slot, SchedulerMessages.CreateCancelledResponse(
                    request,
                    interrupted ? SchedulerMessages.ToolCancelledBeforeCompletion : SchedulerMessages.ToolCancelledAfterCompletion,
                    executionStatus,
                    toolResult.PersistedOutputFiles,
                    interrupted && toolResult.LlmContent.IsString ? toolResult.LlmContent.Text : null));
                return;
            }

            // After post-processing the answer is only used when the token still says go (`cancelAfterPostProcessing`).
            bool CancelAfterPostProcessing(IReadOnlyList<string>? persistedOutputFiles)
            {
                if (!cancellationToken.IsCancellationRequested || (isTimeout && parentAbortedAtExecutionSettle))
                {
                    return false;
                }

                SetCancelled(slot, SchedulerMessages.CreateCancelledResponse(
                    request,
                    SchedulerMessages.ToolCancelledAfterCompletion,
                    executionStatus,
                    persistedOutputFiles));
                return true;
            }

            if (toolResult.Error is null)
            {
                await CompleteSuccessAsync(slot, scheduledCall, toolResult, executionStatus, CancelAfterPostProcessing).ConfigureAwait(false);
                return;
            }

            await CompleteFailureAsync(slot, scheduledCall, toolResult, toolResult.Error, executionErrorType, isTimeout, executionStatus, CancelAfterPostProcessing).ConfigureAwait(false);
        }
        catch (Exception executionError)
        {
            // The tool threw (or something after it did). It is a cancel when the batch was cancelled — the work did not finish — otherwise an error
            // carrying the exception's message; a structured error type survives.
            var executionThrew = !executionSettled && executionStatus != ToolExecutionStatus.NotStarted;
            var explicitErrorType = ErrorTypeOf(executionError);
            var executionTimedOut = executionThrew && explicitErrorType == ToolErrorType.ExecutionTimeout;
            var aborted = cancellationToken.IsCancellationRequested && !executionTimedOut;
            if (executionThrew)
            {
                executionStatus = aborted ? ToolExecutionStatus.Cancelled : ToolExecutionStatus.Error;
            }

            if (aborted)
            {
                SetCancelled(slot, SchedulerMessages.CreateCancelledResponse(
                    request,
                    executionThrew ? SchedulerMessages.ToolCancelledBeforeCompletion : SchedulerMessages.ToolCancelledAfterCompletion,
                    executionStatus));
                return;
            }

            SetErrored(slot, SchedulerMessages.CreateErrorResponse(request, executionError, explicitErrorType ?? ToolErrorType.UnhandledException, executionStatus));
        }
    }

    /// <summary>Live output of a running call: to the host first (outside any lock), then kept on the call for cancellation and snapshots.</summary>
    private void OnLiveOutput(int slot, string callId, ToolResultDisplay chunk)
    {
        if (_options.OutputUpdateHandler is { } handler)
        {
            try
            {
                handler(callId, chunk);
            }
            catch (Exception e)
            {
                Logger.Warn($"OutputUpdateHandler failed for {callId}: {e.Message}");
            }
        }

        // TODO(port): S-97 compactResultDisplayForInteractiveHistory (head/tail compaction of retained display text) — skipped because it only bounds memory of the interactive TUI's retained scheduler state
        SetLiveOutput(slot, chunk);
    }

    // ---- success --------------------------------------------------------------------------------------------------------------------

    private async Task CompleteSuccessAsync(
        int slot,
        ScheduledToolCall scheduledCall,
        ToolResult toolResult,
        ToolExecutionStatus executionStatus,
        Func<IReadOnlyList<string>?, bool> cancelAfterPostProcessing)
    {
        var request = scheduledCall.Request;
        var toolName = request.Name;
        var tool = scheduledCall.Tool!;

        // TODO(port): S-60 PostToolUse hook (additionalContext appended after truncation, shouldStop) and the combined second truncation pass — skipped because hooks are Phase 2
        // TODO(port): S-62 conditional-rule and skill activation reminders (extractToolFilePaths, matchAndConsume) appended to the result — skipped because skills and rules are Phase 3
        var content = toolResult.LlmContent;
        List<string>? persistedOutputFiles = toolResult.PersistedOutputFiles is { } existingFiles ? [.. existingFiles] : null;

        void MergePersisted(IReadOnlyList<string>? files)
        {
            if (files is null)
            {
                return;
            }

            persistedOutputFiles = [.. (persistedOutputFiles ?? []).Concat(files).Distinct(StringComparer.Ordinal)];
        }

        // Universal post-execution gate: persists an oversized result before anything else sees it.
        var gated = await MaybePersistLargeToolResultAsync(request.CallId, toolName, content, toolResult.OutputBudgetApplied, request.PromptId).ConfigureAwait(false);
        content = gated.Content;
        MergePersisted(gated.PersistedOutputFiles);

        // Model-facing truncation: the tool's own budget if it declares one, else the global threshold. A per-tool budget is character-only, so
        // the global LINE cap cannot undercut it (read_file's infinite budget pages itself; grep has a character budget).
        // `scheduledCall.Tool` was resolved from the CANONICAL name, so a legacy alias ('task') keeps its budget.
        var perToolMax = tool.MaxOutputChars;
        double? perToolLines = perToolMax is not null ? double.PositiveInfinity : null;
        try
        {
            var before = content;
            var truncated = await Truncation.TruncateLlmContentAsync(
                _config,
                toolName,
                content,
                new TruncationLimits { Threshold = perToolMax, Lines = perToolLines, Keep = tool.TruncateKeep },
                request.PromptId,
                request.CallId).ConfigureAwait(false);
            content = truncated.Content;
            MergePersisted(PersistedOutputFilesForTruncation(before, truncated));
        }
        catch (Exception e)
        {
            // A truncation or I/O failure never turns a successful call into an error: keep the content and warn.
            Logger.Warn($"TRUNCATION failed for {toolName}: {e.Message}");
        }

        int? contentLength = content.IsString ? content.Text!.Length : null;
        var responseParts = ToolResponse.ConvertToFunctionResponse(toolName, request.CallId, content);

        var successResponse = new ToolCallResponseInfo
        {
            CallId = request.CallId,
            ResponseParts = responseParts,
            ResultDisplay = toolResult.ReturnDisplay,
            Error = null,
            ErrorType = null,
            ExecutionStatus = executionStatus,
            ContentLength = contentLength,
            PersistedOutputFiles = persistedOutputFiles,
            TerminateTurn = toolResult.TerminateTurn,
        };

        if (cancelAfterPostProcessing(persistedOutputFiles))
        {
            return;
        }

        SetSucceeded(slot, successResponse);
    }

    /// <summary>
    /// <c>persistedOutputFilesForTruncation</c>: a written spill file is reusable; a changed-but-fileless body decided "no reusable file"
    /// (an empty list); an untouched body made no decision (null), so the gate may still persist it. Content is compared, not the output file,
    /// so a truncated-but-unsaved result (a disk-write failure returns a bounded preview) still counts as bounded.
    /// </summary>
    private static IReadOnlyList<string>? PersistedOutputFilesForTruncation(PartListUnion before, TruncationLlmResult truncated)
    {
        if (truncated.OutputFile is { } file)
        {
            return [file];
        }

        return ContentChanged(before, truncated.Content) ? [] : null;
    }

    private static bool ContentChanged(PartListUnion before, PartListUnion after) =>
        before.IsString != after.IsString
        || (before.IsString
            ? !string.Equals(before.Text, after.Text, StringComparison.Ordinal)
            : !ReferenceEquals(before.ToParts(), after.ToParts()));

    // ---- failure --------------------------------------------------------------------------------------------------------------------

    private async Task CompleteFailureAsync(
        int slot,
        ScheduledToolCall scheduledCall,
        ToolResult toolResult,
        ToolResultError error,
        ToolErrorType? executionErrorType,
        bool isTimeout,
        ToolExecutionStatus executionStatus,
        Func<IReadOnlyList<string>?, bool> cancelAfterPostProcessing)
    {
        var request = scheduledCall.Request;
        var toolName = request.Name;
        var canonicalName = CanonicalToolName(toolName);
        var operationalErrorMessage = error.Message;
        // TODO(port): S-60 PostToolUseFailure hook (additionalContext appended to the error) — skipped because hooks are Phase 2
        List<string>? errorPersistedOutputFiles = toolResult.PersistedOutputFiles is { } existingFiles ? [.. existingFiles] : null;

        if (isTimeout)
        {
            await CompleteTimeoutAsync(slot, scheduledCall, toolResult, operationalErrorMessage, errorPersistedOutputFiles, executionStatus, cancelAfterPostProcessing).ConfigureAwait(false);
            return;
        }

        // Oversized error text (a huge stderr) is persisted like an oversized result. A producer that sized its body itself, and whose error IS that
        // body, keeps it.
        var errorMessage = operationalErrorMessage;
        var errorGateThreshold = _config.TruncateToolOutputThreshold + SchedulerMessages.GateHeadroom;
        var errorBodyAlreadyBounded = toolResult.OutputBudgetApplied
            && toolResult.LlmContent.IsString
            && string.Equals(errorMessage, toolResult.LlmContent.Text, StringComparison.Ordinal);
        if (canonicalName != ToolNames.EXEC
            && errorMessage.Length > errorGateThreshold
            && !errorBodyAlreadyBounded
            && !Truncation.IsAlreadyTruncated(errorMessage))
        {
            var persistResult = await Truncation.PersistAndTruncateToolResultAsync(request.CallId, toolName, errorMessage, _config, request.PromptId).ConfigureAwait(false);
            errorMessage = persistResult.Content;
            errorPersistedOutputFiles = [.. (errorPersistedOutputFiles ?? []).Concat(persistResult.OutputFile is { } file ? [file] : []).Distinct(StringComparer.Ordinal)];
        }

        // The user-facing display is the error text unless the tool gave a richer (non-text) display.
        ToolResultDisplay? displayOverride = toolResult.ReturnDisplay is TextDisplay ? null : toolResult.ReturnDisplay;
        var errorResponse = SchedulerMessages.CreateErrorResponse(
            request,
            new InvalidOperationException(errorMessage),
            executionErrorType ?? ToolErrorType.Unknown,
            executionStatus,
            displayOverride,
            errorPersistedOutputFiles is null ? null : [.. errorPersistedOutputFiles.Distinct(StringComparer.Ordinal)]);

        if (cancelAfterPostProcessing(errorResponse.PersistedOutputFiles))
        {
            return;
        }

        SetErrored(slot, errorResponse);
    }

    /// <summary>
    /// A call that timed out inside its tool: an error, with the tool's own (bounded) output as the model-facing detail — the partial output of
    /// a shell command is what the model needs to adapt.
    /// </summary>
    private async Task CompleteTimeoutAsync(
        int slot,
        ScheduledToolCall scheduledCall,
        ToolResult toolResult,
        string operationalErrorMessage,
        List<string>? errorPersistedOutputFiles,
        ToolExecutionStatus executionStatus,
        Func<IReadOnlyList<string>?, bool> cancelAfterPostProcessing)
    {
        var request = scheduledCall.Request;
        var toolName = request.Name;
        var tool = scheduledCall.Tool!;

        // The generic gate stands down for a marked body; bound the detail at the producer's own declared budget instead (character-only).
        var markedProducerBudget = toolResult.OutputBudgetApplied ? tool.MaxOutputChars : null;
        PartListUnion timeoutContent;
        IReadOnlyList<string>? timeoutPersisted;
        if (markedProducerBudget is not null)
        {
            try
            {
                var truncated = await Truncation.TruncateLlmContentAsync(
                    _config,
                    toolName,
                    toolResult.LlmContent,
                    new TruncationLimits { Threshold = markedProducerBudget, Lines = double.PositiveInfinity, Keep = tool.TruncateKeep },
                    request.PromptId,
                    request.CallId).ConfigureAwait(false);
                timeoutContent = truncated.Content;
                timeoutPersisted = PersistedOutputFilesForTruncation(toolResult.LlmContent, truncated);
            }
            catch (Exception e)
            {
                Logger.Warn($"TRUNCATION (timeout detail) failed for {toolName}: {e.Message}");
                timeoutContent = toolResult.LlmContent;
                timeoutPersisted = null;
            }
        }
        else
        {
            var gated = await MaybePersistLargeToolResultAsync(request.CallId, toolName, toolResult.LlmContent, toolResult.OutputBudgetApplied, request.PromptId).ConfigureAwait(false);
            timeoutContent = gated.Content;
            timeoutPersisted = gated.PersistedOutputFiles;
        }

        var responseParts = ToolResponse.ConvertToFunctionErrorResponse(toolName, request.CallId, timeoutContent, operationalErrorMessage);
        var contentLength = 0;
        foreach (var part in responseParts)
        {
            if (part.FunctionResponse?.Response?["error"] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var text))
            {
                contentLength += text.Length;
            }
        }

        IReadOnlyList<string>? persisted = errorPersistedOutputFiles is null && timeoutPersisted is null
            ? null
            : [.. (errorPersistedOutputFiles ?? []).Concat(timeoutPersisted ?? []).Distinct(StringComparer.Ordinal)];

        if (cancelAfterPostProcessing(persisted))
        {
            return;
        }

        SetErrored(slot, new ToolCallResponseInfo
        {
            CallId = request.CallId,
            ResponseParts = responseParts,
            ResultDisplay = toolResult.ReturnDisplay,
            Error = new InvalidOperationException(operationalErrorMessage),
            ErrorType = ToolErrorType.ExecutionTimeout,
            ExecutionStatus = executionStatus,
            ContentLength = contentLength,
            PersistedOutputFiles = persisted,
        });
    }

    // ---- the persistence gate -------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>maybePersistLargeToolResult</c>: a result whose text exceeds the global threshold plus <see cref="SchedulerMessages.GateHeadroom"/> is
    /// written to disk and replaced by a <c>&lt;persisted-output&gt;</c> stub (size, sha256, a 2000-character preview). Stands down for a
    /// producer that sized its own body (<c>OutputBudgetApplied</c>), for the exempt tools (<c>read_file</c> pages itself), for empty text and
    /// for text that is already truncated. Media parts of a part list are kept next to the stub.
    /// </summary>
    internal async Task<(PartListUnion Content, IReadOnlyList<string>? PersistedOutputFiles)> MaybePersistLargeToolResultAsync(
        string callId,
        string toolName,
        PartListUnion content,
        bool outputBudgetApplied,
        string? promptId)
    {
        if (outputBudgetApplied)
        {
            return (content, null);
        }

        var canonicalName = CanonicalToolName(toolName);
        if (SchedulerMessages.GateExemptTools.Contains(canonicalName))
        {
            return (content, null);
        }

        var text = ExtractText(content);
        if (text.Length == 0 || (canonicalName != ToolNames.WEB_FETCH && Truncation.IsAlreadyTruncated(text)))
        {
            return (content, null);
        }

        var gateThreshold = _config.TruncateToolOutputThreshold + SchedulerMessages.GateHeadroom;
        if (text.Length <= gateThreshold)
        {
            return (content, null);
        }

        var result = await Truncation.PersistAndTruncateToolResultAsync(callId, toolName, text, _config, promptId).ConfigureAwait(false);
        PartListUnion returned = content.IsString
            ? result.Content
            : PartListUnion.From([new Part { Text = result.Content }, .. content.ToParts().Where(part => part.InlineData is not null)]);

        // TODO(port): S-65 tool-result size telemetry (logToolResultSize) — skipped because telemetry is a non-goal
        return (returned, result.OutputFile is { } file ? [file] : []);
    }

    /// <summary>The text the gate measures: a string, or the text of each part joined by a newline (<c>extractTextFromPartListUnion</c>).</summary>
    private static string ExtractText(PartListUnion content) =>
        content.IsString ? content.Text! : string.Join('\n', content.ToParts().Select(part => part.Text ?? string.Empty));

    // ---- completion -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>checkAndNotifyCompletion</c>: when every call is final, hands the calls (in request order) to
    /// <see cref="CoreToolSchedulerOptions.OnAllToolCallsComplete"/> — exactly once per batch — after clearing the state and the observers' list.
    /// </summary>
    private async Task CompleteAsync()
    {
        List<CompletedToolCall> completed;
        List<Task> releases;
        lock (_gate)
        {
            if (_toolCalls.Count == 0 || _toolCalls.Any(call => call is not CompletedToolCall))
            {
                return;
            }

            completed = [.. _toolCalls.Cast<CompletedToolCall>()];
            _toolCalls.Clear();
            _isFinalizing = true;
            releases = [.. _invocationReleases];
            _invocationReleases.Clear();
            EnqueueSnapshotLocked(); // the observers' list is empty from here on
        }

        // TODO(port): S-05 PostToolBatch hook and applyBatchOutputBudget (aggregate batch budget 200000) — skipped because Phase 1 has no batch budget machinery; results are sent as they are
        if (releases.Count > 0)
        {
            await Task.WhenAll(releases).ConfigureAwait(false);
        }

        // Observers have every snapshot up to the empty list BEFORE the completion callback, which may take a whole further turn (#9420), and see
        // the empty list once more after it.
        await FlushNotificationsAsync().ConfigureAwait(false);
        try
        {
            if (_options.OnAllToolCallsComplete is { } onComplete)
            {
                await onComplete(completed).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_gate)
            {
                EnqueueSnapshotLocked();
            }

            await FlushNotificationsAsync().ConfigureAwait(false);
        }
    }
}
