using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.Core.Events;

namespace BeanCode.Harness.Core.Scheduling;

/// <summary>
/// The agent loop's tool executor (<c>createSchedulerExecutor</c>, <c>core/agent-loop.ts:813-872</c>): one <see cref="CoreToolScheduler"/> per
/// batch, the loop's launch gate wired to <see cref="CoreToolSchedulerOptions.BeforeToolLaunch"/>, live output forwarded, and the calls that
/// finished collected for the loop.
/// </summary>
public static class SchedulerToolExecutor
{
    /// <summary>
    /// Creates the executor. <paramref name="baseOptions"/> are the options of every batch's scheduler; its observers still run, next to the
    /// loop's. Use ONE executor per session: its validation-failure counters are shared by the schedulers of successive batches, so a model
    /// repeating the same mistake across turns is told to stop (upstream builds a fresh scheduler, and fresh counters, per batch: DEV-C64).
    /// </summary>
    public static IAgentLoopToolExecutor Create(CoreToolSchedulerOptions baseOptions)
    {
        ArgumentNullException.ThrowIfNull(baseOptions);
        return new Executor(baseOptions with { RetryTracker = baseOptions.RetryTracker ?? new ValidationRetryTracker() });
    }

    private sealed class Executor(CoreToolSchedulerOptions baseOptions) : IAgentLoopToolExecutor
    {
        public async Task<IReadOnlyList<AgentLoopSettledCall>> RunAsync(
            IReadOnlyList<ToolCallRequestInfo> requests,
            CancellationToken toolCancellationToken,
            AgentLoopExecutorHooks hooks)
        {
            ArgumentNullException.ThrowIfNull(requests);
            ArgumentNullException.ThrowIfNull(hooks);

            var batch = new HashSet<string>(requests.Select(request => request.CallId), StringComparer.Ordinal);
            var settledGate = new Lock();
            var settled = new Dictionary<string, CompletedToolCall>(StringComparer.Ordinal);
            IReadOnlyList<CompletedToolCall>? completed = null;

            var options = baseOptions with
            {
                OutputUpdateHandler = (callId, chunk) =>
                {
                    baseOptions.OutputUpdateHandler?.Invoke(callId, chunk);
                    hooks.Output(callId, chunk);
                },
                OnToolCallsUpdate = calls =>
                {
                    lock (settledGate)
                    {
                        foreach (var call in calls)
                        {
                            if (call is CompletedToolCall done && batch.Contains(call.Request.CallId))
                            {
                                settled[call.Request.CallId] = done;
                            }
                        }
                    }

                    baseOptions.OnToolCallsUpdate?.Invoke(calls);
                },
                BeforeToolLaunch = call =>
                {
                    List<AgentLoopSettledCall> alreadySettled;
                    lock (settledGate)
                    {
                        alreadySettled = [.. settled.Values.Select(Settle)];
                    }

                    return hooks.BeforeLaunch(call.Request, alreadySettled) && (baseOptions.BeforeToolLaunch?.Invoke(call) ?? true);
                },
                OnAllToolCallsComplete = async calls =>
                {
                    // Kept BEFORE the base callback runs: whatever it does, the loop gets the calls this scheduler settled.
                    completed = calls;
                    if (baseOptions.OnAllToolCallsComplete is { } onComplete)
                    {
                        await onComplete(calls).ConfigureAwait(false);
                    }
                },
            };

            await new CoreToolScheduler(options).ScheduleAsync(requests, toolCancellationToken).ConfigureAwait(false);
            return completed is null ? [] : [.. completed.Select(Settle)];
        }

        private static AgentLoopSettledCall Settle(CompletedToolCall call) => new(call.Status, call.Request, call.Response);
    }
}
