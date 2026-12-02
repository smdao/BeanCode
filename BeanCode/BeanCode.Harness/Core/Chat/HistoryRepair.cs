using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Genai;

namespace BeanCode.Harness.Core.Chat;

/// <summary>A call id and the tool name it was made for.</summary>
public sealed record RepairedCall(string CallId, string Name);

/// <summary>What <see cref="HistoryRepair.RepairOrphanedToolUseTurns"/> did (<c>injected</c> / <c>droppedDuplicates</c>).</summary>
public sealed record RepairResult(IReadOnlyList<RepairedCall> Injected, IReadOnlyList<RepairedCall> DroppedDuplicates);

/// <summary>Options of <see cref="HistoryRepair.RepairOrphanedToolUseTurns"/> (<c>RepairOrphanedToolUseOptions</c>).</summary>
public sealed class RepairOrphanedToolUseOptions
{
    /// <summary>Call ids that must not get a synthesized response.</summary>
    public IReadOnlySet<string>? PreserveCallIds { get; init; }
}

/// <summary>
/// The partial-tool_use repair subsystem (<c>llm-chat.ts:2067-2446</c>, plan D-19). Anthropic-compatible backends reject a
/// request whose <c>user[tool_result]</c> blocks are not at the head of the user message right after the
/// <c>model[tool_use]</c> they answer, so every <c>model[functionCall]</c> is closed: a missing response is SYNTHESIZED, a real
/// response from a non-adjacent later user turn is HOISTED into the adjacent one (head-insert after the existing function
/// responses), and duplicate responses for one id are DROPPED. Scan, decision and mutation are separate phases so index
/// drift can only happen in <see cref="ApplyRepair"/>.
/// </summary>
public static class HistoryRepair
{
    /// <summary><c>ORPHAN_TOOL_USE_REPAIR_REASON</c>: the error text of a synthesized response.</summary>
    public const string OrphanToolUseRepairReason =
        "Tool execution result was not recorded — likely interrupted by network "
        + "failure, abort, or process exit. Treat as failure and retry if needed.";

    /// <summary>
    /// Detects the synthesized <c>functionResponse</c> this subsystem plants. The discriminator is the sentinel text AND the
    /// single-key <c>response</c> object, so a genuine failure whose error merely quotes the sentinel is never mistaken for a
    /// placeholder (<c>isSynthesizedRepairPart</c>).
    /// </summary>
    public static bool IsSynthesizedRepairPart(Part part)
    {
        ArgumentNullException.ThrowIfNull(part);
        var fr = part.FunctionResponse;
        if (string.IsNullOrEmpty(fr?.Id) || fr.Response is not { } response)
        {
            return false;
        }

        return response.Count == 1
            && response["error"] is JsonValue error
            && error.TryGetValue<string>(out var text)
            && string.Equals(text, OrphanToolUseRepairReason, StringComparison.Ordinal);
    }

    private sealed record FrLocation(int TurnIdx, int PartIdx, Part Part);

    private sealed record ScanResult(
        int ModelIdx,
        List<KeyValuePair<string, string>> Expected,
        Dictionary<string, List<FrLocation>> Matched,
        int ScanEnd,
        int AdjacentIdx);

    private sealed class RepairPlan
    {
        public required int ModelIdx { get; init; }

        public required int ScanEnd { get; init; }

        public required int AdjacentIdx { get; init; }

        public required List<(string CallId, string Name)> SynthesizeIds { get; set; }

        public required List<Part> HoistedParts { get; init; }

        public required List<(int TurnIdx, int PartIdx)> RemovalTargets { get; init; }

        public required List<RepairedCall> DroppedDuplicates { get; init; }
    }

