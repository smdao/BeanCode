using System.Runtime.ExceptionServices;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Providers;

namespace BeanCode.Harness.Core.Chat;

public sealed partial class LlmChat
{
    /// <summary>Everything one model request attempt needs (the parameters of <c>makeApiCallAndProcessStream</c>).</summary>
    private sealed record StreamAttempt(
        string Model,
        IReadOnlyList<Content> RequestContents,
        SendMessageParameters Parameters,
        string PromptId,
        IReadOnlyList<Part>? TransportContinuationPrefix,
        bool AcceptQuietToolResultCompletion,
        CancellationToken CancellationToken);

    /// <summary>
    /// Makes the API call with the HTTP-establishment retry and returns the processed stream. The task faults for an
    /// establishment failure (after the retry budget); failures while reading surface from the returned enumerator (D-01).
    /// </summary>
    private async Task<IAsyncEnumerator<GenerateContentResponse>> MakeApiCallAndProcessStreamAsync(StreamAttempt attempt)
    {
        var ct = attempt.CancellationToken;
        ct.ThrowIfCancellationRequested();

        var request = new GenerateContentParameters
        {
            Model = attempt.Model,
            Contents = attempt.RequestContents,
            Config = MergeConfig(attempt.Parameters.Config),
        };

        var stream = await HttpRetry.RetryWithBackoffAsync(
            () =>
            {
                ct.ThrowIfCancellationRequested();
                return _generator.GenerateContentStreamAsync(request, attempt.PromptId, ct);
            },
            _httpRetry,
            _delay,
            ct).ConfigureAwait(false);

        // TODO(port): S-89 abortableProviderStream (racing every provider read against the abort signal) — skipped because the C# generators honour the CancellationToken themselves (stream guards)
        // TODO(port): S-46 rejectDegradedPlaceholderResponse ("(request timeout)" fail-fast placeholder) — skipped because it is gateway-specific
        return ProcessStreamResponseAsync(attempt, stream).GetAsyncEnumerator();
    }

    private GenerateContentResponse CopyChunk(GenerateContentResponse source)
    {
        var copy = new GenerateContentResponse
        {
            ResponseId = source.ResponseId,
            ModelVersion = source.ModelVersion,
            CreateTime = source.CreateTime,
            UsageMetadata = source.UsageMetadata,
            Candidates = source.Candidates?.Select(c => new Candidate
            {
                Content = c.Content,
                FinishReason = c.FinishReason,
                FinishMessage = c.FinishMessage,
                Index = c.Index,
            }).ToList(),
        };
        if (StreamTransportRetry.IsFlushedToolCallPark(source))
        {
            StreamTransportRetry.MarkFlushedToolCallPark(copy);
        }

        return copy;
    }

