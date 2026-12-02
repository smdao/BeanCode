using BeanCode.Harness.Core.Chat;
using BeanCode.Harness.Core.Diagnostics;
using BeanCode.Harness.Core.Events;

namespace BeanCode.Harness.Core.Agent;

/// <summary>
/// The agent loop (<c>core/agent-loop.ts</c>): send a request, stream the reply, run the requested tools as one
/// batch, send their results back, and repeat until the model stops calling tools.
/// </summary>
public static class AgentLoop
{
    private static readonly DebugLogger Logger = DebugLogger.Create("AGENT_LOOP");

    /// <summary><c>runAgentLoop</c> (<c>agent-loop.ts:301-346</c>).</summary>
    public static async Task<AgentLoopResult> RunAsync(AgentLoopOptions options)
    {
        var host = options.Host ?? AgentLoopHostBase.Default;
        var duplicates = options.Duplicates ?? DefaultDuplicates();
        var round = options.First;
        for (var index = 0; ; index++)
        {
            var rounds = index + 1;
            host.OnRoundStart(index, round.PromptId);
            var model = await RunModelRoundAsync(options.Source, round, options.Signal, host).ConfigureAwait(false);
            var hostStop = await host.OnRoundEndAsync(index, new ModelRoundSummary(model.Calls, model.Stop)).ConfigureAwait(false);
            var stop = model.Stop ?? hostStop;
            if (stop is { } stopReason)
            {
                return new AgentLoopResult(stopReason, rounds, model.Turn);
            }

            if (model.Calls.Count == 0)
            {
                return new AgentLoopResult(AgentLoopStopReason.Completed, rounds, model.Turn);
            }

            var batch = await ToolBatch.RunAsync(model.Calls, BatchOptions(options, duplicates)).ConfigureAwait(false);
            if (batch.Stop is { } batchStop)
            {
                return new AgentLoopResult(batchStop, rounds, model.Turn, batch.Parts, batch.Responses);
            }

            if (options.MaxRounds is { } maxRounds && rounds >= maxRounds)
            {
                return new AgentLoopResult(AgentLoopStopReason.NextRound, rounds, model.Turn, batch.Parts, batch.Responses);
            }

            round = host.NextRound(rounds, batch.Parts, batch.Responses)
                ?? new AgentLoopRound(batch.Parts, round.PromptId, new SendMessageOptions(SendMessageType.ToolResult));
        }
    }

    /// <summary>
    /// Provider replay bookkeeping for a loop that was given none (<c>defaultDuplicates</c>). Upstream seeds it
    /// from the client's history fingerprints; here a session that wants that passes its own seeded state.
    /// </summary>
    public static AgentLoopDuplicateState DefaultDuplicates() => new();

    /// <summary>The options of a loop's tool batch (<c>batchOptions</c>).</summary>
    public static ToolBatchOptions BatchOptions(AgentLoopOptions options, AgentLoopDuplicateState duplicates) => new()
    {
        Config = options.Config,
        Signal = options.Signal,
        ToolSignal = options.ToolSignal,
        Host = options.Host,
        Duplicates = duplicates,
        DuplicateStateForCall = options.DuplicateStateForCall,
        Executor = options.Executor,
        KeepCancelledResults = options.KeepCancelledResults,
    };

    /// <summary>
    /// The stop reason of a client's terminal event (<c>stopReasonOf</c>); <c>null</c> for every other event.
    /// </summary>
    private static AgentLoopStopReason? StopReasonOf(LlmEventType type) => type switch
    {
        LlmEventType.UserCancelled => AgentLoopStopReason.Cancelled,
        LlmEventType.LoopDetected => AgentLoopStopReason.LoopDetected,
        LlmEventType.MaxSessionTurns => AgentLoopStopReason.MaxSessionTurns,
        LlmEventType.SessionTokenLimitExceeded => AgentLoopStopReason.SessionTokenLimit,
        LlmEventType.UserPromptSubmitBlocked => AgentLoopStopReason.UserPromptBlocked,
        _ => null,
    };

    /// <summary>
    /// One model round of the loop (<c>runModelRound</c>, <c>agent-loop.ts:401-459</c>): the events go to
    /// <see cref="IAgentLoopHost.OnModelEventAsync"/>, the calls of an attempt a retry or fallback replaced are
    /// dropped, and the client's terminal events become a stop reason (the first one wins). A surface stop
    /// ends the round at once and the model stream is disposed; so is the stream when the surface throws.
    /// </summary>
    public static async Task<ModelRoundResult> RunModelRoundAsync(
        IModelRoundSource source,
        AgentLoopRound round,
        CancellationToken cancellationToken,
        IAgentLoopHost host)
    {
        // Execution marker: with BEANCODE_DEBUG_LOG_FILE on, this line proves a round ran on the shared agent loop.
        Logger.Debug("runModelRound on the shared agent loop");
        var calls = new List<ToolCallRequestInfo>();
        AgentLoopStopReason? stop = null;
        var modelRound = source.SendRound(round, cancellationToken);
        // `await using` is upstream's `finally { stream.return() }`: the stream is closed when the surface
        // stops the round or throws out of an event (trap T-14).
        await using var stream = modelRound.Events.GetAsyncEnumerator();
        while (await stream.MoveNextAsync().ConfigureAwait(false))
        {
            var @event = stream.Current;
            IReadOnlyList<ToolCallRequestInfo> discardedCalls = [];
            if (@event.Type is LlmEventType.Retry or LlmEventType.ModelFallback)
            {
                discardedCalls = [.. calls];
                calls.Clear();
            }
            else if (@event is ToolCallRequestEvent request)
            {
                calls.Add(request.Value);
            }
            else if (@event.Type != LlmEventType.UserCancelled || cancellationToken.IsCancellationRequested)
            {
                // UserCancelled counts only when the loop's own token is cancelled (a merged token's cancel
                // ends the round like a response without tool calls). First wins.
                stop ??= StopReasonOf(@event.Type);
            }

            var surfaceStop = await host.OnModelEventAsync(@event, discardedCalls).ConfigureAwait(false);
            if (surfaceStop is { } surface)
            {
                return new ModelRoundResult(null, calls, stop ?? surface);
            }
        }

        return new ModelRoundResult(modelRound.Turn, calls, stop);
    }
}
