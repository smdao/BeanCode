using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Chat;
using BeanCode.Harness.Core.Diagnostics;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Json;
using BeanCode.Harness.Core.Providers;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>
/// Request building, the HTTP exchange and the stream stages of the OpenAI-compatible generator
/// (<c>core/openaiContentGenerator/pipeline.ts</c>, reduced to what Phase 1 needs: S-21 provider hooks, reasoning/extra_body
/// knobs, <c>response_format</c>, prompt caching, omni cache hygiene and telemetry are skipped).
/// </summary>
/// <remarks>
/// Stage 1 sends the request and validates the response; stage 2 converts every chunk, filters empty responses and merges the
/// finish chunk with a later usage chunk. <see cref="StreamGuards"/> wrap the chunk source in between. Never shares parser state
/// between requests: every call builds its own <see cref="RequestContext"/> (T-17).
/// </remarks>
public sealed class ContentGenerationPipeline
{
    /// <summary>Largest non-streamed response body accepted (T-19).</summary>
    public const int MaxResponseBodyBytes = 32 * 1024 * 1024;

    private static readonly DebugLogger Logger = DebugLogger.Create("OPENAI_PIPELINE");

    // Provider-specific keys that stand in for max_tokens on the wire (pipeline.ts PROVIDER_OUTPUT_BUDGET_KEYS).
    private static readonly string[] ProviderOutputBudgetKeys = ["max_completion_tokens", "max_new_tokens"];

    private static readonly HashSet<string> ReservedBodyKeys = new(StringComparer.Ordinal) { "model", "messages", "tools", "stream", "stream_options" };

    private readonly HttpClient _http;
    private readonly OpenAiGeneratorOptions _options;
    private readonly TimeProvider _time;
    private readonly Func<string>? _idFactory;
    private readonly SecretRedactor _redactor;
    private readonly Uri _endpoint;
    private readonly List<KeyValuePair<string, string>> _customHeaders = [];

    public ContentGenerationPipeline(HttpClient http, OpenAiGeneratorOptions options, Func<string>? idFactory = null, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);

        _http = http;
        _options = options;
        _idFactory = idFactory;
        _time = timeProvider ?? TimeProvider.System;

        if (!Uri.TryCreate(options.BaseUrl.TrimEnd('/') + "/chat/completions", UriKind.Absolute, out var endpoint)
            || endpoint.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("BaseUrl must be an absolute http or https URL.", nameof(options));
        }

        _endpoint = endpoint;

        // Plan A-14: a key is required unless the host is loopback. Only the host is ever named in the message.
        if (string.IsNullOrWhiteSpace(options.ApiKey) && !IsLoopbackHost(endpoint.Host))
        {
            throw new InvalidOperationException(
                $"An API key is required for the host '{endpoint.Host}'. Only localhost, 127.0.0.1 and [::1] may be used without one.");
        }

        if (options.ApiKey is { } key && (key.Contains('\r', StringComparison.Ordinal) || key.Contains('\n', StringComparison.Ordinal)))
        {
            throw new ArgumentException("The API key must not contain line breaks.", nameof(options));
        }

        var secrets = new List<string?> { options.ApiKey, endpoint.UserInfo.Length > 0 ? endpoint.UserInfo : null };
        foreach (var (name, value) in options.CustomHeaders ?? new Dictionary<string, string>())
        {
            ValidateHeader(name, value);
            _customHeaders.Add(new KeyValuePair<string, string>(name, value));
            secrets.Add(value);
        }

