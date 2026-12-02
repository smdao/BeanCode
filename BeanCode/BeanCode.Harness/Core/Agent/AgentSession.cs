using BeanCode.Harness.Core.Chat;
using BeanCode.Harness.Core.Events;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Permissions;
using BeanCode.Harness.Core.Providers;
using BeanCode.Harness.Core.Scheduling;
using BeanCode.Harness.Core.Tools;

namespace BeanCode.Harness.Core.Agent;

/// <summary>How one prompt of an <see cref="AgentSession"/> ended.</summary>
public enum AgentSessionStop
{
    /// <summary>The model stopped calling tools and no error was reported.</summary>
    Completed,

    /// <summary>The model round reported an <c>Error</c> event (the request failed, or the stream broke beyond recovery).</summary>
    Error,

    /// <summary><c>MAX_TURNS</c> rounds were used and the model still wanted tools ("max turns exhausted").</summary>
    MaxTurnsExhausted,

    LoopDetected,

    /// <summary>The model replayed a provider tool-call id twice (<c>DuplicateProviderCall</c>).</summary>
    DuplicateProviderCall,

    /// <summary><c>MaxSessionTurns</c> user prompts were already sent in this session.</summary>
    MaxSessionTurns,

    SessionTokenLimit,

    UserPromptBlocked,

    /// <summary>The caller's token was cancelled.</summary>
    Cancelled,

    /// <summary>A tool result asked to end the turn.</summary>
    ToolEndedTurn,

    /// <summary>The host's callbacks ended the loop.</summary>
    SurfaceEnded,
}

/// <summary>The result of <see cref="AgentSession.RunPromptAsync"/>.</summary>
/// <param name="Stop">Why the prompt ended.</param>
/// <param name="Loop">The loop's own result; <c>null</c> when the prompt was cancelled by an exception path.</param>
/// <param name="Error">The error the round reported (set for <see cref="AgentSessionStop.Error"/>).</param>
public sealed record AgentSessionResult(AgentSessionStop Stop, AgentLoopResult? Loop, StructuredError? Error = null);

/// <summary>What an <see cref="AgentSession"/> is built from.</summary>
public sealed class AgentSessionOptions
{
    /// <summary>The model transport; the session owns one <see cref="LlmChat"/> over it.</summary>
    public required IContentGenerator Generator { get; init; }

    public required HarnessConfig Config { get; init; }

    public required IToolRegistry Registry { get; init; }

    /// <summary>The model id every request carries.</summary>
    public required string Model { get; init; }

    /// <summary>The system prompt; <c>null</c> sends none.</summary>
    public string? SystemPrompt { get; init; }

    public IPermissionManager? PermissionManager { get; init; }

    /// <summary>Asks a person about a confirmation; <c>null</c> means nobody can be asked and anything that needs approval is denied (plan A-12).</summary>
    public ApprovalHandler? ApprovalHandler { get; init; }

    /// <summary>Retry budgets and limits of the chat (plan A-21).</summary>
    public LlmChatOptions? ChatOptions { get; init; }

    public IDelayProvider? Delay { get; init; }

    /// <summary>The cap of model rounds per prompt (<c>MAX_TURNS</c>); tests lower it.</summary>
    public int MaxTurns { get; init; } = AgentSession.MaxTurns;

    /// <summary>Live output of running tools.</summary>
    public OutputUpdateHandler? OutputUpdateHandler { get; init; }
}

/// <summary>
/// The thin <c>LlmClient</c> role of upstream (<c>core/client.ts</c>, plan A-19): owns the conversation (<see cref="LlmChat"/>) and the one
/// scheduler executor of the session, counts the session's user prompts against <see cref="HarnessConfig.MaxSessionTurns"/> and bounds each
/// prompt to <see cref="MaxTurns"/> model rounds. The loop itself (<see cref="AgentLoop"/>) only knows <c>MaxRounds</c>.
/// </summary>
public sealed class AgentSession
{
    /// <summary><c>MAX_TURNS</c> (<c>core/client.ts:249</c>): the recursion budget of one prompt.</summary>
    public const int MaxTurns = 100;

