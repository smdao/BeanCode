using System.Runtime.ExceptionServices;
using BeanCode.Harness.Core.Events;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Providers;
using BeanCode.Harness.Core.Utils;

namespace BeanCode.Harness.Core.Chat;

public sealed partial class LlmChat
{
    /// <summary>The per-send inputs the stream iterator needs.</summary>
    private sealed class SendRun(
        string model,
        SendMessageParameters parameters,
        string promptId,
        LlmChatSendOptions? options,
        List<Content> requestContents,
        CancellationToken cancellationToken)
    {
        public string Model { get; } = model;

        public SendMessageParameters Parameters { get; } = parameters;

        public string PromptId { get; } = promptId;

        public LlmChatSendOptions? Options { get; } = options;

        public List<Content> RequestContents { get; } = requestContents;

        public CancellationToken CancellationToken { get; } = cancellationToken;

        /// <summary>The recovery user turn currently in the history (MAX_TOKENS recovery), cleaned up if abandoned at a yield.</summary>
        public Content? ActiveRecoveryUser { get; set; }

        public int SuccessfulRecoveries { get; set; }

        /// <summary>Delivered text of a pending transport continuation, persisted if the send is cancelled between attempts.</summary>
        public IReadOnlyList<Part> PendingTransportPrefix { get; set; } = [];

        private int _released;

        /// <summary>True exactly once: the caller that gets it releases the send lock.</summary>
        public bool TryMarkReleased() => Interlocked.Exchange(ref _released, 1) == 0;
    }

    /// <summary>
    /// Sends a message to the model and returns the response as a stream of events. The returned task completes once the
    /// request is set up (the user content is in the history); the stream must be enumerated and disposed, because only
    /// then is the send lock released for the next send. A second send waits for the first one.
    /// </summary>
    /// <remarks>
    /// Order (<c>sendMessageStream</c>, <c>llm-chat.ts:3544-4380</c>): wait for the previous send → clear the partial-push
    /// marker → push the user content ONCE before any attempt → repair orphaned tool uses (after the push, so a user-supplied
    /// result closes the pair first) → request the curated history. Setup errors release the lock and roll the push back.
    /// </remarks>
    public async Task<IAsyncEnumerable<StreamEvent>> SendMessageStreamAsync(
        string model,
        SendMessageParameters parameters,
        string promptId,
        LlmChatSendOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(promptId);

        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var userContentAdded = false;
        var handedOver = false;
        try
        {
            ClearPendingPartialState();

            var userContent = HistoryCloning.Clone(new Content { Role = "user", Parts = [.. parameters.Message] });
            List<Content> requestContents;
            RepairResult inlineRepair;
            lock (_state)
            {
                _history.Add(userContent);
                userContentAdded = true;
                _userContentPushCount++;

                // Per-send orphan repair. Runs AFTER the user content lands so a user-supplied tool_result closes the pair
                // before anything is synthesized: model[functionCall] -> user[text] is rejected by Anthropic-compatible
                // providers.
                inlineRepair = HistoryRepair.RepairOrphanedToolUseTurns(_history, HistoryRepair.OrphanToolUseRepairReason);
                requestContents = CuratedHistory.ExtractCuratedHistory(_history);
            }

            if (inlineRepair.Injected.Count > 0)
            {
                Logger.Warn(
                    $"[REPAIR] sendMessageStream inline pass synthesized {inlineRepair.Injected.Count} functionResponse(s): "
                    + string.Join(", ", inlineRepair.Injected.Select(e => $"{e.Name}({e.CallId})")));
            }

            if (inlineRepair.DroppedDuplicates.Count > 0)
            {
                Logger.Warn(
                    $"[REPAIR] sendMessageStream inline pass dropped {inlineRepair.DroppedDuplicates.Count} duplicate functionResponse(s): "
                    + string.Join(", ", inlineRepair.DroppedDuplicates.Select(e => $"{e.Name}({e.CallId})")));
            }

            // TODO(port): S-40 manual plan-exit notices, auto/hard compression and the output window clamp before the push — skipped because compression is Phase 2
            // TODO(port): S-44 prepared requests (onPreparedRequest/preparedRequest), model-route resolution, goal permits and managed-session blocks — skipped because they belong to the hosted harness
            var run = new SendRun(model, parameters, promptId, options, requestContents, cancellationToken);
            var stream = new SendStream(RunSendAsync(run), () =>
            {
                if (run.TryMarkReleased())
                {
                    _sendGate.Release();
                }
            });
            handedOver = true;
            return stream;
        }
        catch when (!handedOver)
        {
            if (userContentAdded)
            {
                lock (_state)
                {
                    if (_history.Count > 0)
                    {
                        _history.RemoveAt(_history.Count - 1);
                    }

                    _userContentPushCount--;
                }
            }

            throw;
        }
        finally
        {
            if (!handedOver)
            {
                _sendGate.Release();
            }
        }
    }