        _redactor = new SecretRedactor(secrets);
    }

    internal SecretRedactor Redactor => _redactor;

    /// <summary>Plan A-14: <c>localhost</c>, <c>127.0.0.1</c> and <c>[::1]</c>.</summary>
    public static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1" || host == "[::1]" || host == "::1";

    // ---- non-streaming ---------------------------------------------------------------------------------------------

    public async Task<GenerateContentResponse> ExecuteAsync(GenerateContentParameters request, string userPromptId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var context = CreateRequestContext(request, isStreaming: false);
        var body = BuildRequest(request, context, isStreaming: false);
        context.MaxOutputTokens = GetWireOutputBudget(body);

        // The whole non-streamed exchange (connect, response, body) runs under the request timeout, like the SDK's.
        using var timeoutCts = NewTimeoutCts();
        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            using var message = CreateHttpMessage(body, isStreaming: false);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, requestCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw await HttpErrorMapper.FromResponseAsync(response, _redactor, _time, requestCts.Token).ConfigureAwait(false);
            }

            var text = await ReadBodyAsync(response, requestCts.Token).ConfigureAwait(false);
            var completion = ParseCompletion(text, response);
            return OpenAIContentConverter.ConvertOpenAIResponseToLlm(completion, context);
        }
        catch (Exception e)
        {
            var mapped = HttpErrorMapper.FromException(e, cancellationToken, TimedOut(timeoutCts, cancellationToken), _options.RequestTimeout, _redactor);
            if (ReferenceEquals(mapped, e))
            {
                throw;
            }

            throw mapped;
        }
    }

    private ChatCompletion ParseCompletion(string text, HttpResponseMessage response)
    {
        if (!SafeJson.TryParse(text, out var node) || node is not JsonObject root)
        {
            throw new ApiException(
                _redactor.Redact(
                    $"The response was not a chat completion (HTTP {(int)response.StatusCode}, Content-Type: "
                    + $"{response.Content.Headers.ContentType?.MediaType ?? "unknown"}). Body prefix: "
                    + HttpErrorMapper.Sanitize(text.Length <= OpenAiConstants.NonSseBodyPrefixLimit ? text : text[..OpenAiConstants.NonSseBodyPrefixLimit])),
                (int)response.StatusCode)
            {
                RequestId = HttpErrorMapper.RequestIdOf(response),
            };
        }

        // Some gateways answer 200 with an error object.
        if (root["error"] is { } error && root["choices"] is null)
        {
            throw StreamErrorToException(error, HttpErrorMapper.RequestIdOf(response));
        }

        return ChatCompletion.FromJson(root);
    }

    // ---- streaming -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Stage 1: sends the request and validates the response; the task completes when the stream is established (D-01).
    /// Failures while establishing it fault the task; failures while reading surface from the enumeration.
    /// </summary>
    public async Task<IAsyncEnumerable<GenerateContentResponse>> ExecuteStreamAsync(
        GenerateContentParameters request,
        string userPromptId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var context = CreateRequestContext(request, isStreaming: true);
        var body = BuildRequest(request, context, isStreaming: true);
        context.MaxOutputTokens = GetWireOutputBudget(body);

        // TODO(port): S-87 request/chunk/response telemetry (reportOpenAiRequest/Chunk/Response), the wire-request capture context and runtime diagnostics — skipped because telemetry is a non-goal
        // TODO(port): S-21 required-thinking retry (isRequiredThinkingError) and omni delivery-cache invalidation on errors — skipped because they are provider-specific (omni is a non-goal)
        // TODO(port): S-20 retry of a media-bearing 400 with modalities degraded to placeholders — skipped because media parts are not ported

        // The request timeout (connect + first response) is its own source so a timeout can be told from a caller cancel,
        // and it is disarmed once the response is accepted: the stream guards own everything after that (T-13).
        var timeoutCts = NewTimeoutCts();

        // The per-request abort: cancelled when the stream completes, is abandoned, or a guard trips.
        var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        HttpResponseMessage? response = null;
        try
        {
            using var message = CreateHttpMessage(body, isStreaming: true);
            response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, requestCts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw await HttpErrorMapper.FromResponseAsync(response, _redactor, _time, requestCts.Token).ConfigureAwait(false);
            }

            // A non-SSE content type on a streaming request means the upstream (gateway/proxy) returned something other than
            // an event stream, for example a block page with HTTP 200: surface it now.
            var contentType = response.Content.Headers.ContentType?.ToString();
            if (!IsSseCompatibleContentType(contentType))
            {
                var prefix = await ReadBodyPrefixAsync(response, requestCts.Token).ConfigureAwait(false);
                throw new NonSseResponseError(contentType, (int)response.StatusCode, prefix, HttpErrorMapper.RequestIdOf(response));
            }

            timeoutCts.CancelAfter(Timeout.InfiniteTimeSpan);
            var stream = await response.Content.ReadAsStreamAsync(requestCts.Token).ConfigureAwait(false);
            return ProcessStreamAsync(response, stream, context, requestCts, timeoutCts, cancellationToken);
        }
        catch (Exception e)
        {
            var timedOut = TimedOut(timeoutCts, cancellationToken);
            try
            {
                requestCts.Cancel();
            }
            catch (AggregateException)
            {
                // cancellation callbacks must not mask the original failure
            }

            response?.Dispose();
            requestCts.Dispose();
            timeoutCts.Dispose();

            var mapped = HttpErrorMapper.FromException(e, cancellationToken, timedOut, _options.RequestTimeout, _redactor);
            if (ReferenceEquals(mapped, e))
            {
                throw;
            }

            throw mapped;
        }
    }

    /// <summary>
    /// Stage 2: reads the chunks under the stream guards, converts each, filters empty responses and merges the finish chunk
    /// with a later usage chunk. Cleans the request up when the stream completes or is abandoned.
    /// </summary>
    private async IAsyncEnumerable<GenerateContentResponse> ProcessStreamAsync(
        HttpResponseMessage response,
        Stream stream,
        RequestContext context,
        CancellationTokenSource requestCts,
        CancellationTokenSource timeoutCts,
        CancellationToken callerToken,
        [EnumeratorCancellation] CancellationToken enumeratorToken = default)
    {
        var state = new StreamState();
        var requestId = HttpErrorMapper.RequestIdOf(response);
        try
        {
            var idleMs = StreamGuardSettings.ResolveStreamIdleTimeoutMs(_options.StreamIdleTimeoutMs);
            var maxLifetimeMs = StreamGuardSettings.ResolveStreamMaxLifetimeMs(_options.StreamMaxLifetimeMs);

            // Two guards wrap the chunk stream (the request timeout only bounds connect + first response): the inactivity
            // watchdog aborts and surfaces a retryable ETIMEDOUT after `idleMs` without a chunk; the lifetime cap covers what
            // the watchdog cannot, a drip-fed stream that never completes (issue #8597). `<= 0` disables each guard.
            // TODO(port): S-86 GenerateContentParameters.continuationInFlight seeding ContentYielded — skipped because the chat layer's transport continuation (WP5) has no such request field yet
            var chunks = ReadChunksAsync(stream, requestId, requestCts.Token);
            var guarded = StreamGuards.WithGuardsAsync(chunks, idleMs, maxLifetimeMs, AbortRequest, callerToken, _time);

            await using var enumerator = guarded.GetAsyncEnumerator(enumeratorToken);
            var outputs = new List<GenerateContentResponse>();
            Exception? failure = null;
            while (true)
            {
                outputs.Clear();
                var hasNext = false;

                // C# forbids `yield` in a try with a catch (T-11): produce this step's responses inside, deliver them outside.
                try
                {
                    hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    if (hasNext)
                    {
                        ProcessChunk(enumerator.Current, context, state, outputs);
                    }
                    else if (state.Pending is { } parked && !state.FinishYielded)
                    {
                        // Stage 2d: a finish response still parked at the end (no usage chunk followed) is yielded now.
                        SettleParkedTruncationOverride(parked, context);
                        state.FinishYielded = true;
                        outputs.Add(parked);
                    }
                }
                catch (Exception e)
                {
                    failure = e;
                }

                foreach (var output in outputs)
                {
                    yield return output;
                }

                if (failure is not null || !hasNext)
                {
                    break;
                }
            }

            if (failure is null)
            {
                yield break;
            }

            // TODO(port): S-23 flushTrailingThinkingTag and the PROTOCOL_TAG_LEAK checks at stream end / on error (pending thinking-tag candidates, unclosed tagged thought) — skipped because the thinking-tag leak heuristics are provider-specific
            // A finish chunk parked for the usage merge must not be lost when the iterator throws before the trailing usage
            // chunk arrives: downstream completeness gates key on the finish reason to tell a completed answer from a cut
            // one. It sits below the InvalidStreamError rethrow and above the other rethrows so every recoverable class sees it.
            if (failure is not InvalidStreamError
                && state.Pending is { } pending
                && !state.FinishYielded
                && !callerToken.IsCancellationRequested)
            {
                // A parked finish carrying a functionCall stays parked only while nothing user-visible was delivered: the
                // converter emits functionCall parts only on the finish chunk, and releasing one here would shut the
                // transport replay gate that recovers exactly this cut. Once content was yielded that gate is shut anyway.
                var parkedHasToolCall = pending.Candidates?.Any(c => c.Content?.Parts?.Any(p => p.FunctionCall is not null) == true) == true;
                if (!parkedHasToolCall || state.ContentYielded)
                {
                    // Tag a released tool call so the send loop, which knows what actually reached the caller, can refuse to
                    // let it shut a replay gate that is in fact still open.
                    if (parkedHasToolCall)
                    {
                        StreamTransportRetry.MarkFlushedToolCallPark(pending);
                    }

                    SettleParkedTruncationOverride(pending, context);
                    state.FinishYielded = true;
                    yield return pending;
                }
            }

            ThrowStreamFailure(failure, callerToken, timeoutCts);
        }
        finally
        {
            // Abort the per-request controller once the stream is consumed or abandoned: releases the connection.
            try
            {
                requestCts.Cancel();
            }
            catch (AggregateException)
            {
                // ignore: cleanup must not throw
            }

            response.Dispose();
            requestCts.Dispose();
            timeoutCts.Dispose();
        }

        void AbortRequest()
        {
            try
            {
                requestCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // already cleaned up
            }
        }
    }

    internal sealed class StreamState
    {
        /// <summary>The finish response parked for merging with a later usage chunk.</summary>
        public GenerateContentResponse? Pending { get; set; }

        /// <summary>Set once the merged finish response was yielded, so trailing chunks never duplicate its function calls.</summary>
        public bool FinishYielded { get; set; }

        /// <summary>Whether user-visible content (a non-thought part) was yielded on this stream.</summary>
        public bool ContentYielded { get; set; }
    }

    /// <summary>Converts one chunk and applies stages 2b (empty filter) and 2c (finish/usage merging).</summary>
    private void ProcessChunk(ChatCompletionChunk chunk, RequestContext context, StreamState state, List<GenerateContentResponse> outputs)
    {
        // Detect API errors returned as stream content. Some providers return errors (e.g. TPM throttling) as a normal SSE
        // chunk with finish_reason="error_finish" and the error in delta.content, instead of a proper HTTP error status.
        if (chunk.Choices.Count > 0 && chunk.Choices[0].FinishReason == "error_finish")
        {
            var errorContent = chunk.Choices[0].Delta?.Content is { } content && content.Trim().Length > 0 ? content.Trim() : "Unknown stream error";
            throw new StreamContentError(_redactor.Redact(errorContent));
        }

        var response = OpenAIContentConverter.ConvertOpenAIChunkToLlm(chunk, context);

        // Stage 2b: filter empty responses to avoid downstream issues
        // TODO(port): S-11 preparation-only responses must pass the filter — skipped because tool-call preparation events are not ported
        var firstCandidate = response.Candidates is { Count: > 0 } candidates ? candidates[0] : null;
        if ((firstCandidate?.Content?.Parts?.Count ?? 0) == 0
            && string.IsNullOrEmpty(firstCandidate?.FinishReason)
            && response.UsageMetadata is null)
        {
            return;
        }

        // Stage 2c: handle chunk merging for providers that send finishReason and usageMetadata in separate chunks. Once the
        // merged finish response has been yielded, skip further merging so trailing chunks don't duplicate the function-call
        // parts carried by the finish chunk.
        if (state.FinishYielded)
        {
            // Finish already yielded: absorb any remaining usage metadata but do NOT yield another response.
            if (response.UsageMetadata is not null && state.Pending is { } yielded)
            {
                yielded.UsageMetadata = response.UsageMetadata;
            }

            return;
        }

        var shouldYield = HandleChunkMerging(response, state);
        if (!shouldYield)
        {
            return;
        }

        if (state.Pending is { } parked)
        {
            // Set before yielding, not after, so the error-path flush re-tests an accurate flag. The parked response stays
            // alive so late-arriving usage metadata can still be merged (see the FinishYielded block above).
            SettleParkedTruncationOverride(parked, context);
            state.FinishYielded = true;
            outputs.Add(parked);
        }
        else
        {
            state.ContentYielded |= HasNonThoughtCandidateParts(response);
            outputs.Add(response);
        }
    }

    /// <summary>
    /// Handles chunk merging for providers that send finishReason and usageMetadata separately (<c>handleChunkMerging</c>).
    /// When a finish chunk arrives it is held and every later chunk is merged into it, so the final response carries both
    /// the finish reason and the most up-to-date usage. Returns <c>true</c> when the response should be yielded.
    /// </summary>
    internal static bool HandleChunkMerging(GenerateContentResponse response, StreamState state)
    {
        var isFinishChunk = response.Candidates is { Count: > 0 } candidates && !string.IsNullOrEmpty(candidates[0].FinishReason);
        var pending = state.Pending;

        if (isFinishChunk)
        {
            if (pending is not null)
            {
                // Duplicate finish chunk (e.g. from OpenRouter providers that send two finish_reason chunks for tool calls).
                // The first finish response owns the candidates, including functionCall parts: merge only later usage.
                if (response.UsageMetadata is not null)
                {
                    pending.UsageMetadata = response.UsageMetadata;
                }

                if (!string.IsNullOrEmpty(response.ModelVersion))
                {
                    pending.ModelVersion = response.ModelVersion;
                }
            }
            else
            {
                state.Pending = response;
            }

            return false; // don't yield yet, wait for potential subsequent chunks to merge
        }

        if (pending is not null)
        {
            // We have a pending finish chunk: merge this chunk's data into it.
            state.Pending = new GenerateContentResponse
            {
                // Keep the finish reason from the previous chunk
                Candidates = pending.Candidates,
                UsageMetadata = response.UsageMetadata ?? pending.UsageMetadata,
                ResponseId = string.IsNullOrEmpty(response.ResponseId) ? pending.ResponseId : response.ResponseId,
                CreateTime = string.IsNullOrEmpty(response.CreateTime) ? pending.CreateTime : response.CreateTime,
                ModelVersion = string.IsNullOrEmpty(response.ModelVersion) ? pending.ModelVersion : response.ModelVersion,
            };
            return true; // yield the merged response
        }

        return true; // normal chunk
    }

    /// <summary>
    /// Settles a finish_reason rewrite the converter parked for want of usage evidence, immediately before the parked finish
    /// response is delivered (<c>settleParkedTruncationOverride</c>). Under <c>include_usage</c> the totals arrive on a later
    /// chunk that the merge folded in, so the merge is the first point the rewrite can be corroborated; the consumer only ever
    /// sees the settled reason (upstream issue 12970). Downgrade-only and one-shot: a provider-reported <c>length</c> is
    /// never rewritten.
    /// </summary>
    internal static void SettleParkedTruncationOverride(GenerateContentResponse response, RequestContext context)
    {
        var parked = context.PendingTruncationOverride;
        if (parked is null)
        {
            return;
        }

        context.PendingTruncationOverride = null;
        var candidate = response.Candidates is { Count: > 0 } candidates ? candidates[0] : null;
        if (candidate is null || candidate.FinishReason != FinishReason.MAX_TOKENS)
        {
            return;
        }

        var verdict = OpenAIContentConverter.CorroborateTruncationFromCompletionTokens(
            response.UsageMetadata?.CandidatesTokenCount,
            context.MaxOutputTokens);
        if (verdict == TruncationUsageVerdict.Disproved)
        {
            candidate.FinishReason = parked;

            // Same withdrawal as the converter's immediate branch, decided here because the usage totals arrived after the
            // finish chunk: the arguments were unterminated (that is why an override was parked), so the guard stays armed.
            if (candidate.Content?.Parts is { } parts)
            {
                candidate.Content = candidate.Content with
                {
                    Parts =
                    [
                        .. parts.Select(part => part.FunctionCall is { } call
                            ? part with { FunctionCall = call with { ArgumentsWereIncomplete = true } }
                            : part),
                    ],
                };
            }
        }

        Logger.Debug(
            $"Settled a parked truncation override: candidatesTokenCount={response.UsageMetadata?.CandidatesTokenCount?.ToString() ?? "null"} "
            + $"maxOutputTokens={context.MaxOutputTokens?.ToString() ?? "null"} verdict={verdict} downgraded={verdict == TruncationUsageVerdict.Disproved}");
    }

    private static bool HasNonThoughtCandidateParts(GenerateContentResponse response) =>
        response.Candidates?.Any(c => c.Content?.Parts?.Any(p => p.Thought != true) == true) == true;

    private void ThrowStreamFailure(Exception failure, CancellationToken callerToken, CancellationTokenSource timeoutCts)
    {
        switch (failure)
        {
            case InvalidStreamError:
                break;

            // Re-throw StreamContentError so the retry logic of the chat layer (TPM throttling) can handle it.
            case StreamContentError:
                break;

            // Both stream guards share the ETIMEDOUT code and the same retry path (issue #8597): bypass the HTTP mapper so
            // callers keep the dedicated types and their idle/chunk/lifetime numbers.
            case StreamInactivityTimeoutError or StreamLifetimeExceededError:
                Logger.Warn(
                    failure is StreamLifetimeExceededError lifetime
                        ? $"OpenAI stream lifetime cap exceeded: chunksReceived={lifetime.ChunksReceived} wallClockMs={lifetime.StreamLifetimeMs:0} maxLifetimeMs={lifetime.MaxLifetimeMs}"
                        : $"OpenAI stream inactivity timeout: {failure.Message[..Math.Min(failure.Message.Length, 120)]}");
                break;

            default:
                var mapped = HttpErrorMapper.FromException(failure, callerToken, TimedOut(timeoutCts, callerToken), _options.RequestTimeout, _redactor);
                if (!ReferenceEquals(mapped, failure))
                {
                    throw mapped;
                }

                break;
        }

        ExceptionDispatchInfo.Capture(failure).Throw();
    }

    /// <summary>Reads SSE events as chunks until <c>[DONE]</c>; an <c>error</c> object in a chunk becomes an <see cref="ApiException"/>.</summary>
    private async IAsyncEnumerable<ChatCompletionChunk> ReadChunksAsync(
        Stream body,
        string? requestId,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // TODO(port): S-28 SSE comment `HTTP_STATUS/nnn` status extraction — skipped because it is provider-specific
        await foreach (var sse in SseReader.ReadAsync(body, cancellationToken).ConfigureAwait(false))
        {
            if (sse.Comment is not null || sse.Data.Length == 0)
            {
                continue;
            }

            if (sse.Data.StartsWith("[DONE]", StringComparison.Ordinal))
            {
                yield break;
            }

            if (!SafeJson.TryParse(sse.Data, out var node) || node is not JsonObject chunk)
            {
                var prefix = sse.Data.Length <= 200 ? sse.Data : sse.Data[..200] + "...";
                throw new ApiException(_redactor.Redact($"Could not parse a stream chunk as a JSON object: {HttpErrorMapper.Sanitize(prefix)}"))
                {
                    RequestId = requestId,
                };
            }

            if (chunk["error"] is { } error && (chunk["choices"] is null || error is JsonObject))
            {
                throw StreamErrorToException(error, requestId);
            }

            yield return ChatCompletionChunk.FromJson(chunk);
        }
    }

    /// <summary>An <c>error</c> object found in a stream chunk or a 200 body.</summary>
    private ApiException StreamErrorToException(JsonNode error, string? requestId)
    {
        string? message = null;
        string? code = null;
        int? status = null;
        if (error is JsonObject obj)
        {
            message = WireJson.Text(obj["message"]);
            code = ScalarText(obj["code"]) ?? ScalarText(obj["type"]);
            var numeric = WireJson.Integer(obj["code"]) ?? WireJson.Integer(obj["status"]) ?? WireJson.Integer(obj["status_code"]);
            if (numeric is >= 100 and <= 599)
            {
                status = (int)numeric;
            }
        }
        else if (error is JsonValue value && value.TryGetValue<string>(out var text))
        {
            message = text;
        }

        var shown = string.IsNullOrWhiteSpace(message) ? error.ToJsonString() : message;
        return new ApiException(_redactor.Redact(HttpErrorMapper.Sanitize(shown)), status)
        {
            RequestId = requestId,
            ProviderCode = code is null ? null : _redactor.Redact(HttpErrorMapper.Sanitize(code)),
            ProviderMessage = message is null ? null : _redactor.Redact(HttpErrorMapper.Sanitize(message)),
        };

        static string? ScalarText(JsonNode? node) => node switch
        {
            JsonValue v when v.TryGetValue<string>(out var s) => s.Length > 0 ? s : null,
            JsonValue v => v.ToJsonString(),
            _ => null,
        };
    }

    // ---- request building ------------------------------------------------------------------------------------------

    private RequestContext CreateRequestContext(GenerateContentParameters request, bool isStreaming) => new()
    {
        Model = string.IsNullOrEmpty(request.Model) ? _options.Model : request.Model,
        SplitToolMedia = _options.SplitToolMedia,
        ToolResultContentFormat = _options.ToolResultContentFormat,
        TaggedThinkingTags = _options.TaggedThinkingTags,

        // A fresh parser per stream: sharing one across concurrent streams interleaves their tool-call buffers (T-17).
        ToolCallParser = isStreaming ? new StreamingToolCallParser() : null,
        TaggedThinkingParser = isStreaming && _options.TaggedThinkingTags ? new TaggedThinkingParser() : null,
        ToolCallIdFactory = _idFactory,
        TimeProvider = _time,
    };

    /// <summary>
    /// Builds the chat-completions request body: <c>model</c>, <c>messages</c>, <c>tools</c> when there are any,
    /// <c>stream</c> (always written, <c>false</c> explicitly for non-streaming: some gateways default to SSE when the field
    /// is absent), <c>stream_options.include_usage</c> for streams, and the sampling parameters.
    /// </summary>
    internal JsonObject BuildRequest(GenerateContentParameters request, RequestContext context, bool isStreaming)
    {
        var messages = OpenAIContentConverter.ConvertLlmRequestToOpenAI(request, context);
        var body = new JsonObject { ["model"] = context.Model, ["messages"] = OpenAiMessage.ToJsonArray(messages) };

        // Add tools if present and non-empty: some providers reject tools: [].
        if (request.Config?.Tools is { Count: > 0 } tools)
        {
            var converted = OpenAIContentConverter.ConvertLlmToolsToOpenAI(tools);
            if (converted.Count > 0)
            {
                body["tools"] = converted;
            }
            // TODO(port): S-27 tool_choice from toolConfig.functionCallingConfig.mode — skipped because the main loop does not use it
        }

        body["stream"] = isStreaming;
        if (isStreaming)
        {
            body["stream_options"] = new JsonObject { ["include_usage"] = true };
        }

        // TODO(port): S-21 provider request hooks, reasoning/extra_body knobs, response_format, prompt caching and the window clamp of max_tokens — skipped because they are provider-specific
        ApplySampling(body, request);
        return body;
    }

    private void ApplySampling(JsonObject body, GenerateContentParameters request)
    {
        var requestMaxTokens = request.Config?.MaxOutputTokens;
        if (_options.SamplingParams is { } sampling)
        {
            // samplingParams keys pass through to the wire verbatim (user-chosen provider parameter names).
            foreach (var (key, value) in sampling)
            {
                if (!ReservedBodyKeys.Contains(key))
                {
                    body[key] = value?.DeepClone();
                }
            }

            // max_tokens is a ceiling, not an exemption: the smaller of the configured and the requested value wins; when
            // the configured one is absent the request's applies, unless a provider-specific budget key already caps output.
            var configuredMax = WireJson.Number(sampling["max_tokens"]);
            double? maxTokens = configuredMax is { } c && requestMaxTokens is { } r
                ? Math.Min(c, r)
                : configuredMax ?? (ProviderOutputBudgetKeys.Any(k => sampling.ContainsKey(k)) ? null : requestMaxTokens);
            if (maxTokens is { } budget)
            {
                body["max_tokens"] = budget % 1 == 0 ? JsonValue.Create((long)budget) : JsonValue.Create(budget);
            }

            return;
        }

        if (request.Config?.Temperature is { } temperature)
        {
            body["temperature"] = temperature;
        }

        if (request.Config?.TopP is { } topP)
        {
            body["top_p"] = topP;
        }

        if (requestMaxTokens is { } max)
        {
            body["max_tokens"] = max;
        }
    }

    /// <summary>The output budget actually sent: <c>max_tokens</c>, else a provider-specific key (<c>getWireOutputBudget</c>).</summary>
    internal static int? GetWireOutputBudget(JsonObject body)
    {
        foreach (var key in new[] { "max_tokens", "max_completion_tokens", "max_new_tokens" })
        {
            if (WireJson.Number(body[key]) is > 0 and var value)
            {
                return (int)Math.Min(value, int.MaxValue);
            }
        }

        return null;
    }

    private HttpRequestMessage CreateHttpMessage(JsonObject body, bool isStreaming)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body.ToJsonString(HarnessJson.Options))),
        };
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        message.Headers.TryAddWithoutValidation("Accept", "application/json");
        if (!string.IsNullOrEmpty(_options.UserAgent))
        {
            message.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);
        }

        // No key (loopback only), no Authorization header.
        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            message.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _options.ApiKey);
        }

        foreach (var (name, value) in _customHeaders)
        {
            message.Headers.Remove(name);
            message.Headers.TryAddWithoutValidation(name, value);
        }

        _ = isStreaming;
        return message;
    }

    private static void ValidateHeader(string name, string value)
    {
        using var nameProbe = new HttpRequestMessage();
        var valid = !string.IsNullOrWhiteSpace(name)
            && !value.Contains('\r', StringComparison.Ordinal)
            && !value.Contains('\n', StringComparison.Ordinal)
            && !value.Contains('\0', StringComparison.Ordinal)
            && nameProbe.Headers.TryAddWithoutValidation(name, "x");
        if (!valid)
        {
            // Names only: the value may be a secret.
            throw new ArgumentException($"Custom header '{name}' is not a valid HTTP header.", nameof(OpenAiGeneratorOptions.CustomHeaders));
        }

        using var valueProbe = new HttpRequestMessage();
        try
        {
            valueProbe.Headers.Add(name, value);
        }
        catch (FormatException)
        {
            throw new ArgumentException($"Custom header '{name}' has a value that is not valid for an HTTP header.", nameof(OpenAiGeneratorOptions.CustomHeaders));
        }
        catch (InvalidOperationException)
        {
            throw new ArgumentException($"Custom header '{name}' cannot be set on a request.", nameof(OpenAiGeneratorOptions.CustomHeaders));
        }
    }

    // CancellationTokenSource accepts delays up to 4294967294 ms; anything longer (or non-positive) means "no timeout".
    private CancellationTokenSource NewTimeoutCts() =>
        _options.RequestTimeout > TimeSpan.Zero && _options.RequestTimeout.TotalMilliseconds < 4_294_967_294d
            ? new CancellationTokenSource(_options.RequestTimeout, _time)
            : new CancellationTokenSource();

    private static bool TimedOut(CancellationTokenSource timeoutCts, CancellationToken callerToken) =>
        timeoutCts.IsCancellationRequested && !callerToken.IsCancellationRequested;

    // ---- response validation ---------------------------------------------------------------------------------------

    /// <summary>
    /// Content-type prefixes compatible with SSE streaming; anything else (for example <c>text/html</c>) means the upstream
    /// did not return a stream, typically a gateway or proxy page. An absent header is assumed to be SSE.
    /// </summary>
    internal static bool IsSseCompatibleContentType(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType))
        {
            return true;
        }

        var semicolon = contentType.IndexOf(';', StringComparison.Ordinal);
        var mediaType = (semicolon < 0 ? contentType : contentType[..semicolon]).Trim().ToLowerInvariant();
        return mediaType is "text/event-stream" or "application/x-ndjson" or "application/stream+json";
    }

    private async Task<string> ReadBodyPrefixAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        // A bounded prefix for diagnostics; secrets are removed and control characters neutralised.
        var text = await HttpErrorMapper.ReadBoundedTextAsync(response, 4096, cancellationToken).ConfigureAwait(false);
        text = text.Length <= OpenAiConstants.NonSseBodyPrefixLimit ? text : text[..OpenAiConstants.NonSseBodyPrefixLimit];
        return _redactor.Redact(HttpErrorMapper.Sanitize(text));
    }

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > MaxResponseBodyBytes)
            {
                throw new InvalidDataException($"The response body exceeds {MaxResponseBodyBytes} bytes.");
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }
}
