using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using BeanCode.Harness.Core.Events;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Providers;
using BeanCode.Harness.Core.Utils;
using FinishReasons = BeanCode.Harness.Core.Genai.FinishReason;

namespace BeanCode.Harness.Core.Chat;

/// <summary>
/// A turn manages one model round of the agentic loop within the server context (<c>core/turn.ts:756-1092</c>):
/// it reads the chat's stream and yields simpler events suitable for server logic.
/// </summary>
public sealed class Turn
{
    private readonly ILlmChat _chat;
    private readonly string _promptId;
    private readonly string? _promptIdentity;
    private readonly Func<string?, string> _callIdFactory;
    private string? _currentResponseId;

    /// <param name="chat">The conversation the round is sent on.</param>
    /// <param name="promptId">The prompt id every request of this turn carries.</param>
    /// <param name="promptIdentity">Internal identity for the user prompt added to model history.</param>
    /// <param name="callIdFactory">Builds the id of a call the provider sent without one (name in, id out); tests inject it.</param>
    // TODO(port): S-12 Turn constructor goalContext/retractDeliveredOutputOnRetry/onPreparedRequest/yieldsToolCallPreparations/suppressedHookContext/onModelRequestDispatched — skipped because goals, prepared requests and tool-call preparation events are out of scope
    public Turn(ILlmChat chat, string promptId, string? promptIdentity = null, Func<string?, string>? callIdFactory = null)
    {
        _chat = chat;
        _promptId = promptId;
        _promptIdentity = promptIdentity;
        _callIdFactory = callIdFactory ?? DefaultCallId;
    }

    /// <summary>
    /// The tool calls of this round. <see cref="ToolCallRequestInfo.WasOutputTruncated"/> is flipped on these
    /// very objects when the response is cut off by the token limit.
    /// </summary>
    public List<ToolCallRequestInfo> PendingToolCalls { get; } = [];

    public string? FinishReason { get; private set; }

    /// <summary>
    /// Runs the round: sends <paramref name="request"/> and yields the events of the response. The result of
    /// each stream event is produced inside a guarded section and yielded outside it, because C# cannot yield
    /// from a <c>try</c> that has a <c>catch</c> (trap T-11).
    /// </summary>
    public async IAsyncEnumerable<ServerLlmStreamEvent> RunAsync(
        string model,
        IReadOnlyList<Part> request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken,
        TurnRunOptions? runOptions = null)
    {
        IAsyncEnumerator<StreamEvent>? stream = null;
        Exception? failure = null;
        try
        {
            // Keep the no-options call shape: callers without a prompt identity pass null.
            var sendOptions = _promptIdentity is not null ? new LlmChatSendOptions { PromptId = _promptIdentity } : null;
            // TODO(port): S-12 prepared requests (sendPreparedMessageStream) — skipped because durable request preparation is hosted-harness specific
            var responseStream = await _chat.SendMessageStreamAsync(
                model,
                new SendMessageParameters(request, PickRequestConfig(runOptions?.RequestConfig)),
                _promptId,
                sendOptions,
                cancellationToken).ConfigureAwait(false);

            // The enumerator is taken BEFORE the callback so a throwing callback still disposes it (an un-enumerated chat stream
            // would keep the chat's send lock).
            stream = responseStream.GetAsyncEnumerator(cancellationToken);
            runOptions?.OnStreamReady?.Invoke();
        }
        catch (Exception e)
        {
            failure = e;
            if (stream is not null)
            {
                try
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception disposeError) when (disposeError is not OperationCanceledException)
                {
                    // the request failure is what the caller must see
                }
            }
        }

