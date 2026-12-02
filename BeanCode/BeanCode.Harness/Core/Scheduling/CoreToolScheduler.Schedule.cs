using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Events;
using BeanCode.Harness.Core.Permissions;
using BeanCode.Harness.Core.Tools;
using BeanCode.Harness.Core.Utils;

namespace BeanCode.Harness.Core.Scheduling;

// Queueing, intake, validation and the permission flow (`schedule`, `_schedule`, `core/coreToolScheduler.ts:3102-4540`).
public sealed partial class CoreToolScheduler
{
    private sealed class QueuedRequest(IReadOnlyList<ToolCallRequestInfo> requests, CancellationToken cancellationToken)
    {
        public IReadOnlyList<ToolCallRequestInfo> Requests { get; } = requests;

        public CancellationToken CancellationToken { get; } = cancellationToken;

        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenRegistration Registration { get; set; }
    }

    /// <summary>
    /// Schedules a batch of calls and completes when the batch is final and <see cref="CoreToolSchedulerOptions.OnAllToolCallsComplete"/> has
    /// returned. While another batch is running the request queues (FIFO); a queued request whose token fires is removed and rejected with
    /// <see cref="OperationCanceledException"/> ("Tool call cancelled while in queue."), and one that arrives with an already cancelled token is
    /// rejected at once. Calls cancelled once running still complete the task normally: the cancelled calls are in the completion callback.
    /// </summary>
    /// <param name="requests">The calls, as the model asked for them; the scheduler clones the arguments and never changes these objects.</param>
    /// <param name="cancellationToken">Cancels the batch: queued, awaiting approval or running.</param>
    public Task ScheduleAsync(IReadOnlyList<ToolCallRequestInfo> requests, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requests);

        // TODO(port): S-02 captureHookExecutionOwner/runWithHookExecutionOwner/runtimeView/goal AsyncLocal contexts around schedule — skipped because explicit parameters replace them
        QueuedRequest? queued = null;
        lock (_gate)
        {
            if (_isScheduling || _isFinalizing)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return Task.FromException(new OperationCanceledException(SchedulerMessages.CancelledWhileInQueue, cancellationToken));
                }