    // ---- the send loop ------------------------------------------------------------------------------------------------------

    private async IAsyncEnumerable<StreamEvent> RunSendAsync(SendRun run)
    {
        var ct = run.CancellationToken;
        var model = run.Model;
        var parameters = run.Parameters;
        var requestContents = run.RequestContents;
        var options = _options;

        // TODO(port): S-88 sleep inhibitor (acquireSleepInhibitor), retry-wait observer notifications and retry/content-retry telemetry (logApiRetry, logContentRetry) — skipped because they are OS-specific, hosted or telemetry
        try
        {
            Exception? lastError = new InvalidOperationException("Request failed after all retries.");
            var rateLimitRetryCount = 0;
            var transientInvalidStreamRetryCount = 0;
            var protocolTagLeakRetryCount = 0;
            int TotalInvalidStreamRetryCount() => transientInvalidStreamRetryCount + protocolTagLeakRetryCount;
            var acceptQuietToolResultCompletionOnNextAttempt = false;

            // The armed attempt can be rescheduled by a competing retry path before its outcome is known; the rescheduled
            // attempt is still the last one the exhausted invalid-stream budget allows, so keep the one-shot quiet-completion
            // acceptance armed for it (#9026). Keyed to the transient bucket only: a tag-leak-only exhaustion must not arm.
            void RearmQuietAcceptanceIfBudgetSpent()
            {
                if (transientInvalidStreamRetryCount >= options.InvalidStreamTransientMaxRetries)
                {
                    acceptQuietToolResultCompletionOnNextAttempt = true;
                }
            }

            var streamReplayRetryCount = 0;

            // Continuation recovery for mid-stream socket closes (issue #7832). `transportContinuationText` accumulates every
            // plain-text chunk this send has already handed to callers across all attempts, so each attempt can show the model
            // its own visible output and ask it to resume instead of replaying (which would duplicate that output).
            var transportContinuationCount = 0;
            var transportContinuationText = string.Empty;
            List<Part> transportContinuationParts = [];
            List<Part> transportAttemptParts = [];
            List<Part> transportContinuationPrefix = [];
            var suppressNextRetryEvent = false;

            var classificationContext = new RetryErrorClassificationContext { ExtraRetryErrorCodes = options.ExtraRateLimitCodes };

            // Max output tokens escalation: when no user override is set and the model hits MAX_TOKENS, retry once with the
            // escalated limit.
            // TODO(port): S-40 the context-window clamp that sizes the first request and the escalated limit — skipped because compression and token accounting are Phase 2
            var maxTokensEscalated = false;
            var hasUserMaxTokensOverride = options.UserMaxOutputTokens is not null;
            var effectiveInitialMaxOutputTokens = parameters.Config?.MaxOutputTokens ?? options.DefaultOutputTokenCeiling;
            var escalatedLimit = options.EscalatedMaxTokens;
            var shouldEscalateMaxOutputTokens = effectiveInitialMaxOutputTokens < escalatedLimit;

            string? lastFinishReason = null;

            // Contents for the next attempt: identical to the request contents on every normal send; while a transport
            // continuation is pending it appends the two synthetic turns that carry the delivered output and the resume
            // instruction. Built per attempt and never written to the history, so the synthetic turns cannot leak into
            // durable history (unlike the MAX_TOKENS recovery loop, which has to route through history).
            List<Content> BuildAttemptContents() =>
                transportContinuationPrefix.Count > 0
                    ? [
                        .. requestContents,
                        new Content { Role = "model", Parts = [.. transportContinuationPrefix] },
                        Content.User(Part.FromText(RecoveryMessages.TransportContinuationMessage)),
                    ]
                    : requestContents;

            // Forget any in-flight continuation: every branch that re-sends the ORIGINAL request calls this, since those emit a
            // RETRY without `isContinuation` and the UI drops the delivered text on that event.
            void ResetTransportContinuation()
            {
                transportContinuationCount = 0;
                transportContinuationText = string.Empty;
                transportContinuationParts = [];
                transportAttemptParts = [];
                transportContinuationPrefix = [];
                run.PendingTransportPrefix = [];
            }

            // Fold the running attempt's text into the accumulated buffer. Called on the cut exit only.
            void FoldTransportAttemptText()
            {
                transportContinuationParts = ModelResponseParts.MergeDeliveredParts(
                    transportContinuationParts,
                    ModelResponseParts.ConsolidateModelResponseParts(transportAttemptParts));
                transportContinuationText = ModelResponseParts.GetPlainTextFromParts(transportContinuationParts);
                transportAttemptParts = [];
            }

            for (;;)
            {
                transportAttemptParts = [];
                var streamEstablished = false;
                var streamYieldedContentChunk = false;
                // A cut that already delivered a functionCall cannot be continued from (see the continuation gate below).
                var streamYieldedFunctionCall = false;

                if (suppressNextRetryEvent)
                {
                    // The branch that scheduled this attempt already emitted its own RETRY (and, if that was a fresh restart,
                    // already reset the continuation); resetting again would clear a continuation that is legitimately in flight.
                    suppressNextRetryEvent = false;
                }
                else if (rateLimitRetryCount > 0 || TotalInvalidStreamRetryCount() > 0 || streamReplayRetryCount > 0 || transportContinuationCount > 0)
                {
                    // A fresh-restart retry reaching this point means a branch that does not set the flag (rate limit,
                    // invalid stream) chose to re-send the original request.
                    ResetTransportContinuation();
                    yield return new RetryStreamEvent();
                }

                var acceptQuietToolResultCompletion = acceptQuietToolResultCompletionOnNextAttempt;
                acceptQuietToolResultCompletionOnNextAttempt = false;

                Exception? failure = null;
                IAsyncEnumerator<GenerateContentResponse>? stream = null;
                try
                {
                    stream = await MakeApiCallAndProcessStreamAsync(new StreamAttempt(
                        model,
                        BuildAttemptContents(),
                        parameters,
                        run.PromptId,
                        // Captured by value: the attempt records exactly the prefix BuildAttemptContents just asked the
                        // model to resume from, even if a later branch resets the continuation.
                        transportContinuationPrefix.Count > 0 ? [.. transportContinuationPrefix] : null,
                        acceptQuietToolResultCompletion,
                        ct)).ConfigureAwait(false);
                    streamEstablished = true;
                }
                catch (Exception e)
                {
                    failure = e;
                }

                if (failure is null)
                {
                    // The processor now owns cancellation persistence for this prefix.
                    run.PendingTransportPrefix = [];
                    lastFinishReason = null;
                    _lastObservedClosedFinishReason = null;

                    await using (stream)
                    {
                        while (true)
                        {
                            bool hasNext;
                            try
                            {
                                hasNext = await stream!.MoveNextAsync().ConfigureAwait(false);
                            }
                            catch (Exception e)
                            {
                                failure = e;
                                break;
                            }

                            if (!hasNext)
                            {
                                break;
                            }

                            var chunk = stream.Current;

                            // A parked tool-call finish the pipeline released on its error path, reaching an attempt this loop
                            // counts nothing delivered for and with no continuation in flight: the release was decided from the
                            // pipeline's own view of what it yielded, which includes chunks the protocol-tag suppression
                            // withheld. Counting it would flip the delivered flags and shut the replay gate that is in fact
                            // still open; forwarding it would dispatch a tool call over output the caller never saw. Drop it
                            // and let replay re-send.
                            if (StreamTransportRetry.IsFlushedToolCallPark(chunk)
                                && !streamYieldedContentChunk
                                && JsCompat.Trim(transportContinuationText).Length == 0)
                            {
                                continue;
                            }

                            if (ModelResponseParts.HasNonThoughtCandidateParts(chunk))
                            {
                                streamYieldedContentChunk = true;
                            }

                            // Mirror the visible text into the continuation buffer as it is yielded. Reading it back off the
                            // history is not an option on the transport path: processStreamResponse deliberately does NOT
                            // persist a text-only partial turn when the stream throws.
                            var chunkParts = chunk.Candidates is { Count: > 0 } cs ? cs[0].Content?.Parts : null;
                            if (chunkParts is not null)
                            {
                                transportAttemptParts.AddRange(chunkParts.Where(p => ModelResponseParts.IsPlainTextPart(p)));
                                if (chunkParts.Any(p => p.FunctionCall is not null))
                                {
                                    streamYieldedFunctionCall = true;
                                }
                            }

                            var finishReason = chunk.Candidates is { Count: > 0 } fcs ? fcs[0].FinishReason : null;
                            if (!string.IsNullOrEmpty(finishReason))
                            {
                                lastFinishReason = finishReason;
                            }

                            yield return new ChunkStreamEvent(chunk);
                        }
                    }

                    if (failure is null)
                    {
                        lastError = null;
                        // The merge itself happens inside ProcessStreamResponseAsync, before it writes the history turn;
                        // merging again here would risk double-applying it.
                        transportContinuationPrefix = [];
                        break;
                    }
                }

                // ---- the attempt failed ----
                lastError = failure;
                if (ct.IsCancellationRequested)
                {
                    ExceptionDispatchInfo.Capture(failure!).Throw();
                }

                // This attempt is over; fold what it delivered into the running buffer before any branch below reads it.
                FoldTransportAttemptText();

                // Rate-limit / throttling errors returned as stream content arrive as StreamContentError
                // (finish_reason="error_finish") carrying the throttling message. Classified once per failed attempt.
                var classification = RetryErrorClassifier.Classify(failure, classificationContext);

                // Permanent quota exhaustion can arrive mid-stream, bypassing the establishment retry. Fast-fail before the
                // rate-limit branch: its 429 code would otherwise schedule a 1-5 minute wait on an error that cannot succeed
                // until the reset time.
                if (ProviderErrors.IsQuotaExhaustedError(failure))
                {
                    Logger.Warn("Quota exhausted mid-stream, fast-failing");
                    throw new QuotaExhaustedException(ProviderErrors.FormatQuotaExhaustedMessage(failure), failure!);
                }

                var isRateLimit = RateLimit.IsRateLimitError(failure, options.ExtraRateLimitCodes);
                if (isRateLimit)
                {
                    if (rateLimitRetryCount < options.RateLimitMaxRetries)
                    {
                        // Discard any partial assistant turn from the failed attempt before scheduling the retry.
                        PopPendingPartialAssistantTurn();
                        rateLimitRetryCount++;
                        var delayMs = (int)RetryPolicy.GetRateLimitRetryDelayMs(
                            rateLimitRetryCount,
                            options.RateLimitInitialDelayMs,
                            options.RateLimitMaxDelayMs,
                            failure);
                        var message = ProviderErrors.ParseAndFormatApiError(failure!.Message);
                        Logger.Warn($"Rate limit retry scheduled attempt={rateLimitRetryCount} maxRetries={options.RateLimitMaxRetries} retryDelayMs={delayMs} reason={classification.Reason}");
                        var wait = new SkippableDelay(_delay, TimeSpan.FromMilliseconds(delayMs), ct);
                        ResetTransportContinuation();
                        yield return new RetryStreamEvent(RetryInfo: new RetryInfo
                        {
                            Message = message,
                            Attempt = rateLimitRetryCount,
                            MaxRetries = options.RateLimitMaxRetries,
                            DelayMs = delayMs,
                            SkipDelay = wait.Skip,
                        });
                        await wait.Task.ConfigureAwait(false);
                        RearmQuietAcceptanceIfBudgetSpent();
                        continue;
                    }

                    Logger.Warn($"Rate limit retry exhausted attempts={rateLimitRetryCount} maxRetries={options.RateLimitMaxRetries}");
                }

                // Computed above the recovery gates because a status-less upstream failure that is really an oversized-payload
                // rejection must not be re-sent: re-sending cannot shrink a request, and the continuation arm would re-send it
                // strictly larger.
                var contextOverflow = ProviderErrors.IsContextLengthExceeded(failure);
                var requestPayloadOverflow = ProviderErrors.IsRequestPayloadTooLarge(failure);

                // HTTP establishment failures already exhausted the establishment retry; only server errors raised while
                // reading the stream join the replay.
                var isServerStreamError = streamEstablished
                    && !isRateLimit
                    && classification.Kind is RetryErrorKind.Http or RetryErrorKind.SseProvider
                    && classification.Diagnosis == RetryErrorDiagnosis.Retryable
                    && classification.StatusCode is >= 500 and < 600;

                // The classes a cut may be resumed from: a curated socket-level failure, and a status-less upstream failure the
                // provider traced with its own request id (a gateway error frame pushed into an already-200 stream).
                var isContinuableStreamCut = StreamTransportRetry.IsRetryableStreamTransportError(classification)
                    || (StreamTransportRetry.IsRetryableStatuslessUpstreamError(classification) && !contextOverflow && !requestPayloadOverflow);

                // Replay admits one class more than continuation does: a server error raised while reading an established
                // stream (#11634) is worth re-sending from scratch, but is not a cut the model may be asked to resume.
                var isReplayableStreamError = isContinuableStreamCut || isServerStreamError;

                // Replay before any content (non-thought output) has reached callers. Thinking-only output does not block it:
                // such an attempt persists nothing, and the partial turn is popped wholesale below as defense in depth.
                // TODO(port): S-12 retractDeliveredOutputOnRetry (replaying even after delivered content) — skipped because it is for hosted harness consumers
                if (isReplayableStreamError
                    && !streamYieldedContentChunk
                    && JsCompat.Trim(transportContinuationText).Length == 0
                    && streamReplayRetryCount < options.ReplayMaxRetries)
                {
                    PopPendingPartialAssistantTurn();
                    streamReplayRetryCount++;
                    var delayMs = options.ReplayInitialDelayMs * streamReplayRetryCount;
                    Logger.Warn($"{(isServerStreamError ? "Server" : "Transport")} stream retry scheduled attempt={streamReplayRetryCount} maxRetries={options.ReplayMaxRetries} retryDelayMs={delayMs}");
                    yield return new RetryStreamEvent(RetryDiagnostics: RetryErrorClassifier.ToRetryDiagnostics(classification));
                    // A replay is a fresh restart, so anything a previous continuation staged must go.
                    ResetTransportContinuation();
                    suppressNextRetryEvent = true;
                    await _delay.DelayAsync(TimeSpan.FromMilliseconds(delayMs), ct).ConfigureAwait(false);
                    RearmQuietAcceptanceIfBudgetSpent();
                    continue;
                }

                // Continuation recovery (issue #7832). Once answer text has been delivered replaying is off the table (it would
                // duplicate what the caller has), but propagating is not the only alternative: keep the delivered text and ask
                // the model to continue from it, and signal the UI with `isContinuation` so it keeps its buffer.
                //
                // A cut that delivered a functionCall is excluded: injecting a user turn between a functionCall and its
                // functionResponse produces a sequence providers reject, and the scheduler's repair path already covers it.
                // A closed finish reason on an attempt that produced output of its own means that answer already completed
                // (or was definitively blocked) — there is nothing to resume and a continuation would only fabricate a tail.
                // MAX_TOKENS stays continuable: it marks a truncated answer.
                var attemptFinishReason = lastFinishReason ?? _lastObservedClosedFinishReason;
                var attemptClosedWithOwnOutput = attemptFinishReason is not null
                    && ModelResponseParts.ClosedFinishReasons.Contains(attemptFinishReason)
                    && streamYieldedContentChunk;
                var canContinueAfterTransportCut = isContinuableStreamCut
                    && !attemptClosedWithOwnOutput
                    && !streamYieldedFunctionCall
                    && JsCompat.Trim(transportContinuationText).Length > 0
                    && transportContinuationCount < options.ContinuationMaxRetries;
                if (canContinueAfterTransportCut)
                {
                    PopPendingPartialAssistantTurn();
                    transportContinuationCount++;
                    // Everything delivered so far, across earlier continuation attempts too: each attempt's own text was folded
                    // in at the failure above, so this carries no fragment twice.
                    transportContinuationPrefix = [.. transportContinuationParts];
                    run.PendingTransportPrefix = transportContinuationPrefix;
                    var delayMs = options.ReplayInitialDelayMs * transportContinuationCount;
                    Logger.Warn($"Transport stream continuation scheduled attempt={transportContinuationCount} maxRetries={options.ContinuationMaxRetries} retryDelayMs={delayMs} deliveredChars={transportContinuationText.Length}");
                    yield return new RetryStreamEvent(
                        RetryDiagnostics: RetryErrorClassifier.ToRetryDiagnostics(classification),
                        IsContinuation: true);
                    suppressNextRetryEvent = true;
                    await _delay.DelayAsync(TimeSpan.FromMilliseconds(delayMs), ct).ConfigureAwait(false);
                    RearmQuietAcceptanceIfBudgetSpent();
                    continue;
                }

                if (isReplayableStreamError)
                {
                    Logger.Warn(
                        $"{(isServerStreamError ? "Server" : "Transport")} stream retry not taken "
                        + $"decision={(attemptClosedWithOwnOutput ? "skipped_terminal_finish_reason" : streamYieldedContentChunk || JsCompat.Trim(transportContinuationText).Length > 0 ? "skipped_after_content" : "exhausted")} "
                        + $"attempts={streamReplayRetryCount} continuationAttempts={transportContinuationCount}");
                }

                if (contextOverflow || requestPayloadOverflow)
                {
                    // TODO(port): S-40 one-shot reactive compression on a context/payload overflow (and the 413 actionable message) — skipped because compression is Phase 2; the error propagates
                    Logger.Warn(requestPayloadOverflow ? "Request payload overflow; propagating the error to the caller." : "Context length exceeded; propagating the error to the caller.");
                    break;
                }

                if (failure is InvalidStreamError { Type: var invalidType }
                    && (invalidType == InvalidStreamErrorType.NO_TOOL_RESULT_PROGRESS_MAX_TOKENS
                        || (invalidType == InvalidStreamErrorType.NO_RESPONSE_TEXT && lastFinishReason == FinishReason.MAX_TOKENS))
                    && !maxTokensEscalated
                    && !hasUserMaxTokensOverride
                    && shouldEscalateMaxOutputTokens)
                {
                    // A truncated answer that never became visible: escalate the limit instead of burning the retry budget.
                    lastError = null;
                    lastFinishReason = FinishReason.MAX_TOKENS;
                    break;
                }

                if (failure is InvalidStreamError invalidStream)
                {
                    var isTagLeak = invalidStream.Type == InvalidStreamErrorType.PROTOCOL_TAG_LEAK;
                    var maxInvalidStreamRetries = isTagLeak ? options.InvalidStreamProtocolTagLeakMaxRetries : options.InvalidStreamTransientMaxRetries;
                    var invalidStreamRetryCount = isTagLeak ? protocolTagLeakRetryCount : transientInvalidStreamRetryCount;
                    if (invalidStreamRetryCount < maxInvalidStreamRetries)
                    {
                        PopPendingPartialAssistantTurn();
                        var nextInvalidStreamRetryCount = invalidStreamRetryCount + 1;
                        if (isTagLeak)
                        {
                            protocolTagLeakRetryCount = nextInvalidStreamRetryCount;
                        }
                        else
                        {
                            transientInvalidStreamRetryCount = nextInvalidStreamRetryCount;
                        }

                        RearmQuietAcceptanceIfBudgetSpent();
                        var delayMs = options.InvalidStreamInitialDelayMs * nextInvalidStreamRetryCount;
                        Logger.Warn($"Invalid stream [{invalidStream.Type}] (retry {nextInvalidStreamRetryCount}/{maxInvalidStreamRetries}). Waiting {delayMs / 1000.0}s before retrying...");
                        yield return new RetryStreamEvent();
                        await _delay.DelayAsync(TimeSpan.FromMilliseconds(delayMs), ct).ConfigureAwait(false);
                        continue;
                    }
                }

                break;
            }

            // Max output tokens: the stream finished with MAX_TOKENS and nothing overrides the limit → one escalated resend,
            // then up to MaxOutputRecoveryAttempts recovery turns while the last model turn has no functionCall.
            if (lastError is null
                && lastFinishReason == FinishReason.MAX_TOKENS
                && !maxTokensEscalated
                && !hasUserMaxTokensOverride)
            {
                maxTokensEscalated = true;
                string? recoveryFinishReason = lastFinishReason;
                var recoveryParams = parameters;

                if (shouldEscalateMaxOutputTokens)
                {
                    Logger.Info($"Output truncated at {effectiveInitialMaxOutputTokens} tokens. Escalating to {escalatedLimit} tokens.");
                    if (HistoryLast() is { Role: "model" })
                    {
                        lock (_state)
                        {
                            _history.RemoveAt(_history.Count - 1);
                        }
                    }

                    yield return new RetryStreamEvent(MaxOutputTokensEscalated: escalatedLimit);
                    var escalatedParams = parameters with
                    {
                        Config = (parameters.Config ?? new GenerateContentConfig()) with { MaxOutputTokens = escalatedLimit },
                    };
                    recoveryParams = escalatedParams;
                    recoveryFinishReason = null;
                    await foreach (var ev in StreamWithInvalidStreamRetriesAsync(
                        run,
                        () => (requestContents, escalatedParams, PopPendingPartialAssistantTurn),
                        new RetryStreamEvent()))
                    {
                        if (ev is ChunkStreamEvent chunkEvent && FinishReasonOf(chunkEvent.Value) is { } fr)
                        {
                            recoveryFinishReason = fr;
                        }

                        yield return ev;
                    }
                }
                else
                {
                    Logger.Info($"Output truncated at {effectiveInitialMaxOutputTokens} tokens; skipping no-op escalation to {escalatedLimit} tokens and running recovery.");
                }

                var recoveryCount = 0;
                while (recoveryFinishReason == FinishReason.MAX_TOKENS && recoveryCount < options.MaxOutputRecoveryAttempts)
                {
                    var lastEntry = HistoryLast();
                    var hasFunctionCall = lastEntry is { Role: "model" } && lastEntry.Parts?.Any(p => p.FunctionCall is not null) == true;
                    if (hasFunctionCall)
                    {
                        Logger.Info("Skipping recovery: truncated turn contains functionCall; deferring to tool scheduler fallback.");
                        break;
                    }

                    recoveryCount++;
                    Logger.Info($"Output still truncated after max_tokens handling. Recovery attempt {recoveryCount}/{options.MaxOutputRecoveryAttempts}.");
                    // TODO(port): S-41 the <previous_response_suffix> tail of the recovery message — skipped because it is an output-quality refinement
                    var recoveryUserContent = Content.User(Part.FromText(RecoveryMessages.OutputRecoveryMessage));
                    yield return new RetryStreamEvent(IsContinuation: true);
                    recoveryFinishReason = null;
                    var iterationParams = recoveryParams;

                    Exception? recoveryError = null;
                    await using (var recoveryStream = StreamWithInvalidStreamRetriesAsync(
                        run,
                        () =>
                        {
                            HistoryAdd(recoveryUserContent);
                            run.ActiveRecoveryUser = recoveryUserContent;
                            return (CuratedRequestContents(), iterationParams, RollbackRecoveryAttempt);
                        },
                        new RetryStreamEvent(IsContinuation: true)).GetAsyncEnumerator(ct))
                    {
                        while (true)
                        {
                            bool hasNext;
                            try
                            {
                                hasNext = await recoveryStream.MoveNextAsync().ConfigureAwait(false);
                            }
                            catch (Exception e)
                            {
                                recoveryError = e;
                                break;
                            }

                            if (!hasNext)
                            {
                                break;
                            }

                            var ev = recoveryStream.Current;
                            if (ev is ChunkStreamEvent chunkEvent && FinishReasonOf(chunkEvent.Value) is { } fr)
                            {
                                recoveryFinishReason = fr;
                            }

                            yield return ev;
                        }
                    }

                    if (recoveryError is null)
                    {
                        run.SuccessfulRecoveries++;
                        run.ActiveRecoveryUser = null;
                        continue;
                    }

                    if (recoveryError is LlmRequestPreparationError || ct.IsCancellationRequested)
                    {
                        ExceptionDispatchInfo.Capture(recoveryError).Throw();
                    }

                    RollbackRecoveryAttempt();
                    Logger.Warn($"Recovery attempt {recoveryCount} failed: {recoveryError.Message}");
                    yield return new ChunkStreamEvent(new GenerateContentResponse
                    {
                        Candidates = [new Candidate { Content = new Content { Role = "model", Parts = [] }, FinishReason = FinishReason.STOP }],
                    });
                    break;
                }
            }

            if (lastError is not null)
            {
                // TODO(port): S-42 model fallback chain on capacity errors (ModelFallbackEvent) — skipped because it needs multi-model config
                ExceptionDispatchInfo.Capture(lastError).Throw();
            }
        }
        finally
        {
            // Between attempts there is no response processor to save visible text.
            if (ct.IsCancellationRequested && run.PendingTransportPrefix.Count > 0)
            {
                HistoryAddPartial(new Content { Role = "model", Parts = [.. run.PendingTransportPrefix] });
            }

            // Also clean up a recovery abandoned at a yield, before its success counter advances. Preserve the continuation,
            // not its control prompt.
            var successfulRecoveries = run.SuccessfulRecoveries;
            lock (_state)
            {
                var recoveryIndex = run.ActiveRecoveryUser is { } active ? _history.FindIndex(c => ReferenceEquals(c, active)) : -1;
                if (recoveryIndex >= 0 && recoveryIndex == _history.Count - 1)
                {
                    _history.RemoveAt(_history.Count - 1);
                }
                else if (recoveryIndex >= 0 && recoveryIndex == _history.Count - 2 && _history[^1].Role == "model")
                {
                    successfulRecoveries++;
                }
            }

            if (successfulRecoveries > 0)
            {
                CoalesceRecoveryPairs(successfulRecoveries);
            }

            if (run.TryMarkReleased())
            {
                _sendGate.Release();
            }
        }
    }