        if (failure is null)
        {
            await using (stream)
            {
                while (true)
                {
                    StreamEvent? streamEvent = null;
                    try
                    {
                        if (!await stream!.MoveNextAsync().ConfigureAwait(false))
                        {
                            break;
                        }

                        streamEvent = stream.Current;
                    }
                    catch (Exception e)
                    {
                        failure = e;
                    }

                    if (failure is not null)
                    {
                        break;
                    }

                    if (cancellationToken.IsCancellationRequested)
                    {
                        yield return new UserCancelledEvent();
                        yield break;
                    }

                    var produced = new List<ServerLlmStreamEvent>();
                    try
                    {
                        ProcessStreamEvent(streamEvent!, runOptions, produced);
                    }
                    catch (Exception e)
                    {
                        failure = e;
                    }

                    foreach (var @event in produced)
                    {
                        yield return @event;
                    }

                    if (failure is not null)
                    {
                        break;
                    }
                }
            }
        }

        if (failure is null)
        {
            yield break;
        }

        // The `catch` of upstream's run().
        if (failure is LlmRequestPreparationError)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        if (runOptions is { ThrowErrors: true })
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        if (cancellationToken.IsCancellationRequested)
        {
            // Regular cancellation error, fail gracefully.
            yield return new UserCancelledEvent();
            yield break;
        }

        var originalStatus = ErrorUtils.GetErrorStatus(failure);
        // Resolved against the raw caught error: this is the last point where the request id is still reachable.
        var requestId = ErrorUtils.ResolveApiErrorRequestId(failure);
        // TODO(port): S-13 toFriendlyError (gaxios error mapping), reportError diagnostics, subscriptionQuotaFromError — skipped because they are Google-auth/telemetry specific; the HTTP layer already maps failures to ApiException subtypes
        var error = failure;
        if (error is UnauthorizedError)
        {
            ExceptionDispatchInfo.Capture(error).Throw();
        }