    /// <summary>
    /// SCAN: every <c>functionCall.id → name</c> of the model turn at <paramref name="modelIdx"/> (in order) and EVERY
    /// <c>functionResponse.id → location</c> in the consecutive user turns that follow. Pure read.
    /// </summary>
    private static ScanResult ScanModelTurn(IReadOnlyList<Content> history, int modelIdx)
    {
        var expected = new List<KeyValuePair<string, string>>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in history[modelIdx].Parts ?? [])
        {
            if (part.FunctionCall is { Id: { Length: > 0 } id } fc)
            {
                if (seenIds.Add(id))
                {
                    expected.Add(new KeyValuePair<string, string>(id, fc.Name ?? "unknown"));
                }
                else
                {
                    // A JS Map keeps the first position and the last value.
                    var index = expected.FindIndex(e => e.Key == id);
                    expected[index] = new KeyValuePair<string, string>(id, fc.Name ?? "unknown");
                }
            }
        }

        var matched = new Dictionary<string, List<FrLocation>>(StringComparer.Ordinal);
        var scanIdx = modelIdx + 1;
        // TODO(port): S-46 skipping a degraded "(request timeout)" model placeholder between the call and its result — skipped because gateway fail-fast placeholders are not detected
        var adjacentIdx = scanIdx;
        while (scanIdx < history.Count && history[scanIdx].Role == "user")
        {
            var parts = history[scanIdx].Parts ?? [];
            for (var pIdx = 0; pIdx < parts.Count; pIdx++)
            {
                var part = parts[pIdx];
                var id = part.FunctionResponse?.Id;
                if (!string.IsNullOrEmpty(id))
                {
                    if (!matched.TryGetValue(id, out var list))
                    {
                        matched[id] = list = [];
                    }

                    list.Add(new FrLocation(scanIdx, pIdx, part));
                }
            }

            scanIdx++;
        }