    /// <summary>
    /// Processes one model response stream (<c>processStreamResponse</c>, <c>llm-chat.ts:7219-8165</c>): suppresses leaked
    /// protocol tags, normalises tool-call ids, defers the finish reason of a tool-result continuation until the stream was
    /// validated, validates the stream (an invalid one throws <see cref="InvalidStreamError"/> so the send loop retries),
    /// and pushes the model turn to history. A stream failure after a delivered tool call keeps the partial turn so the late
    /// <c>functionResponse</c> has a <c>functionCall</c> to pair with (the partial-push marker records where).
    /// </summary>
    private async IAsyncEnumerable<GenerateContentResponse> ProcessStreamResponseAsync(
        StreamAttempt attempt,
        IAsyncEnumerable<GenerateContentResponse> streamResponse)
    {
        var abortSignal = attempt.CancellationToken;
        var prefix = attempt.TransportContinuationPrefix;

        // Collect ALL parts of the model response (including thoughts).
        var allModelParts = new List<Part>();
        HashSet<string> usedToolCallIds;
        Content? currentUserTurn;
        lock (_state)
        {
            usedToolCallIds = ToolCallIdUtils.CollectToolCallIdsFromHistory(_history);
            currentUserTurn = _history.Count > 0 ? _history[^1] : null;
        }

        var rawToolCallIdsInCurrentTurn = new HashSet<string>(StringComparer.Ordinal);
        var reservedToolCallIds = new Dictionary<string, string>(StringComparer.Ordinal);
        UsageMetadata? usageMetadata = null;

        var hasToolCall = false;
        var hasFinishReason = false;
        // The first closed finish reason seen: a stream that fails after the model closed its answer can be accepted as complete.
        string? closedFinishReason = null;
        var protocolTagDetector = new ProtocolTagLeakDetector();
        var pendingProtocolParts = new List<Part>();
        var protocolTextWasSuppressed = false;
        var isToolResultContinuation = currentUserTurn is { Role: "user" } && currentUserTurn.Parts?.Any(p => p.FunctionResponse is not null) == true;
        string? deferredFinishReason = null;
        string? deferredFinishMessage = null;
        // Captured when the upstream stream throws mid-iteration (typical on weak networks): a partial assistant turn is still
        // built and pushed below before re-throwing, to keep tool_use/tool_result pairing intact across the failure.
        Exception? streamError = null;

        List<Part> TakePendingProtocolParts()
        {
            var parts = pendingProtocolParts;
            pendingProtocolParts = [];
            var released = new List<Part>();
            foreach (var part in parts)
            {
                if (released.Count > 0
                    && ModelResponseParts.IsValidNonThoughtTextPart(released[^1])
                    && ModelResponseParts.IsValidNonThoughtTextPart(part))
                {
                    released[^1] = released[^1] with { Text = released[^1].Text + part.Text };
                }
                else
                {
                    released.Add(part);
                }
            }

            return released;
        }

        // Processes one chunk (a private copy) and returns it when it is to be yielded.
        GenerateContentResponse? ProcessChunk(GenerateContentResponse sourceChunk)
        {
            var chunk = CopyChunk(sourceChunk);

            // Later usage-only chunks (no candidates) must not overwrite a finish reason that was already seen.
            hasFinishReason |= chunk.Candidates?.Any(c => !string.IsNullOrEmpty(c.FinishReason)) ?? false;
            closedFinishReason ??= chunk.Candidates
                ?.FirstOrDefault(c => c.FinishReason is not null && ModelResponseParts.ClosedFinishReasons.Contains(c.FinishReason))
                ?.FinishReason;
            // Mirror onto the instance: the tool-result deferral below strips the reason from the yielded chunk, and a failed
            // attempt never re-emits it, so the send loop's continuation veto would otherwise be blind to a close.
            _lastObservedClosedFinishReason ??= closedFinishReason;

            if (ModelResponseParts.IsValidResponse(chunk))
            {
                var candidate = chunk.Candidates is { Count: > 0 } candidates ? candidates[0] : null;
                var content = candidate?.Content;
                if (candidate is not null && !string.IsNullOrEmpty(candidate.FinishReason) && content?.Parts is null)
                {
                    protocolTagDetector.Finish();
                    if (protocolTagDetector.Leaked)
                    {
                        pendingProtocolParts = [];
                    }
                    else
                    {
                        var released = TakePendingProtocolParts();
                        if (released.Count > 0)
                        {
                            content = (content ?? new Content()) with { Role = content?.Role ?? "model", Parts = released };
                            candidate.Content = content;
                        }
                    }
                }

                if (candidate is not null && content?.Parts is { } contentParts)
                {
                    var outputParts = new List<Part>();
                    foreach (var part in contentParts)
                    {
                        if (isToolResultContinuation
                            && part.Thought != true
                            && part.Text is not null
                            && Utils.JsCompat.Trim(part.Text) == ModelResponseParts.EmptyContentPlaceholder)
                        {
                            continue;
                        }

                        if (part.Text is null || part.Thought == true)
                        {
                            if (pendingProtocolParts.Count > 0 || protocolTagDetector.Leaked)
                            {
                                pendingProtocolParts.Add(part);
                            }
                            else
                            {
                                outputParts.Add(part);
                            }

                            continue;
                        }

                        var text = protocolTagDetector.Accept(part.Text);
                        if (text.Length > 0)
                        {
                            if (pendingProtocolParts.Count > 0)
                            {
                                outputParts.AddRange(TakePendingProtocolParts());
                                outputParts.Add(part);
                            }
                            else
                            {
                                outputParts.Add(part with { Text = text });
                            }

                            continue;
                        }

                        pendingProtocolParts.AddRange(outputParts);
                        outputParts.Clear();
                        pendingProtocolParts.Add(part);
                        protocolTextWasSuppressed |= part.Text.Length > 0;
                    }

                    if (!string.IsNullOrEmpty(candidate.FinishReason))
                    {
                        protocolTagDetector.Finish();
                        if (protocolTagDetector.Leaked)
                        {
                            pendingProtocolParts = [];
                        }
                        else
                        {
                            outputParts.AddRange(TakePendingProtocolParts());
                        }
                    }

                    var normalized = ToolCallIdUtils.NormalizeModelToolCallIds(
                        outputParts,
                        usedToolCallIds,
                        rawToolCallIdsInCurrentTurn,
                        reservedToolCallIds);
                    candidate.Content = content with { Parts = normalized };

                    if (normalized.Any(p => p.FunctionCall is not null))
                    {
                        hasToolCall = true;
                    }

                    allModelParts.AddRange(normalized);
                }
            }

            // Token usage is kept for the deferred finish chunk only.
            // TODO(port): S-40 usage-driven token accounting (lastPromptTokenCount, route-scoped counts, telemetry) — skipped because compression and the context-window clamp are Phase 2
            if (chunk.UsageMetadata is not null)
            {
                usageMetadata = chunk.UsageMetadata;
            }

            if (isToolResultContinuation && chunk.Candidates is not null)
            {
                // Do not let consumers commit Finished before post-stream validation can reject a semantically empty continuation.
                foreach (var candidate in chunk.Candidates)
                {
                    if (!string.IsNullOrEmpty(candidate.FinishReason))
                    {
                        deferredFinishReason ??= candidate.FinishReason;
                        deferredFinishMessage ??= candidate.FinishMessage;
                        candidate.FinishReason = null;
                        // The message is replayed with the deferred reason at the end of the stream; keeping it here
                        // would ship a notice with no reason.
                        candidate.FinishMessage = null;
                    }
                }
            }

            return chunk.Candidates is not { Count: > 0 } || !protocolTextWasSuppressed || !protocolTagDetector.BlockingOutput
                ? chunk
                : null;
        }

        var source = streamResponse.GetAsyncEnumerator(abortSignal);
        try
        {
            while (true)
            {
                GenerateContentResponse? toYield;
                try
                {
                    if (!await source.MoveNextAsync().ConfigureAwait(false))
                    {
                        break;
                    }

                    toYield = ProcessChunk(source.Current);
                }
                catch (Exception e)
                {
                    streamError = e;
                    break;
                }

                if (toYield is not null)
                {
                    yield return toYield;
                }
            }
        }
        finally
        {
            await source.DisposeAsync().ConfigureAwait(false);

            // Cancellation can close the generator at a yield, skipping everything after this finally. Keep the delivered
            // partial in the history.
            if (abortSignal.IsCancellationRequested)
            {
                var parts = ModelResponseParts.ConsolidateModelResponseParts(allModelParts);
                ModelResponseParts.DropDanglingUnsignedTrailingThought(parts, hasToolCall);
                if (prefix is { Count: > 0 })
                {
                    // Cancellation keeps even unfinished reasoning; the success-only merge may drop it.
                    var text = ModelResponseParts.GetPlainTextFromParts(prefix);
                    var textIndex = parts.FindIndex(p => ModelResponseParts.IsPlainTextPart(p));
                    if (textIndex >= 0)
                    {
                        parts[textIndex] = parts[textIndex] with { Text = text + parts[textIndex].Text };
                    }
                    else
                    {
                        parts.Add(new Part { Text = text });
                    }
                }

                if (parts.Count > 0)
                {
                    HistoryAddPartial(new Content { Role = "model", Parts = parts });
                }
            }
        }

        if (abortSignal.IsCancellationRequested && streamError is not null)
        {
            ExceptionDispatchInfo.Capture(streamError).Throw();
        }

        abortSignal.ThrowIfCancellationRequested();

        GenerateContentResponse? pendingProtocolChunk = null;
        if (streamError is null
            && pendingProtocolParts.Count > 0
            && (hasToolCall || pendingProtocolParts.Any(p => p.FunctionCall is not null)))
        {
            protocolTagDetector.Finish();
            if (protocolTagDetector.Leaked)
            {
                pendingProtocolParts = [];
            }
            else
            {
                var parts = ToolCallIdUtils.NormalizeModelToolCallIds(
                    TakePendingProtocolParts(),
                    usedToolCallIds,
                    rawToolCallIdsInCurrentTurn,
                    reservedToolCallIds);
                hasToolCall |= parts.Any(p => p.FunctionCall is not null);
                allModelParts.AddRange(parts);
                pendingProtocolChunk = new GenerateContentResponse
                {
                    Candidates = [new Candidate { Content = new Content { Role = "model", Parts = parts } }],
                };
            }
        }

        var consolidatedHistoryParts = ModelResponseParts.ConsolidateModelResponseParts(allModelParts);

        // A thought episode can be flushed while still incomplete if the stream is cut off before its terminating
        // signature-only chunk arrives; trailing-only by design.
        ModelResponseParts.DropDanglingUnsignedTrailingThought(consolidatedHistoryParts, hasToolCall);

        static bool IsVisibleTextPart(Part part) => !string.IsNullOrEmpty(part.Text) && part.Thought != true;

        var thoughtText = Utils.JsCompat.Trim(string.Concat(consolidatedHistoryParts.Where(p => p.Thought == true).Select(p => p.Text)));
        var contentText = Utils.JsCompat.Trim(string.Concat(consolidatedHistoryParts.Where(IsVisibleTextPart).Select(p => p.Text)));

        // Completeness is a property of the turn, not of the attempt: on a continuation the delivered text lives in the prefix.
        // TODO(port): S-41 mergeDeliveredPrefix overlap de-dup — skipped because it is an output-quality refinement (concatenation here)
        var completedText = streamError is not null && prefix is not null
            ? ModelResponseParts.GetPlainTextFromParts(prefix) + contentText
            : contentText;
        var hasAnyContent = contentText.Length > 0 || thoughtText.Length > 0;
        var lacksVisibleToolResultProgress = isToolResultContinuation
            && (contentText.Length == 0 || contentText == ModelResponseParts.EmptyContentPlaceholder);

        // A failure that lands after the model already closed its answer (a gateway error frame pushed into an already-200
        // stream while the trailing metadata was absorbed) must not fail the turn: the answer is complete.
        if (streamError is not null
            && !hasToolCall
            && closedFinishReason is not null
            && completedText.Length > 0
            && hasAnyContent
            && !lacksVisibleToolResultProgress)
        {
            // Only a curated socket-level cut and a status-less upstream frame can be swallowed; anything else reached this
            // point because no recovery arm owns it, and nulling it would certify an outcome the turn did not have (a user
            // cancel would become a completion, a throttle would never reach the rate-limit retry).
            var trailingClassification = RetryErrorClassifier.Classify(streamError, new RetryErrorClassificationContext { ExtraRetryErrorCodes = _options.ExtraRateLimitCodes });
            if (StreamTransportRetry.IsRetryableStreamTransportError(trailingClassification)
                || StreamTransportRetry.IsRetryableStatuslessUpstreamError(trailingClassification))
            {
                Logger.Warn($"Accepting completed answer despite trailing stream failure. finishReason={closedFinishReason} error={streamError.Message}");
                streamError = null;
            }
        }

        // TODO(port): S-43 XML tool-call fallback (core/xml-tool-call-fallback.ts) — skipped because it is not in the spec; recommended first Phase-2 item for small local models

        if (streamError is null && protocolTagDetector.Leaked && !hasToolCall)
        {
            throw new InvalidStreamError("Model response started with leaked protocol tags.", InvalidStreamErrorType.PROTOCOL_TAG_LEAK);
        }

        // A stream is successful when there is a tool call (which can end without an explicit finish reason), or a finish
        // reason AND non-empty response or thought text. After a tool result a thought-only response does not advance the
        // agent, so it retries (#7039); once that budget is spent the quiet completion is accepted (#9026).
        var acceptedQuietToolResultCompletion = false;
        if (streamError is null && !hasToolCall && (!hasFinishReason || !hasAnyContent || lacksVisibleToolResultProgress))
        {
            if (!hasFinishReason)
            {
                throw new InvalidStreamError("Model stream ended without a finish reason.", InvalidStreamErrorType.NO_FINISH_REASON);
            }

            if (lacksVisibleToolResultProgress)
            {
                var truncatedAtMaxTokens = deferredFinishReason == FinishReason.MAX_TOKENS;
                // Only STOP is a complete, non-truncated, non-blocked quiet turn end: unknown fall-through values such as
                // FINISH_REASON_UNSPECIFIED fail closed instead of being accepted as an empty model turn.
                var unsupportedQuietFinishReason = deferredFinishReason != FinishReason.STOP;
                if (truncatedAtMaxTokens || unsupportedQuietFinishReason || !attempt.AcceptQuietToolResultCompletion)
                {
                    throw new InvalidStreamError(
                        "Model stream ended after a tool result without visible progress.",
                        truncatedAtMaxTokens
                            ? InvalidStreamErrorType.NO_TOOL_RESULT_PROGRESS_MAX_TOKENS
                            : InvalidStreamErrorType.NO_TOOL_RESULT_PROGRESS);
                }

                acceptedQuietToolResultCompletion = true;
                Logger.Warn("Accepting quiet post-tool-result completion after retry budget exhaustion (#9026)");
            }
            else
            {
                throw new InvalidStreamError("Model stream ended with empty response text.", InvalidStreamErrorType.NO_RESPONSE_TEXT);
            }
        }

        var willPersistToHistory = streamError is null || (hasToolCall && consolidatedHistoryParts.Count > 0);

        // Transport-continuation merge (issue #8094): the continuation's parts carry the resumed remainder only, so the
        // already-delivered prefix is folded back in before the history write. Success only: on a failure the parts must
        // keep matching the remainder-only partial that survives in history.
        if (streamError is null && prefix is not null)
        {
            consolidatedHistoryParts = ModelResponseParts.MergeDeliveredParts(prefix, consolidatedHistoryParts);
        }

        var acceptedTurnParts = new List<Part>(consolidatedHistoryParts);
        if (acceptedQuietToolResultCompletion && acceptedTurnParts.Count == 0)
        {
            acceptedTurnParts.Add(new Part { Text = ModelResponseParts.EmptyContentPlaceholder });
        }

        // TODO(port): S-03 chat recording of the assistant turn (recordAssistantTurn, pendingPartialAssistantRecord) — skipped because session recording is Phase 2

        // Mid-stream failure recovery (Race C): if the upstream stream threw AFTER a functionCall chunk was already yielded,
        // persist the partial assistant turn so the incoming user[functionResponse] has a matching model[tool_use] to pair
        // with. Plain-text partial turns are deliberately NOT persisted: a retry re-issues the prompt and a stale partial
        // would bias it or surface as duplicate output.
        if (streamError is not null)
        {
            if (willPersistToHistory)
            {
                HistoryAddPartial(new Content { Role = "model", Parts = consolidatedHistoryParts });
                Logger.Warn(
                    "[PARTIAL_PUSH] Persisting partial assistant turn for mid-stream error recovery (rolled back if retry succeeds, kept if the break is unretryable). "
                    + $"callIds={string.Join(',', consolidatedHistoryParts.Select(p => p.FunctionCall?.Id).Where(id => !string.IsNullOrEmpty(id)))} error={streamError.Message}");
            }

            ExceptionDispatchInfo.Capture(streamError).Throw();
        }

        HistoryAdd(new Content { Role = "model", Parts = acceptedTurnParts });

        // Persist before these synthetic yields: the consumer may cancel and close the generator right after a tool call.
        if (pendingProtocolChunk is not null)
        {
            yield return pendingProtocolChunk;
        }

        abortSignal.ThrowIfCancellationRequested();
        if (deferredFinishReason is not null)
        {
            yield return new GenerateContentResponse
            {
                Candidates = [new Candidate { FinishReason = deferredFinishReason, FinishMessage = deferredFinishMessage }],
                UsageMetadata = usageMetadata,
            };
        }
    }
}
