using System.Text.Json.Serialization;
using BeanCode.Harness.Core.Chat;
using BeanCode.Harness.Core.Events;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Scheduling;
using BeanCode.Harness.Core.Tools;

namespace BeanCode.Harness.Core.Agent;

/// <summary>Why the agent loop returned (<c>AgentLoopStopReason</c>, <c>core/agent-loop.ts:46-65</c>); 10 values.</summary>
public enum AgentLoopStopReason
{
    /// <summary>The model stopped calling tools.</summary>
    [JsonStringEnumMemberName("completed")] Completed,

    /// <summary><c>MaxRounds</c> was reached with tool results still to send (<c>Parts</c>).</summary>
    [JsonStringEnumMemberName("next_round")] NextRound,

    /// <summary>
    /// The loop's cancellation token was cancelled. A cancel that comes only from a token the client merged
    /// into the stream's ends the round like a response without tool calls.
    /// </summary>
    [JsonStringEnumMemberName("cancelled")] Cancelled,

    [JsonStringEnumMemberName("loop_detected")] LoopDetected,

    [JsonStringEnumMemberName("duplicate_provider_call")] DuplicateProviderCall,

    /// <summary>A tool result asked to end the turn (<c>Parts</c> holds the results).</summary>
    [JsonStringEnumMemberName("tool_ended_turn")] ToolEndedTurn,

    /// <summary>A surface callback ended the loop.</summary>
    [JsonStringEnumMemberName("surface_ended")] SurfaceEnded,

    [JsonStringEnumMemberName("max_session_turns")] MaxSessionTurns,

    [JsonStringEnumMemberName("session_token_limit")] SessionTokenLimit,

    [JsonStringEnumMemberName("user_prompt_blocked")] UserPromptBlocked,
}

/// <summary>The kinds of message a round sends (<c>SendMessageType</c>, <c>core/client.ts:254-274</c>).</summary>
public enum SendMessageType
{
    [JsonStringEnumMemberName("userQuery")] UserQuery,
    [JsonStringEnumMemberName("toolResult")] ToolResult,
    // TODO(port): S-12 SendMessageType steer/retry/hook/cron/notification/teammate/goal — skipped because they belong to the hosted harness and Phase 3 features
}

/// <summary>The part of upstream's <c>SendMessageOptions</c> that Phase 1 uses.</summary>
public sealed record SendMessageOptions(SendMessageType Type);

/// <summary>One request of the loop: what to send, under which prompt id (<c>AgentLoopRound</c>).</summary>
public sealed record AgentLoopRound(IReadOnlyList<Part> Parts, string PromptId, SendMessageOptions Options);

/// <summary>
/// One model round: the events and, once the stream has been consumed, the <c>Turn</c> that produced them.
/// Replaces upstream's "generator with a return value" (trap T-14): a source sets <see cref="Turn"/> when it
/// has one (before or while it streams).
/// </summary>
public sealed class ModelRound
{
    public required IAsyncEnumerable<ServerLlmStreamEvent> Events { get; init; }

    public Turn? Turn { get; set; }
}

/// <summary>
/// Sends one model round (<c>ModelRoundSource</c>). The main session's source wraps its <c>AgentSession</c>;
/// an agent with its own <c>ILlmChat</c> uses <c>TurnModelRound</c>.
/// </summary>
public interface IModelRoundSource
{
    ModelRound SendRound(AgentLoopRound round, CancellationToken cancellationToken);
}

/// <summary>The outcome of <see cref="AgentLoop.RunModelRoundAsync"/>.</summary>
public sealed record ModelRoundResult(Turn? Turn, IReadOnlyList<ToolCallRequestInfo> Calls, AgentLoopStopReason? Stop);

/// <summary>What <see cref="IAgentLoopHost.OnRoundEndAsync"/> sees of the finished model round.</summary>
public sealed record ModelRoundSummary(IReadOnlyList<ToolCallRequestInfo> Calls, AgentLoopStopReason? Stop);

