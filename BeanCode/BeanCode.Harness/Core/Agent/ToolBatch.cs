using BeanCode.Harness.Core.Chat;
using BeanCode.Harness.Core.Events;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Scheduling;
using BeanCode.Harness.Core.Tools;
using static BeanCode.Harness.Core.Events.DuplicateProviderToolCall;

namespace BeanCode.Harness.Core.Agent;

/// <summary>
/// One tool batch of the loop (<c>runToolBatch</c>, <c>agent-loop.ts:514-775</c>): duplicates, selection, one
/// executor run, the results in request order.
/// </summary>
/// <remarks>
/// <see cref="RunAsync"/> is single-flow: it touches <see cref="AgentLoopDuplicateState"/> and its result maps
/// only before and after the executor runs. The one exception is the launch bookkeeping the executor calls
/// back into (<c>BeforeLaunch</c>), which an executor may drive from several threads; that part is guarded by
/// a small private lock so offers stay serial and in request order (trap T-03).
/// </remarks>
public static class ToolBatch
{
    public static async Task<ToolBatchResult> RunAsync(IReadOnlyList<ToolCallRequestInfo> calls, ToolBatchOptions options)
    {
        var host = options.Host ?? AgentLoopHostBase.Default;
        var toolSignal = options.ToolSignal ?? options.Signal;

        AgentLoopDuplicateState DuplicateStateFor(ToolCallRequestInfo request) =>
            options.DuplicateStateForCall?.Invoke(request) ?? options.Duplicates;

        static string? ProviderKey(ToolCallRequestInfo request) =>
            request.ProviderCallId ?? (string.IsNullOrEmpty(request.CallId) ? null : request.CallId);

        bool IsReplay(ToolCallRequestInfo request, AgentLoopDuplicateState state)
        {
            var key = ProviderKey(request);
            return !string.IsNullOrEmpty(key)
                && ToolCallIdUtils.IsReplayOfHandledToolCall(
                    state.Handled,
                    key,
                    ToolCallIdUtils.GetCachedToolCallFingerprint(request, request.Name, request.Args));
        }

        // Dedupe by call id: later duplicates are "repeated" and are answered once after the executed calls.
        var seenCallIds = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<ToolCallRequestInfo>();
        var repeated = new List<ToolCallRequestInfo>();
        foreach (var request in calls)
        {
            if (!string.IsNullOrEmpty(request.CallId) && seenCallIds.Contains(request.CallId))
            {
                repeated.Add(request);
                continue;
            }

            if (!string.IsNullOrEmpty(request.CallId))
            {
                seenCallIds.Add(request.CallId);
            }

            unique.Add(request);
        }

        // Group by duplicate state (reference identity), in first-seen order.
        var callsByDuplicateState = new List<(AgentLoopDuplicateState State, List<ToolCallRequestInfo> Group)>();
        foreach (var request in unique.Concat(repeated))
        {
            var state = DuplicateStateFor(request);
            var entry = callsByDuplicateState.FindIndex(e => ReferenceEquals(e.State, state));
            if (entry >= 0)
            {
                callsByDuplicateState[entry].Group.Add(request);
            }
            else
            {
                callsByDuplicateState.Add((state, [request]));
            }
        }

        foreach (var (state, group) in callsByDuplicateState)
        {
            if (FindRepeatedDuplicateProviderToolCall(group, ProviderKey, request => IsReplay(request, state), state.Responded) is not null)
            {
                return new ToolBatchResult([], null, AgentLoopStopReason.DuplicateProviderCall);
            }
        }

        var results = new Dictionary<ToolCallRequestInfo, AgentLoopToolResult>(ReferenceEqualityComparer.Instance);
        var ended = false;

        void Deliver(AgentLoopToolResult result)
        {
            results[result.Request] = result;
            if (host.OnToolResult(result))
            {
                ended = true;
            }
        }

        void Answer(ToolCallRequestInfo request, ToolCallResponseInfo response, AgentLoopToolResultOrigin origin) =>
            Deliver(new AgentLoopToolResult(
                request,
                request,
                response,
                response.Error is not null ? ToolCallStatus.Error : ToolCallStatus.Success,
                origin));

        var executable = new List<ToolCallRequestInfo>();
        foreach (var request in unique)
        {
            var key = ProviderKey(request);
            var state = DuplicateStateFor(request);
            if (!string.IsNullOrEmpty(key) && IsReplay(request, state))
            {
                MarkDuplicateProviderToolCallResponseSent(key, state.Responded);
                Answer(request, CreateDuplicateProviderToolCallResponse(request), AgentLoopToolResultOrigin.Replayed);
                continue;
            }

            if (!string.IsNullOrEmpty(key))
            {
                // First occurrence wins: a provider id keeps naming the call that first executed under it.
                ToolCallIdUtils.RecordHandledToolCall(
                    state.Handled,
                    key,
                    ToolCallIdUtils.GetCachedToolCallFingerprint(request, request.Name, request.Args));
            }

            executable.Add(request);
        }

        var selected = new HashSet<ToolCallRequestInfo>(host.SelectCalls(executable, calls), ReferenceEqualityComparer.Instance);
        var toRun = executable.Where(selected.Contains).ToList();
        var outputHandlers = new Dictionary<string, OutputUpdateHandler>(StringComparer.Ordinal);
        foreach (var request in toRun)
        {
            if (host.OutputHandler(request) is { } handler)
            {
                outputHandlers[request.CallId] = handler;
            }
        }

        // The executor offers each launch through BeforeLaunch; calls are offered to the host serially, in
        // request order (`offerUntil`), even for a call the scheduler settled without launching it.
        var gate = new Lock();
        var launches = new Dictionary<string, bool>(StringComparer.Ordinal);
        var offered = 0;

        void OfferUntil(int end, IReadOnlyList<AgentLoopSettledCall> settled)
        {
            lock (gate)
            {
                for (; offered < end; offered++)
                {
                    var request = toRun[offered];
                    launches[request.CallId] = host.BeforeToolLaunch(request, settled);
                }
            }
        }

        bool LaunchOffered(string callId)
        {
            lock (gate)
            {
                return launches.TryGetValue(callId, out var launch) && launch;
            }
        }

        IReadOnlyList<AgentLoopSettledCall> completed = [];
        if (toRun.Count > 0)
        {
            completed = await options.Executor.RunAsync(
                toRun,
                toolSignal,
                new AgentLoopExecutorHooks(
                    beforeLaunch: (request, settled) =>
                    {
                        OfferUntil(toRun.FindIndex(r => r.CallId == request.CallId) + 1, settled);
                        return LaunchOffered(request.CallId);
                    },
                    output: (callId, chunk) =>
                    {
                        if (outputHandlers.TryGetValue(callId, out var handler))
                        {
                            handler(callId, chunk);
                        }
                    })).ConfigureAwait(false);
        }

        OfferUntil(toRun.Count, completed);
        var completedByCallId = new Dictionary<string, AgentLoopSettledCall>(StringComparer.Ordinal);
        foreach (var call in completed)
        {
            completedByCallId[call.Request.CallId] = call;
        }

        var aborted = options.Signal.IsCancellationRequested;
        var terminateTurn = false;
        foreach (var request in toRun)
        {
            if (!completedByCallId.TryGetValue(request.CallId, out var call) || !LaunchOffered(request.CallId))
            {
                continue;
            }

            terminateTurn |= call.Response.TerminateTurn;
            // TODO(port): S-06 recordCompletedToolCall (client tool-call stats) — skipped because tool-call stats are not ported
            // TODO(port): S-04 plan-mode entry batch boundary (siblings of enter_plan_mode are not counted) — skipped because plan mode is Phase 3
            Deliver(new AgentLoopToolResult(request, call.Request, call.Response, call.Status, AgentLoopToolResultOrigin.Executed));
        }

        // Nothing is sent after an abort, which the surface routes, unless a result already ended the loop.
        if (aborted && !ended && options.KeepCancelledResults == KeepCancelledResults.None)
        {
            return new ToolBatchResult([], null, AgentLoopStopReason.Cancelled);
        }

        var keepOnlyLaunched = aborted && options.KeepCancelledResults == KeepCancelledResults.Launched;
        if (!keepOnlyLaunched)
        {
            foreach (var request in executable)
            {
                if (results.ContainsKey(request))
                {
                    continue;
                }

                Answer(request, SkippedResponse(request, host.SkippedOutput(request)), AgentLoopToolResultOrigin.Skipped);
            }

            foreach (var request in repeated)
            {
                var key = ProviderKey(request);
                if (string.IsNullOrEmpty(key))
                {
                    continue;
                }

                MarkDuplicateProviderToolCallResponseSent(key, DuplicateStateFor(request).Responded);
                Answer(request, CreateDuplicateProviderToolCallResponse(request), AgentLoopToolResultOrigin.Duplicate);
            }
        }

        var ordered = (keepOnlyLaunched ? toRun : calls)
            .Select(request => results.GetValueOrDefault(request))
            .OfType<AgentLoopToolResult>()
            .ToList();

        // TODO(port): S-05 finalizeToolResponses (aggregate batch budget 200000, output provenance/recovery metadata) — skipped because Phase 1 has no batch budget machinery; results are sent as they are
        // TODO(port): S-03 per-result chat recording (recordToolResult) — skipped because session recording is Phase 2
        var parts = new List<Part>();
        var responses = new List<ToolBatchResponse>();
        foreach (var result in ordered)
        {
            parts.AddRange(result.Response.ResponseParts);
            responses.Add(new ToolBatchResponse(result.Request.CallId, result.Response.ResponseParts));
        }

        if (aborted && !ended)
        {
            return new ToolBatchResult(parts, responses, AgentLoopStopReason.Cancelled);
        }

        if (ended)
        {
            return new ToolBatchResult(parts, responses, AgentLoopStopReason.SurfaceEnded);
        }

        if (terminateTurn && host.EndsOnTerminateTurn())
        {
            return new ToolBatchResult(parts, responses, AgentLoopStopReason.ToolEndedTurn);
        }

        return new ToolBatchResult(parts, responses);
    }

    private static ToolCallResponseInfo SkippedResponse(ToolCallRequestInfo request, string output) => new()
    {
        CallId = request.CallId,
        ResponseParts =
        [
            new Part
            {
                FunctionResponse = new FunctionResponse
                {
                    Id = request.CallId,
                    Name = request.Name,
                    Response = new System.Text.Json.Nodes.JsonObject { ["output"] = output },
                },
            },
        ],
        ResultDisplay = output,
        ExecutionStatus = ToolExecutionStatus.NotStarted,
    };
}