    private readonly AgentSessionOptions _options;
    private readonly IAgentLoopToolExecutor _executor;
    private readonly IModelRoundSource _source;
    private readonly SemaphoreSlim _promptGate = new(1, 1);
    private int _sessionTurnCount;
    private int _promptCounter;

    public AgentSession(AgentSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.MaxTurns <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxTurns must be positive.");
        }

        _options = options;
        Chat = new LlmChat(
            options.Generator,
            options.ChatOptions,
            options.SystemPrompt,
            [new Tool { FunctionDeclarations = options.Registry.GetFunctionDeclarations() }],
            options.Delay);

        // ONE executor per session: its validation-failure counters must outlive the per-batch schedulers (OQ-23, DEV-C64).
        _executor = SchedulerToolExecutor.Create(new CoreToolSchedulerOptions
        {
            Config = options.Config,
            Registry = options.Registry,
            PermissionManager = options.PermissionManager,
            ApprovalHandler = options.ApprovalHandler,
            OutputUpdateHandler = options.OutputUpdateHandler,
        });
        _source = new SessionSource(this, TurnModelRound.Create(Chat, options.Model));
    }

    /// <summary>The conversation; its history survives across prompts.</summary>
    public LlmChat Chat { get; }

    /// <summary>The user prompts this session has started (the counter <c>MaxSessionTurns</c> is checked against).</summary>
    public int SessionTurnCount => Volatile.Read(ref _sessionTurnCount);

    /// <summary>
    /// Sends <paramref name="prompt"/> and runs the loop until the model stops calling tools or a limit ends it. One prompt runs at a
    /// time. A cancelled token ends the prompt with <see cref="AgentSessionStop.Cancelled"/> and leaves the history repairable: a tool call
    /// the batch never answered is closed by the orphan repair at the next send.
    /// </summary>
    public async Task<AgentSessionResult> RunPromptAsync(string prompt, CancellationToken cancellationToken, IAgentLoopHost? host = null)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        if (!await _promptGate.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
        {
            throw new InvalidOperationException("A prompt is already running in this session.");
        }

        try
        {
            var promptId = $"{_options.Config.SessionId}########{Interlocked.Increment(ref _promptCounter)}";
            var sessionHost = new ErrorTrackingHost(host ?? AgentLoopHostBase.Default);
            var result = await RunLoopAsync(prompt, promptId, sessionHost, cancellationToken).ConfigureAwait(false);
            return result;
        }
        finally
        {
            _promptGate.Release();
        }
    }

    private async Task<AgentSessionResult> RunLoopAsync(string prompt, string promptId, ErrorTrackingHost host, CancellationToken cancellationToken)
    {
        // Provider replays of calls from EARLIER prompts are recognised through the history's fingerprints (upstream seeds its loop the same way).
        var duplicates = new AgentLoopDuplicateState();
        foreach (var (providerId, fingerprint) in Chat.GetHistoryToolCallFingerprints())
        {
            duplicates.Handled[providerId] = fingerprint;
        }

        AgentLoopResult loop;
        try
        {
            loop = await AgentLoop.RunAsync(new AgentLoopOptions
            {
                Source = _source,
                Config = _options.Config,
                Signal = cancellationToken,
                First = new AgentLoopRound([Part.FromText(prompt)], promptId, new SendMessageOptions(SendMessageType.UserQuery)),
                Host = host,
                MaxRounds = _options.MaxTurns,
                Duplicates = duplicates,
                Executor = _executor,
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new AgentSessionResult(AgentSessionStop.Cancelled, null);
        }

        var stop = loop.Reason switch
        {
            AgentLoopStopReason.Completed => host.Error is null ? AgentSessionStop.Completed : AgentSessionStop.Error,
            AgentLoopStopReason.NextRound => AgentSessionStop.MaxTurnsExhausted,
            AgentLoopStopReason.Cancelled => AgentSessionStop.Cancelled,
            AgentLoopStopReason.LoopDetected => AgentSessionStop.LoopDetected,
            AgentLoopStopReason.DuplicateProviderCall => AgentSessionStop.DuplicateProviderCall,
            AgentLoopStopReason.ToolEndedTurn => AgentSessionStop.ToolEndedTurn,
            AgentLoopStopReason.SurfaceEnded => AgentSessionStop.SurfaceEnded,
            AgentLoopStopReason.MaxSessionTurns => AgentSessionStop.MaxSessionTurns,
            AgentLoopStopReason.SessionTokenLimit => AgentSessionStop.SessionTokenLimit,
            AgentLoopStopReason.UserPromptBlocked => AgentSessionStop.UserPromptBlocked,
            _ => throw new InvalidOperationException($"Unknown stop reason {loop.Reason}."),
        };
        return new AgentSessionResult(stop, loop, host.Error);
    }

    /// <summary>
    /// The round source of the session: counts user prompts against <c>MaxSessionTurns</c> and answers an over-limit prompt with the
    /// <c>MaxSessionTurns</c> event instead of sending it (<c>client.ts:4985-4990</c>); every other round goes to the chat.
    /// </summary>
    private sealed class SessionSource(AgentSession session, IModelRoundSource inner) : IModelRoundSource
    {
        public ModelRound SendRound(AgentLoopRound round, CancellationToken cancellationToken)
        {
            if (round.Options.Type == SendMessageType.UserQuery)
            {
                var count = Interlocked.Increment(ref session._sessionTurnCount);
                var max = session._options.Config.MaxSessionTurns;
                if (max > 0 && count > max)
                {
                    return new ModelRound { Events = SingleEvent(new MaxSessionTurnsEvent()) };
                }
            }

            return inner.SendRound(round, cancellationToken);
        }

        private static async IAsyncEnumerable<ServerLlmStreamEvent> SingleEvent(ServerLlmStreamEvent @event)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            yield return @event;
        }
    }

    /// <summary>Forwards every hook to the caller's host and remembers the last <c>Error</c> event (the loop itself ends such a round as Completed).</summary>
    private sealed class ErrorTrackingHost(IAgentLoopHost inner) : IAgentLoopHost
    {
        private StructuredError? _error;

        public StructuredError? Error => Volatile.Read(ref _error);

        public void OnRoundStart(int round, string promptId) => inner.OnRoundStart(round, promptId);

        public ValueTask<AgentLoopStopReason?> OnModelEventAsync(ServerLlmStreamEvent @event, IReadOnlyList<ToolCallRequestInfo> discardedCalls)
        {
            if (@event is ErrorEvent error)
            {
                Volatile.Write(ref _error, error.Error);
            }

            return inner.OnModelEventAsync(@event, discardedCalls);
        }

        public ValueTask<AgentLoopStopReason?> OnRoundEndAsync(int round, ModelRoundSummary model) => inner.OnRoundEndAsync(round, model);

        public AgentLoopRound? NextRound(int round, IReadOnlyList<Part> parts, IReadOnlyList<ToolBatchResponse>? responses) => inner.NextRound(round, parts, responses);

        public IReadOnlyList<ToolCallRequestInfo> SelectCalls(IReadOnlyList<ToolCallRequestInfo> executable, IReadOnlyList<ToolCallRequestInfo> batch) => inner.SelectCalls(executable, batch);

        public bool BeforeToolLaunch(ToolCallRequestInfo request, IReadOnlyList<AgentLoopSettledCall> settled) => inner.BeforeToolLaunch(request, settled);

        public OutputUpdateHandler? OutputHandler(ToolCallRequestInfo request) => inner.OutputHandler(request);

        public bool OnToolResult(AgentLoopToolResult result) => inner.OnToolResult(result);

        public string SkippedOutput(ToolCallRequestInfo request) => inner.SkippedOutput(request);

        public bool EndsOnTerminateTurn() => inner.EndsOnTerminateTurn();
    }
}