    private static string? FinishReasonOf(GenerateContentResponse response)
    {
        var finishReason = response.Candidates is { Count: > 0 } candidates ? candidates[0].FinishReason : null;
        return string.IsNullOrEmpty(finishReason) ? null : finishReason;
    }

    private List<Content> CuratedRequestContents()
    {
        lock (_state)
        {
            return CuratedHistory.ExtractCuratedHistory(_history);
        }
    }

    /// <summary>
    /// Rolls back a failed recovery attempt: the partial model turn (marker or, best effort, the last model entry) and then
    /// the recovery user turn, so the history is as before the attempt.
    /// </summary>
    private void RollbackRecoveryAttempt()
    {
        lock (_state)
        {
            var expectedIdx = _pendingPartialAssistantTurnIndex;
            var lastIdx = _history.Count - 1;
            if (expectedIdx is not null && _history.Count > 0 && _history[lastIdx].Role == "model")
            {
                if (expectedIdx != lastIdx)
                {
                    Logger.Warn($"[RECOVERY_POP] Marker/last-index mismatch: marker={expectedIdx}, lastIdx={lastIdx}, historyLength={_history.Count}. Popping last entry as best-effort rollback.");
                }

                _history.RemoveAt(lastIdx);
                ClearPendingPartialStateLocked();
            }

            if (_history.Count > 0 && _history[^1].Role == "user")
            {
                _history.RemoveAt(_history.Count - 1);
            }
        }
    }