/// <summary>The same responses by call, as a batch returned them.</summary>
public sealed record ToolBatchResponse(string CallId, IReadOnlyList<Part> Parts);

public sealed record AgentLoopResult(
    AgentLoopStopReason Reason,
    int Rounds,
    Turn? Turn = null,
    IReadOnlyList<Part>? Parts = null,
    IReadOnlyList<ToolBatchResponse>? Responses = null);

public sealed record ToolBatchResult(
    IReadOnlyList<Part> Parts,
    IReadOnlyList<ToolBatchResponse>? Responses = null,
    AgentLoopStopReason? Stop = null);

/// <summary>
/// How a result reached the host. <c>Executed</c> went through the scheduler; the others were answered without
/// running: a provider replay, a call the surface did not run, or a repeat of a call id already in the batch.
/// </summary>
public enum AgentLoopToolResultOrigin
{
    Executed,
    Replayed,
    Skipped,
    Duplicate,
}

public sealed record AgentLoopToolResult(
    /* The call as the model sent it. */ ToolCallRequestInfo Request,
    /* The call as it ran, e.g. the target of a tool_call bridge. */ ToolCallRequestInfo ExecutionRequest,
    ToolCallResponseInfo Response,
    ToolCallStatus Status,
    AgentLoopToolResultOrigin Origin);

/// <summary>What the loop needs of a finished call (<c>AgentLoopSettledCall</c>).</summary>
public sealed record AgentLoopSettledCall(ToolCallStatus Status, ToolCallRequestInfo Request, ToolCallResponseInfo Response);
// TODO(port): S-06 AgentLoopSettledCall.recorded — skipped because client tool-call stats are not ported

/// <summary>
/// Provider replay bookkeeping; shared when several loops serve one run. Touched only from the loop's own flow
/// (<c>ToolBatch</c> runs before and after the executor, never inside it), so it needs no lock.
/// </summary>
public sealed class AgentLoopDuplicateState
{
    /// <summary>Provider call id to the fingerprint of the call that first executed under it.</summary>
    public Dictionary<string, string> Handled { get; } = new(StringComparer.Ordinal);

    /// <summary>Provider ids that already received a synthetic duplicate response.</summary>
    public HashSet<string> Responded { get; } = new(StringComparer.Ordinal);
}

/// <summary>Whether the results of a batch a cancellation hit are still returned (<c>keepCancelledResults</c>).</summary>
public enum KeepCancelledResults
{
    /// <summary>A cancelled batch returns nothing: <c>Parts</c> empty, stop <c>Cancelled</c>.</summary>
    None,

    /// <summary>Finish a cancelled batch and return its results with stop <c>Cancelled</c> (<c>true</c> upstream).</summary>
    All,

    /// <summary>Keep only the results of calls the batch started (<c>'launched'</c> upstream).</summary>
    Launched,
}

/// <summary>Callbacks an executor uses while it runs a batch.</summary>
public sealed class AgentLoopExecutorHooks
{
    public AgentLoopExecutorHooks(
        Func<ToolCallRequestInfo, IReadOnlyList<AgentLoopSettledCall>, bool> beforeLaunch,
        Action<string, ToolResultDisplay> output)
    {
        BeforeLaunch = beforeLaunch;
        Output = output;
    }

    /// <summary>
    /// Called right before each launch, in request order; returning false leaves the call unexecuted.
    /// The second argument holds the batch's calls that have already finished.
    /// </summary>
    public Func<ToolCallRequestInfo, IReadOnlyList<AgentLoopSettledCall>, bool> BeforeLaunch { get; }

    /// <summary>Live output of a call (<c>callId</c>, chunk).</summary>
    public Action<string, ToolResultDisplay> Output { get; }
    // TODO(port): S-03 AgentLoopExecutorHooks.isFinished — skipped because the event-bus/recording lifecycle that settles a loop early is not ported
}