        var structuredError = new StructuredError(
            ErrorUtils.GetErrorMessage(error),
            ErrorUtils.GetErrorStatus(error) ?? originalStatus,
            requestId);
        // TODO(port): S-85 chat.maybeIncludeSchemaDepthContext(structuredError) — skipped because the schema-depth hint depends on provider error parsing that is not ported
        StructuredErrorCauses.Set(structuredError, failure);
        yield return new ErrorEvent(structuredError);
    }

    private static GenerateContentConfig? PickRequestConfig(GenerateContentConfig? requestConfig) =>
        requestConfig is null
            ? null
            : new GenerateContentConfig { Tools = requestConfig.Tools, MaxOutputTokens = requestConfig.MaxOutputTokens };

    /// <summary>Handles one chat stream event, appending the events it yields to <paramref name="produced"/>.</summary>
    private void ProcessStreamEvent(StreamEvent streamEvent, TurnRunOptions? runOptions, List<ServerLlmStreamEvent> produced)
    {
        switch (streamEvent)
        {
            // The RETRY event: clear accumulated state from the previous attempt to avoid duplicate tool calls
            // and stale metadata.
            case RetryStreamEvent retry:
                PendingToolCalls.Clear();
                FinishReason = null;
                produced.Add(new RetryEvent(retry.RetryInfo, retry.RetryDiagnostics, retry.IsContinuation, retry.MaxOutputTokensEscalated));
                return;

            // Model fallback transitions surface as the top-level ModelFallback event; the failed model's
            // partial response is cleared with its response id.
            case ModelFallbackStreamEvent fallback:
                PendingToolCalls.Clear();
                FinishReason = null;
                _currentResponseId = null;
                produced.Add(new ModelFallbackEvent(
                    fallback.Info.FromModel,
                    fallback.Info.ToModel,
                    fallback.Info.StatusCode,
                    fallback.Info.FallbackIndex));
                return;

            // Auto-compaction that fired inside the chat's send surfaces as the top-level ChatCompressed event.
            case CompressedStreamEvent compressed:
                produced.Add(new ChatCompressedEvent(compressed.Info));
                return;

            case ChunkStreamEvent chunk:
                ProcessChunk(chunk.Value, runOptions, produced);
                return;
        }
    }

    private void ProcessChunk(GenerateContentResponse resp, TurnRunOptions? runOptions, List<ServerLlmStreamEvent> produced)
    {
        // Track the current response id for tool call correlation.
        if (!string.IsNullOrEmpty(resp.ResponseId))
        {
            _currentResponseId = resp.ResponseId;
        }

        var thoughtText = ThoughtUtils.GetThoughtText(resp);
        var thoughtSummary = ThoughtUtils.GetThoughtSummary(resp, thoughtText);
        var text = PartUtils.GetResponseText(resp) ?? string.Empty;
        runOptions?.OnChunk?.Invoke(new TurnChunk(text, thoughtText, resp.ResponseId, resp.UsageMetadata));
        if (thoughtSummary is not null)
        {
            produced.Add(new ThoughtEvent(thoughtSummary, thoughtText));
        }

        // TODO(port): S-20 ordered image display parts of a content chunk (getDisplayContentParts) — skipped because Phase 1 is text-only
        if (text.Length > 0)
        {
            produced.Add(new ContentEvent(text));
        }

        // TODO(port): S-11 tool-call preparation events (getToolCallPreparations) — skipped because spec §1.2 leaves them out
        // Handle function calls (requesting tool execution).
        foreach (var functionCall in resp.FunctionCalls)
        {
            produced.Add(HandlePendingFunctionCall(functionCall));
        }

        // TODO(port): S-10 citations (pendingCitations, the Citation event) — skipped because spec §1.2 leaves them out
        // Check if the response was truncated or stopped for various reasons.
        var candidate = resp.Candidates is { Count: > 0 } candidates ? candidates[0] : null;
        var finishReason = candidate?.FinishReason;
        var finishMessage = candidate?.FinishMessage;

        // Only yield Finished if there is a finish reason.
        if (!string.IsNullOrEmpty(finishReason))
        {
            // Mark pending tool calls so downstream can distinguish truncation from real parameter errors.
            // This mutates request objects that were already yielded (trap T-08).
            if (finishReason == FinishReasons.MAX_TOKENS)
            {
                foreach (var pending in PendingToolCalls)
                {
                    pending.WasOutputTruncated = true;
                }
            }

            FinishReason = finishReason;
            produced.Add(new FinishedEvent(new LlmFinishedEventValue(
                finishReason,
                resp.UsageMetadata,
                string.IsNullOrEmpty(finishMessage) ? null : finishMessage)));
        }
    }

    private ToolCallRequestEvent HandlePendingFunctionCall(FunctionCall functionCall)
    {
        var callId = functionCall.Id ?? _callIdFactory(functionCall.Name);
        var providerCallId = functionCall.ProviderCallId ?? functionCall.Id;
        var name = string.IsNullOrEmpty(functionCall.Name) ? "undefined_tool_name" : functionCall.Name;
        // The request must not alias the history's function call (JsonNode cannot be re-parented; trap T-04).
        var args = functionCall.Args is null ? new System.Text.Json.Nodes.JsonObject() : (System.Text.Json.Nodes.JsonObject)functionCall.Args.DeepClone();

        // No ExecutionOrigin is set: a request materialised from model output is always Model (trap T-01).
        var toolCallRequest = new ToolCallRequestInfo
        {
            CallId = callId,
            ProviderCallId = string.IsNullOrEmpty(providerCallId) ? null : providerCallId,
            Name = name,
            Args = args,
            IsClientInitiated = false,
            PromptId = _promptId,
            ResponseId = _currentResponseId,
            HadIncompleteArguments = functionCall.ArgumentsWereIncomplete,
        };

        PendingToolCalls.Add(toolCallRequest);

        // Yield a request for the tool call, not the pending/confirming status.
        return new ToolCallRequestEvent(toolCallRequest, functionCall);
    }

    /// <summary><c>${name}-${Date.now()}-${random hex}</c> of upstream.</summary>
    private static string DefaultCallId(string? name) =>
        $"{name ?? "undefined"}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}";
}