    /// <summary>
    /// One request attempt (or several) with its own invalid-stream retry budgets, for the MAX_TOKENS escalation and
    /// recovery sends (<c>streamWithInvalidStreamRetries</c>, <c>llm-chat.ts:5470-5570</c>): independent counters (tag leak
    /// versus transient), delay <c>InvalidStreamInitialDelayMs × count</c>, a bare retry event before each wait, and the last
    /// error rethrown once a budget is spent.
    /// </summary>
    private async IAsyncEnumerable<StreamEvent> StreamWithInvalidStreamRetriesAsync(
        SendRun run,
        Func<(List<Content> RequestContents, SendMessageParameters Parameters, Action Rollback)> buildAttempt,
        RetryStreamEvent retryEvent)
    {
        var ct = run.CancellationToken;
        var transientRetryCount = 0;
        var protocolTagLeakRetryCount = 0;
        var acceptQuietToolResultCompletionOnNextAttempt = false;

        for (;;)
        {
            var attemptState = buildAttempt();
            var acceptQuietToolResultCompletion = acceptQuietToolResultCompletionOnNextAttempt;
            acceptQuietToolResultCompletionOnNextAttempt = false;

            Exception? failure = null;
            IAsyncEnumerator<GenerateContentResponse>? stream = null;
            try
            {
                stream = await MakeApiCallAndProcessStreamAsync(new StreamAttempt(
                    run.Model,
                    attemptState.RequestContents,
                    attemptState.Parameters,
                    run.PromptId,
                    null,
                    acceptQuietToolResultCompletion,
                    ct)).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                failure = e;
            }

            if (failure is null)
            {
                await using (stream)
                {
                    while (true)
                    {
                        bool hasNext;
                        try
                        {
                            hasNext = await stream!.MoveNextAsync().ConfigureAwait(false);
                        }
                        catch (Exception e)
                        {
                            failure = e;
                            break;
                        }

                        if (!hasNext)
                        {
                            break;
                        }

                        yield return new ChunkStreamEvent(stream.Current);
                    }
                }

                if (failure is null)
                {
                    yield break;
                }
            }

            if (ct.IsCancellationRequested)
            {
                ExceptionDispatchInfo.Capture(failure!).Throw();
            }

            attemptState.Rollback();
            if (failure is not InvalidStreamError error)
            {
                ExceptionDispatchInfo.Capture(failure!).Throw();
                yield break;
            }

            var isTagLeak = error.Type == InvalidStreamErrorType.PROTOCOL_TAG_LEAK;
            var maxRetries = isTagLeak ? _options.InvalidStreamProtocolTagLeakMaxRetries : _options.InvalidStreamTransientMaxRetries;
            var retryCount = isTagLeak ? protocolTagLeakRetryCount : transientRetryCount;
            if (retryCount >= maxRetries)
            {
                ExceptionDispatchInfo.Capture(error).Throw();
            }

            var nextRetryCount = retryCount + 1;
            if (isTagLeak)
            {
                protocolTagLeakRetryCount = nextRetryCount;
            }
            else
            {
                transientRetryCount = nextRetryCount;
            }

            if (transientRetryCount >= _options.InvalidStreamTransientMaxRetries)
            {
                acceptQuietToolResultCompletionOnNextAttempt = true;
            }

            var delayMs = _options.InvalidStreamInitialDelayMs * nextRetryCount;
            Logger.Warn($"Invalid stream [{error.Type}] during output continuation (retry {nextRetryCount}/{maxRetries}). Waiting {delayMs / 1000.0}s before retrying...");
            yield return retryEvent;
            await _delay.DelayAsync(TimeSpan.FromMilliseconds(delayMs), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The stream a send returns: it can be enumerated once (the send loop owns the send lock, so a second pass must not re-run it) and
    /// disposing an enumerator that was never advanced releases the lock (a compiler-generated iterator skips its <c>finally</c> when
    /// it never started, which would wedge every later send).
    /// </summary>
    private sealed class SendStream(IAsyncEnumerable<StreamEvent> inner, Action releaseIfNeverStarted) : IAsyncEnumerable<StreamEvent>
    {
        private int _taken;

        public IAsyncEnumerator<StreamEvent> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _taken, 1) != 0)
            {
                throw new InvalidOperationException("A chat response stream can be enumerated only once.");
            }

            return new Enumerator(inner.GetAsyncEnumerator(cancellationToken), releaseIfNeverStarted);
        }

        private sealed class Enumerator(IAsyncEnumerator<StreamEvent> source, Action releaseIfNeverStarted) : IAsyncEnumerator<StreamEvent>
        {
            private bool _started;

            public StreamEvent Current => source.Current;

            public ValueTask<bool> MoveNextAsync()
            {
                _started = true;
                return source.MoveNextAsync();
            }

            public async ValueTask DisposeAsync()
            {
                try
                {
                    await source.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    if (!_started)
                    {
                        releaseIfNeverStarted();
                    }
                }
            }
        }
    }
}