                queued = new QueuedRequest([.. requests], cancellationToken);
                _requestQueue.Add(queued);
            }
            else
            {
                _isScheduling = true;
            }
        }

        if (queued is null)
        {
            return RunScheduleAsync(requests, cancellationToken);
        }

        // Registered outside the lock: a token that fires right now runs the callback inline, and the callback takes the lock.
        queued.Registration = cancellationToken.Register(
            static state =>
            {
                var (owner, request) = ((CoreToolScheduler, QueuedRequest))state!;
                owner.OnQueuedRequestCancelled(request);
            },
            (this, queued));
        return queued.Completion.Task;
    }

    private void OnQueuedRequestCancelled(QueuedRequest queued)
    {
        bool removed;
        lock (_gate)
        {
            removed = _requestQueue.Remove(queued);
        }

        if (removed)
        {
            queued.Completion.TrySetException(new OperationCanceledException(SchedulerMessages.CancelledWhileInQueue, queued.CancellationToken));
        }
    }

    /// <summary>
    /// Ends the busy period of a finished batch. When requests are queued the busy flag is handed to the next one WITHOUT ever being clear, so a
    /// request arriving right now cannot jump the queue.
    /// </summary>
    private void ReleaseBusyAndDrain()
    {
        QueuedRequest? next = null;
        lock (_gate)
        {
            _toolCalls.Clear();
            _invocationReleases.Clear();
            _isFinalizing = false;
            if (_requestQueue.Count > 0)
            {
                next = _requestQueue[0];
                _requestQueue.RemoveAt(0);
            }
            else
            {
                _isScheduling = false;
            }
        }

        if (next is null)
        {
            return;
        }

        // On the pool: a long queue of batches that finish synchronously must not recurse through this method.
        _ = Task.Run(() => RunQueuedAsync(next));
    }

    private async Task RunQueuedAsync(QueuedRequest queued)
    {
        queued.Registration.Dispose();
        try
        {
            await RunScheduleAsync(queued.Requests, queued.CancellationToken).ConfigureAwait(false);
            queued.Completion.TrySetResult();
        }
        catch (Exception e)
        {
            queued.Completion.TrySetException(e);
        }
    }

    private async Task RunScheduleAsync(IReadOnlyList<ToolCallRequestInfo> requests, CancellationToken cancellationToken)
    {
        // The busy flag is already ours (set under the lock by the caller).
        try
        {
            await ScheduleCoreAsync(requests, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseBusyAndDrain();
        }
    }

    private async Task ScheduleCoreAsync(IReadOnlyList<ToolCallRequestInfo> requests, CancellationToken cancellationToken)
    {
        // 1. Intake: duplicates dropped, arguments cloned, origin normalised, stale retry counters pruned.
        var intake = Intake(requests);
        if (intake.Count == 0)
        {
            return;
        }

        if (_retry.Count > 0)
        {
            _retry.PruneTo(new HashSet<string>(intake.Select(request => request.Name), StringComparer.Ordinal));
        }

        var added = false;
        try
        {
            // 2..6. Validation of every call (cancellation, deny rules, registry, truncation guard, build).
            var retryRecordedInBatch = new Dictionary<(string Tool, string Message), int>();
            var newCalls = new List<ToolCall>(intake.Count);
            foreach (var request in intake)
            {
                newCalls.Add(await ValidateRequestAsync(request, cancellationToken, retryRecordedInBatch).ConfigureAwait(false));
            }

            AddCalls(newCalls);
            added = true;

            // 7. L3 → L4 → L5, call by call, in request order. Approval questions are asked one at a time.
            for (var slot = 0; slot < newCalls.Count; slot++)
            {
                if (newCalls[slot] is ValidatingToolCall)
                {
                    await EvaluateAndApproveAsync(slot, cancellationToken).ConfigureAwait(false);
                }
            }

            // 8..9. Execution of everything that is scheduled.
            await AttemptExecutionOfScheduledCallsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // Nothing below may leave a call neither run nor reported: whatever is not final becomes an error, then the host hears about it.
            Logger.Warn($"Scheduling failed unexpectedly: {e.Message}");
            if (added)
            {
                FailNonFinalCalls(e);
                try
                {
                    await CompleteAsync().ConfigureAwait(false);
                }
                catch (Exception completionError)
                {
                    Logger.Warn($"Completion after a failed batch failed: {completionError.Message}");
                }
            }

            throw;
        }

        // 10. Completion: once, when every call is final.
        await CompleteAsync().ConfigureAwait(false);
    }

    private List<ToolCallRequestInfo> Intake(IReadOnlyList<ToolCallRequestInfo> requests)
    {
        // TODO(port): S-61 resolveToolCallBridgeRequest (tool_call wrapper requests resolved to their deferred target) — skipped because MCP and deferred tools are Phase 2
        // TODO(port): S-04 findPlanModeEntryBatchBoundaryIndex (the siblings of enter_plan_mode are skipped) — skipped because plan mode is Phase 3
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var intake = new List<ToolCallRequestInfo>(requests.Count);
        foreach (var request in requests)
        {
            // A repeated call id is dropped (the first one wins); an empty id is never a duplicate.
            if (!string.IsNullOrEmpty(request.CallId) && !seen.Add(request.CallId))
            {
                Logger.Debug($"dedupeRequestsByCallId: dropping duplicate callId={request.CallId} name={request.Name}");
                continue;
            }

            // Callers pass arguments that may alias the model-emitted functionCall part in chat history, so the scheduler works on its own copy
            // (trap T-04); a missing origin is the model's (trap T-01).
            intake.Add(request with
            {
                Args = request.Args is null ? [] : (JsonObject)request.Args.DeepClone(),
                ExecutionOrigin = request.ExecutionOrigin ?? ToolExecutionOrigin.Model,
            });
        }

        return intake;
    }

    private void AddCalls(IReadOnlyList<ToolCall> calls)
    {
        bool queued;
        lock (_gate)
        {
            _toolCalls.AddRange(calls);
            queued = EnqueueSnapshotLocked();
        }

        if (queued)
        {
            PumpNotifications();
        }
    }

    private void FailNonFinalCalls(Exception error)
    {
        int count;
        lock (_gate)
        {
            count = _toolCalls.Count;
        }

        for (var slot = 0; slot < count; slot++)
        {
            if (GetCall(slot) is { } call and not CompletedToolCall)
            {
                SetErrored(slot, SchedulerMessages.CreateErrorResponse(call.Request, error, ToolErrorType.UnhandledException, ToolExecutionStatus.NotStarted));
            }
        }
    }

    // ---- validation -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The kinds whose calls are refused when their arguments are known to be incomplete: they would write, remove or run something from partial
    /// data. <c>Execute</c> is included (A-31, which closed OQ-22): a shell command cut by the output limit or repaired by <c>JsonRepair</c> may be
    /// a prefix that means something else, so it never reaches the permission flow or the executor, even in YOLO or under an allow rule. Upstream
    /// guards <c>Edit</c> only (DEV-C65).
    /// </summary>
    private static bool IsTruncationGuardedKind(Kind kind) => kind is Kind.Edit or Kind.Delete or Kind.Move or Kind.Execute;

    private async Task<ToolCall> ValidateRequestAsync(
        ToolCallRequestInfo request,
        CancellationToken cancellationToken,
        Dictionary<(string Tool, string Message), int> retryRecordedInBatch)
    {
        IDeclarativeTool? resolvedTool = null;

        ToolCall Cancelled() => new CancelledToolCall
        {
            Request = request,
            Tool = resolvedTool,
            Response = SchedulerMessages.CreateCancelledResponse(request, SchedulerMessages.CancelledBeforeExecution, ToolExecutionStatus.NotStarted),
            DurationMs = 0,
        };

        ToolCall Errored(Exception error, ToolErrorType type) => new ErroredToolCall
        {
            Request = request,
            Tool = resolvedTool,
            Response = SchedulerMessages.CreateErrorResponse(request, error, type, ToolExecutionStatus.NotStarted),
            DurationMs = 0,
        };

        try
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Cancelled();
            }

            var canonicalName = CanonicalToolName(request.Name);

            // TODO(port): S-68 ToolMode.CodeModeOnly call-surface gate (isCodeModeToolCallAllowed) — skipped because code mode is a non-goal
            // TODO(port): S-98 legacy getPermissionsDeny() fallback when no PermissionManager exists — skipped because HarnessConfig has no such list; the PermissionManager is the only rule source
            // 3. A whole-tool deny rule disables the tool before it is even looked up.
            if (_options.PermissionManager is { } permissionManager)
            {
                var enabled = await permissionManager.IsToolEnabledAsync(canonicalName).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    return Cancelled();
                }

                if (!enabled)
                {
                    var matchingRule = permissionManager.FindMatchingDenyRule(new PermissionCheckContext { ToolName = canonicalName });
                    return Errored(new InvalidOperationException(SchedulerMessages.ToolPermissionDeclined(request.Name, matchingRule)), ToolErrorType.ExecutionDenied);
                }
            }

            // 4. The registry. An unknown name gets a "did you mean" suggestion (plan D-06).
            var tool = _registry.GetTool(canonicalName);
            resolvedTool = tool;
            if (cancellationToken.IsCancellationRequested)
            {
                return Cancelled();
            }

            if (tool is null)
            {
                var message = ToolSuggestion.GetToolNotFoundMessage(request.Name, _registry.GetAllToolNames());
                return Errored(new InvalidOperationException(message), ToolErrorType.ToolNotRegistered);
            }

            if (_options.IsToolExecutionAllowed is { } isAllowed && !isAllowed(tool.Name))
            {
                return Errored(new InvalidOperationException(SchedulerMessages.NotPermittedByToolPolicy(tool.Name)), ToolErrorType.ExecutionDenied);
            }

            // 5. Truncated or incomplete arguments never reach a tool that writes or runs (plan T-08/T-09, A-31): repaired JSON may be schema-valid and still
            // be partial content. The guard runs BEFORE validation and before any permission prompt; it is keyed on the fact, not on the diagnosis.
            if ((request.WasOutputTruncated || request.HadIncompleteArguments) && IsTruncationGuardedKind(tool.Kind))
            {
                var truncated = request.WasOutputTruncated;
                var shell = tool.Kind == Kind.Execute; // the file wording would tell the model to write a skeleton file: a shell variant exists (A-31)
                var rejectionMessage = (truncated, shell) switch
                {
                    (true, false) => SchedulerMessages.TruncationEditRejection,
                    (false, false) => SchedulerMessages.IncompleteArgsEditRejection,
                    (true, true) => SchedulerMessages.TruncationShellRejection,
                    (false, true) => SchedulerMessages.IncompleteArgsShellRejection,
                };
                var count = _retry.RecordInBatch(retryRecordedInBatch, request.Name, rejectionMessage);

                // The directive goes after the key was recorded: Record prunes the tool's other keys, so folding it into the key would reset the
                // count at the threshold. It must also match the cause: validation never ran, so the validation wording would misdiagnose it.
                var directive = (truncated, shell) switch
                {
                    (true, false) => SchedulerMessages.TruncationRetryLoopDirective,
                    (false, false) => SchedulerMessages.IncompleteArgsRetryLoopDirective,
                    (true, true) => SchedulerMessages.TruncationShellRetryLoopDirective,
                    (false, true) => SchedulerMessages.IncompleteArgsShellRetryLoopDirective,
                };
                var text = count >= SchedulerMessages.ValidationRetryLoopThreshold ? rejectionMessage + directive : rejectionMessage;
                return new ErroredToolCall
                {
                    Request = request,
                    Tool = tool,
                    Response = SchedulerMessages.CreateErrorResponse(
                        request,
                        new InvalidOperationException(text),
                        truncated ? ToolErrorType.OutputTruncated : ToolErrorType.InvalidToolParams,
                        ToolExecutionStatus.NotStarted),
                    DurationMs = 0,
                };
            }

            // TODO(port): S-60 the call's PreToolUse hook (runPreToolUse, replacement input, ask) — skipped because hooks are Phase 2
            // TODO(port): S-99 omni media-policy gate (evaluateMediaPolicyToolCall: lockedArguments/defaultArguments, fixed_policy pairing) — skipped because omni is a spec non-goal
            // 6. Build the invocation from a second copy: schema coercion mutates what it is given, and the request keeps the intake clone.
            // TODO(port): S-96 duck-typed setCallId/setPromptId/setCompletionNotificationEnabled on the invocation — skipped because no Phase-1 invocation reads them (the client-origin completion notification belongs to background shell, S-37)
            IToolInvocation? invocation = null;
            Exception? buildError = null;
            try
            {
                invocation = tool.Build((JsonObject)request.Args.DeepClone());
            }
            catch (Exception e)
            {
                buildError = e;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return Cancelled();
            }

            if (buildError is not null || invocation is null)
            {
                var rawMessage = buildError?.Message ?? "The tool produced no invocation.";

                // Guidance that matches the actual cause: only the first flag means the output token limit cut the arguments (#12970).
                var paramGuidance = request.WasOutputTruncated
                    ? SchedulerMessages.TruncationParamGuidance
                    : request.HadIncompleteArguments ? SchedulerMessages.IncompleteArgsParamGuidance : null;

                // Counts accumulate per (tool, raw message), so a different mistake on the same tool starts fresh.
                var count = _retry.RecordInBatch(retryRecordedInBatch, request.Name, rawMessage);
                Exception finalError = count >= SchedulerMessages.ValidationRetryLoopThreshold
                    ? new InvalidOperationException(rawMessage + SchedulerMessages.RetryLoopStopDirective)
                    : paramGuidance is not null
                        ? new InvalidOperationException($"{rawMessage} {paramGuidance}")
                        : buildError ?? new InvalidOperationException(rawMessage);
                return new ErroredToolCall
                {
                    Request = request,
                    Tool = tool,
                    Response = SchedulerMessages.CreateErrorResponse(request, finalError, ToolErrorType.InvalidToolParams, ToolExecutionStatus.NotStarted),
                    DurationMs = 0,
                };
            }

            // The call passed validation: its tool's counters start over.
            _retry.ClearForTool(request.Name);
            return new ValidatingToolCall { Request = request, Tool = tool, Invocation = invocation, StartTime = Now() };
        }
        catch (Exception e)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Cancelled();
            }

            return new ErroredToolCall
            {
                Request = request,
                Tool = resolvedTool,
                Response = SchedulerMessages.CreateErrorResponse(request, e, ErrorTypeOf(e) ?? ToolErrorType.UnhandledException, ToolExecutionStatus.NotStarted),
                DurationMs = 0,
            };
        }
    }

    /// <summary>The structured error type an exception carries (<c>StructuredToolError</c>), if any.</summary>
    private static ToolErrorType? ErrorTypeOf(Exception error) => error is StructuredToolError structured ? structured.ErrorType : null;

    // ---- L3 → L4 → L5 -----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The permission flow of one validated call. Ends in exactly one of: <c>error</c> (denied, plan-blocked, non-interactive, failure — the call
    /// never runs), <c>cancelled</c>, or <c>scheduled</c> (auto-approved or approved by the host). A call that throws anywhere in here fails CLOSED.
    /// </summary>
    private async Task EvaluateAndApproveAsync(int slot, CancellationToken cancellationToken)
    {
        if (GetCall(slot) is not ValidatingToolCall { Invocation: { } invocation, Tool: not null } validating)
        {
            return;
        }

        var request = validating.Request;
        var canonicalName = CanonicalToolName(request.Name);

        try
        {
            if (CancelPreExecutionIfAborted(slot, cancellationToken))
            {
                return;
            }

            // L3 → L4: the tool's own permission, then the rules.
            var flow = await PermissionFlow.EvaluatePermissionFlowAsync(
                _options.PermissionManager,
                _config.TargetDir,
                invocation,
                canonicalName,
                invocation.Params,
                cancellationToken).ConfigureAwait(false);
            if (CancelPreExecutionIfAborted(slot, cancellationToken))
            {
                return;
            }

            // L5. The mode is read once, after the flow, so an approval that switched it earlier in this batch applies to this call.
            var approvalMode = _config.ApprovalMode;
            var isPlanMode = approvalMode == ApprovalMode.Plan;
            // TODO(port): S-64 AUTO-mode classifier, protected-write guard and denial tracking (forceAutoReviewForAllow, evaluateAutoMode) — skipped because the classifier is not ported; Auto behaves exactly like Default (plan A-09)
            // TODO(port): S-63 plan-mode shell policy (evaluatePlanModeShellPolicy) — skipped because plan mode is Phase 3; a plan-mode shell call is judged by its confirmation type like any other

            if (flow.FinalPermission == PermissionDecision.Deny)
            {
                // A hard deny: security violation or an explicit rule. Nothing below can lift it, and the tool is never invoked.
                SetErrored(slot, SchedulerMessages.CreateErrorResponse(
                    request,
                    new InvalidOperationException(flow.DenyMessage ?? SchedulerMessages.ToolDenied(request.Name)),
                    ToolErrorType.ExecutionDenied,
                    ToolExecutionStatus.NotStarted));
                return;
            }

            if (flow.FinalPermission == PermissionDecision.Allow && !flow.RequiresUserInteraction)
            {
                SetScheduled(slot, ToolConfirmationOutcome.ProceedAlways);
                return;
            }

            if (!PermissionFlow.NeedsConfirmation(flow.FinalPermission, approvalMode, canonicalName, flow.RequiresUserInteraction))
            {
                // YOLO (never for an explicit interaction, never for ask_user_question).
                SetScheduled(slot, ToolConfirmationOutcome.ProceedAlways);
                return;
            }

            var details = await invocation.GetConfirmationDetailsAsync(cancellationToken).ConfigureAwait(false);
            if (CancelPreExecutionIfAborted(slot, cancellationToken))
            {
                return;
            }

            // Plan mode judges the tool's own confirmation shape.
            if (PermissionFlow.IsPlanModeBlocked(
                    isPlanMode,
                    canonicalName == ToolNames.EXIT_PLAN_MODE,
                    canonicalName == ToolNames.ASK_USER_QUESTION,
                    details,
                    canonicalName == ToolNames.ENTER_PLAN_MODE))
            {
                SetErrored(slot, SchedulerMessages.CreateErrorResponse(
                    request,
                    new InvalidOperationException(SchedulerMessages.PlanModeBlocked(request.Name)),
                    ToolErrorType.ExecutionDenied,
                    ToolExecutionStatus.NotStarted,
                    new TextDisplay(SchedulerMessages.PlanModeBlockedDisplay)));
                return;
            }

            // AUTO_EDIT approves edit-like and info confirmations — but never a call that needs an explicit interaction, never one a user
            // `ask` rule matched, never (plan A-10) an edit whose real target is outside the workspace, and never (plan A-32, tester finding V-01) an edit
            // of git's own metadata (`.git/config`, `.git/hooks/*`, ...): git runs commands named there (core.fsmonitor, diff.external, hooks) the next time anything
            // runs git. A path rule only, kept as defence in depth: git itself is never read-only (A-33), so every git command asks. These edits fall through to ask.
            // YOLO (approves everything that is not denied, as upstream) and an explicit allow rule never reach this branch and are unchanged.
            if (!flow.RequiresUserInteraction
                && !flow.PmForcedAsk
                && PermissionFlow.IsAutoEditApproved(approvalMode, details)
                && IsEditTargetInsideWorkspace(details)
                && !EditTargetIsGitMetadata(details))
            {
                SetScheduled(slot, ToolConfirmationOutcome.ProceedAlways);
                return;
            }

            // Nobody to ask: deny, and tell a headless host which approval mode would have let it run (plan A-12).
            if (!_config.Interactive || _options.ApprovalHandler is not { } approvalHandler)
            {
                SetErrored(slot, SchedulerMessages.CreateErrorResponse(
                    request,
                    new InvalidOperationException(SchedulerMessages.NonInteractiveDenied(request.Name)),
                    ToolErrorType.ExecutionDenied,
                    ToolExecutionStatus.NotStarted) with { ApprovalRequired = true });
                return;
            }

            if (CancelPreExecutionIfAborted(slot, cancellationToken))
            {
                return;
            }

            await AwaitApprovalAsync(slot, request, canonicalName, details, flow, approvalHandler, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                SetCancelled(slot, SchedulerMessages.CancelledByUser, ToolExecutionStatus.NotStarted);
                return;
            }

            // Errors from GetConfirmationDetails may carry a structured type (prior-read failures): keep it instead of UNHANDLED_EXCEPTION.
            SetErrored(slot, SchedulerMessages.CreateErrorResponse(request, e, ErrorTypeOf(e) ?? ToolErrorType.UnhandledException, ToolExecutionStatus.NotStarted));
        }
    }

    /// <summary>
    /// Whether an AUTO_EDIT approval may cover this confirmation: an <c>edit</c> confirmation only when its target — as the tool will resolve it
    /// (realpath of the nearest existing ancestor, symlinks followed, plan A-10/T-06) — is inside the workspace; any other type is not about a file
    /// the scheduler can judge. Both the path as given and its lexically normalised form must be inside, so no reading of a <c>..</c> after a
    /// symlink can be taken in the permissive direction. An empty or unresolvable path is outside (it asks).
    /// </summary>
    private bool IsEditTargetInsideWorkspace(ToolCallConfirmationDetails details)
    {
        if (details is not ToolEditConfirmationDetails edit)
        {
            return details.Type != "edit";
        }

        if (string.IsNullOrWhiteSpace(edit.FilePath) || edit.FilePath.Contains('\0'))
        {
            return false;
        }

        try
        {
            var resolved = PathUtils.ResolvePath(_config.TargetDir, edit.FilePath);
            var normalized = Path.GetFullPath(edit.FilePath, _config.TargetDir);
            return _config.Workspace.IsPathWithinWorkspace(resolved) && _config.Workspace.IsPathWithinWorkspace(normalized);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the edit target is git metadata (<see cref="GitMetadataPaths"/>, plan A-32): a <c>.git</c> component (directory, or the <c>.git</c> file of a
    /// linked worktree, any case) in the path as given, in its lexically normalised form, or in either realpath (symlinks followed, <c>..</c> after a link
    /// resolved against the link target) — the three views the tool or the file system may take, so none can hide the component. Anything that cannot be
    /// resolved counts as git metadata (it asks). Only <c>edit</c> confirmations are judged; the others are not about a file.
    /// </summary>
    private bool EditTargetIsGitMetadata(ToolCallConfirmationDetails details)
    {
        if (details is not ToolEditConfirmationDetails edit)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(edit.FilePath) || edit.FilePath.Contains('\0'))
        {
            return true;
        }

        try
        {
            var asGiven = PathUtils.ResolvePath(_config.TargetDir, edit.FilePath);
            var normalized = Path.GetFullPath(edit.FilePath, _config.TargetDir);
            return GitMetadataPaths.HasGitComponent(asGiven)
                || GitMetadataPaths.HasGitComponent(normalized)
                || GitMetadataPaths.HasGitComponent(PathUtils.RealpathNearestExisting(asGiven))
                || GitMetadataPaths.HasGitComponent(PathUtils.RealpathNearestExisting(normalized));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    // ---- approval -------------------------------------------------------------------------------------------------------------------

    private async Task AwaitApprovalAsync(
        int slot,
        ToolCallRequestInfo request,
        string canonicalName,
        ToolCallConfirmationDetails details,
        PermissionFlowResult flow,
        ApprovalHandler approvalHandler,
        CancellationToken cancellationToken)
    {
        // TODO(port): S-66 IDE diff (openIdeDiffIfEnabled), ModifyWithEditor and the inline modify flow — skipped because there is no editor integration
        // TODO(port): S-60 the PermissionRequest hook fired before the dialog and the permission_prompt notification hook — skipped because hooks are Phase 2
        // An ask rule or an explicit interaction requirement makes "always allow" meaningless: hide it. The handler sees a details record whose
        // OnConfirm does nothing — the scheduler runs the tool's own callback, once, after the answer (plan A-11).
        var shown = details with
        {
            HideAlwaysAllow = details.HideAlwaysAllow || flow.PmForcedAsk || flow.RequiresUserInteraction,
            OnConfirm = static (_, _) => Task.CompletedTask,
        };
        if (!SetAwaitingApproval(slot, shown))
        {
            return; // the call is already final (nothing to ask)
        }

        ToolApprovalResponse response;
        try
        {
            response = await AskAsync(approvalHandler, new ToolApprovalRequest { Request = request, ToolName = canonicalName, Details = shown }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                SetCancelled(slot, SchedulerMessages.CancelledByUser, ToolExecutionStatus.NotStarted);
            }
            else
            {
                // A handler that fails never approves.
                SetErrored(slot, SchedulerMessages.CreateErrorResponse(request, e, ErrorTypeOf(e) ?? ToolErrorType.UnhandledException, ToolExecutionStatus.NotStarted));
            }

            return;
        }

        // An abort wins over any answer.
        if (CancelPreExecutionIfAborted(slot, cancellationToken))
        {
            return;
        }

        // Plan A-11: proceed once, proceed always and cancel. Everything else (persistent rules, editor, restore, switch-to-default) is a cancel.
        // TODO(port): S-67 ProceedAlwaysProject/User/Server/Tool, ProceedOnceAndSwitchToDefault, RestorePrevious, ModifyWithEditor and autoApproveCompatiblePendingTools — skipped because persisting allow rules from model-supplied text is unsafe on a first-version shell parser (plan A-11)
        var outcome = response.Outcome is ToolConfirmationOutcome.ProceedOnce or ToolConfirmationOutcome.ProceedAlways or ToolConfirmationOutcome.Cancel
            ? response.Outcome
            : ToolConfirmationOutcome.Cancel;

        try
        {
            // The tool's own callback (edit/write: "always" switches the session to AUTO_EDIT), exactly once, and no permission rule is added.
            await details.OnConfirm(outcome, response.Payload).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                SetCancelled(slot, SchedulerMessages.CancelledByUser, ToolExecutionStatus.NotStarted);
            }
            else
            {
                SetErrored(slot, SchedulerMessages.CreateErrorResponse(request, e, ErrorTypeOf(e) ?? ToolErrorType.UnhandledException, ToolExecutionStatus.NotStarted));
            }

            return;
        }

        if (CancelPreExecutionIfAborted(slot, cancellationToken))
        {
            return;
        }

        if (outcome == ToolConfirmationOutcome.Cancel)
        {
            SetOutcome(slot, outcome);
            SetCancelled(slot, SchedulerMessages.CreateCancelledResponse(
                request,
                string.IsNullOrEmpty(response.Payload?.CancelMessage) ? SchedulerMessages.UserDidNotAllow : response.Payload!.CancelMessage!,
                ToolExecutionStatus.NotStarted));
            return;
        }

        SetScheduled(slot, outcome);
    }

    /// <summary>
    /// Asks the handler and returns its answer, or throws <see cref="OperationCanceledException"/> as soon as the token fires — even when the
    /// handler ignores the token or blocks (it runs on the pool so the scheduler can race it). A handler left behind is observed so its late
    /// failure is not unobserved.
    /// </summary>
    private static async Task<ToolApprovalResponse> AskAsync(ApprovalHandler handler, ToolApprovalRequest request, CancellationToken cancellationToken)
    {
        var asked = Task.Run(async () => await handler(request, cancellationToken).ConfigureAwait(false), CancellationToken.None);

        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), cancelled);
        var winner = await Task.WhenAny(asked, cancelled.Task).ConfigureAwait(false);
        if (winner != asked)
        {
            _ = asked.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw new OperationCanceledException(cancellationToken);
        }

        return await asked.ConfigureAwait(false);
    }
}