/// <summary>
/// Runs one batch of calls; the default is one <c>CoreToolScheduler</c> (<c>SchedulerToolExecutor</c>, WP8).
/// Like the scheduler, an executor calls <c>BeforeLaunch</c> right before each launch.
/// </summary>
public interface IAgentLoopToolExecutor
{
    Task<IReadOnlyList<AgentLoopSettledCall>> RunAsync(
        IReadOnlyList<ToolCallRequestInfo> requests,
        CancellationToken toolCancellationToken,
        AgentLoopExecutorHooks hooks);
    // TODO(port): S-04 plan-mode entry boundary (the executor skipping the siblings of enter_plan_mode) — skipped because plan mode is Phase 3
}

/// <summary>Behaviour the surface owns (<c>AgentLoopHost</c>). Every hook has a no-op default in <see cref="AgentLoopHostBase"/>.</summary>
public interface IAgentLoopHost
{
    void OnRoundStart(int round, string promptId);

    /// <summary>
    /// Every event of the model round, in order. On <c>Retry</c> and <c>ModelFallback</c>,
    /// <paramref name="discardedCalls"/> holds the tool calls the abandoned attempt emitted. A returned stop
    /// reason ends the round there and closes its stream; throwing ends the loop.
    /// </summary>
    ValueTask<AgentLoopStopReason?> OnModelEventAsync(ServerLlmStreamEvent @event, IReadOnlyList<ToolCallRequestInfo> discardedCalls);

    /// <summary>
    /// After each model round, before its tool batch, with the round's calls and its stop. The loop waits for
    /// this hook before starting the batch. A returned stop reason ends the loop; a stop of the round itself
    /// takes precedence.
    /// </summary>
    ValueTask<AgentLoopStopReason?> OnRoundEndAsync(int round, ModelRoundSummary model);

    /// <summary>Builds the next request; <c>null</c> sends the previous batch's parts as a tool-result round.</summary>
    AgentLoopRound? NextRound(int round, IReadOnlyList<Part> parts, IReadOnlyList<ToolBatchResponse>? responses);

    /// <summary>
    /// The calls of a batch that run; the rest get <see cref="SkippedOutput"/>. <paramref name="batch"/> holds
    /// every call of the batch, including replays and repeated ids.
    /// </summary>
    IReadOnlyList<ToolCallRequestInfo> SelectCalls(IReadOnlyList<ToolCallRequestInfo> executable, IReadOnlyList<ToolCallRequestInfo> batch);

    /// <summary>
    /// Runs once for each call <see cref="SelectCalls"/> kept, serially and in request order: right before its
    /// launch or, for a call the scheduler settled without launching it, at its turn. Returning false leaves
    /// the call unexecuted.
    /// </summary>
    bool BeforeToolLaunch(ToolCallRequestInfo request, IReadOnlyList<AgentLoopSettledCall> settled);

    /// <summary>Live output of a running call.</summary>
    OutputUpdateHandler? OutputHandler(ToolCallRequestInfo request);

    /// <summary>
    /// One result of the batch. Results arrive when the batch is complete: replays first, then executed calls,
    /// skipped calls and repeated ids, each in request order. Returning true ends the loop after this batch.
    /// </summary>
    bool OnToolResult(AgentLoopToolResult result);

    /// <summary>Output for a call the surface did not run.</summary>
    string SkippedOutput(ToolCallRequestInfo request);

    /// <summary>Whether a result's <c>TerminateTurn</c> ends the loop.</summary>
    bool EndsOnTerminateTurn();
}

/// <summary>The no-op host: every hook of <see cref="IAgentLoopHost"/> with upstream's default behaviour.</summary>
public class AgentLoopHostBase : IAgentLoopHost
{
    /// <summary>A shared instance for loops that run without a host.</summary>
    public static AgentLoopHostBase Default { get; } = new();

    public virtual void OnRoundStart(int round, string promptId)
    {
    }

    public virtual ValueTask<AgentLoopStopReason?> OnModelEventAsync(ServerLlmStreamEvent @event, IReadOnlyList<ToolCallRequestInfo> discardedCalls) =>
        ValueTask.FromResult<AgentLoopStopReason?>(null);