        return new ScanResult(modelIdx, expected, matched, scanIdx, adjacentIdx);
    }

    /// <summary>
    /// DECISION: no match → SYNTHESIZE; first match adjacent → leave it; first match non-adjacent → HOIST. Every duplicate
    /// beyond the first is always dropped. Pure compute.
    /// </summary>
    private static RepairPlan PlanRepair(ScanResult scan)
    {
        var synthesizeIds = new List<(string, string)>();
        var hoistedParts = new List<Part>();
        var removalTargets = new List<(int, int)>();
        var droppedDuplicates = new List<RepairedCall>();

        foreach (var (id, name) in scan.Expected)
        {
            if (!scan.Matched.TryGetValue(id, out var locations) || locations.Count == 0)
            {
                synthesizeIds.Add((id, name));
                continue;
            }

            // The first copy is the canonical survivor; payloads for one id should be identical, and if they are not
            // the wire is already corrupt and the backend rejects it regardless.
            var survivor = locations[0];
            if (survivor.TurnIdx != scan.AdjacentIdx)
            {
                hoistedParts.Add(survivor.Part);
                removalTargets.Add((survivor.TurnIdx, survivor.PartIdx));
            }

            for (var k = 1; k < locations.Count; k++)
            {
                removalTargets.Add((locations[k].TurnIdx, locations[k].PartIdx));
                droppedDuplicates.Add(new RepairedCall(id, name));
            }
        }

        return new RepairPlan
        {
            ModelIdx = scan.ModelIdx,
            ScanEnd = scan.ScanEnd,
            AdjacentIdx = scan.AdjacentIdx,
            SynthesizeIds = synthesizeIds,
            HoistedParts = hoistedParts,
            RemovalTargets = removalTargets,
            DroppedDuplicates = droppedDuplicates,
        };
    }

    /// <summary>
    /// MUTATION: applies the plan to <paramref name="history"/> in place (entries are replaced, never edited — trap T-12).
    /// Returns the number of new user turns inserted ahead of the cursor (0 or 1). Order: (1) remove targets descending,
    /// (2) drop user turns left empty after the adjacent one, (3) HEAD-insert at that user turn or splice a new user turn
    /// there. Head insertion is load-bearing: tail-append re-triggers the wedge the repair exists to prevent.
    /// </summary>
    private static int ApplyRepair(List<Content> history, RepairPlan plan, string reason)
    {
        if (plan.SynthesizeIds.Count == 0 && plan.RemovalTargets.Count == 0)
        {
            return 0;
        }

        var syntheticParts = plan.SynthesizeIds.Select(s => new Part
        {
            FunctionResponse = new FunctionResponse
            {
                Id = s.CallId,
                Name = s.Name,
                Response = new JsonObject { ["error"] = reason },
            },
        });
        List<Part> partsToInject = [.. syntheticParts, .. plan.HoistedParts];

        // (1) Remove targets, descending so indices stay valid.
        var removals = plan.RemovalTargets.OrderByDescending(r => r.TurnIdx).ThenByDescending(r => r.PartIdx).ToList();
        foreach (var (turnIdx, partIdx) in removals)
        {
            if (history[turnIdx].Parts is { } turnParts)
            {
                var copy = new List<Part>(turnParts);
                copy.RemoveAt(partIdx);
                history[turnIdx] = history[turnIdx] with { Parts = copy };
            }
        }

        // (2) Drop now-empty user turns after the resolved adjacent turn (the adjacent turn itself is rewritten below).
        var adjacentIdx = plan.AdjacentIdx;
        for (var j = plan.ScanEnd - 1; j > adjacentIdx; j--)
        {
            if (j < history.Count && history[j].Role == "user" && (history[j].Parts?.Count ?? 0) == 0)
            {
                history.RemoveAt(j);
            }
        }

        if (partsToInject.Count == 0)
        {
            return 0;
        }

        // (3) Place the new parts at the head of the adjacent user turn, or insert a fresh user turn at the adjacency.
        if (adjacentIdx < history.Count && history[adjacentIdx].Role == "user")
        {
            var existing = history[adjacentIdx].Parts ?? [];
            var firstNonFr = -1;
            for (var i = 0; i < existing.Count; i++)
            {
                if (existing[i].FunctionResponse is null)
                {
                    firstNonFr = i;
                    break;
                }
            }

            var insertAt = firstNonFr == -1 ? existing.Count : firstNonFr;
            List<Part> merged = [.. existing.Take(insertAt), .. partsToInject, .. existing.Skip(insertAt)];
            history[adjacentIdx] = history[adjacentIdx] with { Parts = merged };
            return 0;
        }

        history.Insert(Math.Min(adjacentIdx, history.Count), new Content { Role = "user", Parts = partsToInject });
        return 1;
    }

    /// <summary>
    /// Walks <paramref name="history"/> forward, planning and applying the repair for each <c>model[functionCall]</c> turn in
    /// turn. The cursor advances past a freshly inserted user turn so it is not revisited. Mutates the list in place.
    /// </summary>
    public static RepairResult RepairOrphanedToolUseTurns(
        List<Content> history,
        string? reason = null,
        RepairOrphanedToolUseOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(history);
        reason ??= OrphanToolUseRepairReason;

        var injected = new List<RepairedCall>();
        var droppedDuplicates = new List<RepairedCall>();
        var preserve = options?.PreserveCallIds;

        for (var i = 0; i < history.Count; i++)
        {
            if (history[i].Role != "model")
            {
                continue;
            }

            var scan = ScanModelTurn(history, i);
            if (scan.Expected.Count == 0)
            {
                continue;
            }

            var plan = PlanRepair(scan);
            if (preserve is { Count: > 0 })
            {
                plan.SynthesizeIds = plan.SynthesizeIds.Where(s => !preserve.Contains(s.CallId)).ToList();
            }

            if (plan.SynthesizeIds.Count == 0 && plan.RemovalTargets.Count == 0)
            {
                continue;
            }

            var insertedBefore = ApplyRepair(history, plan, reason);
            // Only synthesized ids feed `injected`: hoisted ids reference real responses that were already in history
            // (just relocated), so the scheduler's dedup handles them naturally.
            foreach (var (callId, name) in plan.SynthesizeIds)
            {
                injected.Add(new RepairedCall(callId, name));
            }

            droppedDuplicates.AddRange(plan.DroppedDuplicates);
            i += insertedBefore;
        }

        return new RepairResult(injected, droppedDuplicates);
    }
}