    public virtual ValueTask<AgentLoopStopReason?> OnRoundEndAsync(int round, ModelRoundSummary model) =>
        ValueTask.FromResult<AgentLoopStopReason?>(null);

    public virtual AgentLoopRound? NextRound(int round, IReadOnlyList<Part> parts, IReadOnlyList<ToolBatchResponse>? responses) => null;

    public virtual IReadOnlyList<ToolCallRequestInfo> SelectCalls(IReadOnlyList<ToolCallRequestInfo> executable, IReadOnlyList<ToolCallRequestInfo> batch) => executable;

    public virtual bool BeforeToolLaunch(ToolCallRequestInfo request, IReadOnlyList<AgentLoopSettledCall> settled) => true;

    public virtual OutputUpdateHandler? OutputHandler(ToolCallRequestInfo request) => null;

    public virtual bool OnToolResult(AgentLoopToolResult result) => false;

    public virtual string SkippedOutput(ToolCallRequestInfo request) => string.Empty;

    public virtual bool EndsOnTerminateTurn() => true;
}

public sealed class AgentLoopOptions
{
    /// <summary>Sends the rounds. An agent with its own chat passes its round source.</summary>
    public required IModelRoundSource Source { get; init; }

    public required HarnessConfig Config { get; init; }

    /// <summary>Cancels the loop; the model rounds use it.</summary>
    public CancellationToken Signal { get; init; }

    /// <summary>The token tools run under, when it differs from <see cref="Signal"/>.</summary>
    public CancellationToken? ToolSignal { get; init; }

    public required AgentLoopRound First { get; init; }

    public IAgentLoopHost? Host { get; init; }

    /// <summary>Return after this many rounds, with the pending tool results.</summary>
    public int? MaxRounds { get; init; }

    /// <summary>
    /// Provider replay bookkeeping. A session that wants replays of calls from earlier turns recognised seeds
    /// it from its chat history (upstream's <c>getHistoryToolCallFingerprints()</c>).
    /// </summary>
    public AgentLoopDuplicateState? Duplicates { get; init; }

    /// <summary>Runs one batch of calls (the scheduler executor, <c>SchedulerToolExecutor</c>).</summary>
    public required IAgentLoopToolExecutor Executor { get; init; }

    /// <summary>Keeps distinct classes of calls from claiming each other's provider IDs.</summary>
    public Func<ToolCallRequestInfo, AgentLoopDuplicateState>? DuplicateStateForCall { get; init; }

    public KeepCancelledResults KeepCancelledResults { get; init; }

    // TODO(port): S-01 AgentLoopOptions.useEventBus — skipped because the event-bus loop is a second implementation and a spec non-goal
    // TODO(port): S-02 AgentLoopOptions.runtimeView and the AsyncLocalStorage contexts — skipped because explicit parameters replace them
    // TODO(port): S-03 AgentLoopOptions.deferRecording — skipped because session recording is Phase 2
}

/// <summary>The options of a tool batch (<c>ToolBatchOptions</c>).</summary>
public sealed class ToolBatchOptions
{
    public required HarnessConfig Config { get; init; }

    /// <summary>Cancels the batch, as the loop's token does.</summary>
    public CancellationToken Signal { get; init; }

    /// <summary>The token tools run under, when it differs from <see cref="Signal"/>.</summary>
    public CancellationToken? ToolSignal { get; init; }

    public IAgentLoopHost? Host { get; init; }

    public required AgentLoopDuplicateState Duplicates { get; init; }

    public Func<ToolCallRequestInfo, AgentLoopDuplicateState>? DuplicateStateForCall { get; init; }

    public required IAgentLoopToolExecutor Executor { get; init; }

    /// <summary>
    /// Finish and return a batch the loop's token cancelled, with stop <c>Cancelled</c>, for a surface that
    /// keeps the results; <see cref="KeepCancelledResults.Launched"/> keeps only the calls the batch started.
    /// </summary>
    public KeepCancelledResults KeepCancelledResults { get; init; }
}
