using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Diagnostics;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Providers;

namespace BeanCode.Harness.Core.Chat;

/// <summary>
/// The conversation with the model (<c>LlmChat</c>, <c>core/llm-chat.ts</c>): keeps the history, sends one message at a time
/// and streams the answer, with the recovery machinery a long agent session needs — replay and continuation after a cut
/// stream, invalid-stream retries, rate-limit and HTTP-establishment retries, MAX_TOKENS escalation and recovery, and the
/// repair of tool calls that never got a response.
/// </summary>
/// <remarks>
/// <para>Concurrency: one send is in flight at a time (a second send waits until the first stream was consumed and
/// disposed — enumerate the returned stream and dispose it). The history is guarded by one lock; the accessors return deep
/// copies, and history entries are immutable records that are replaced, never edited (trap T-12).</para>
/// <para>Skipped (see the register): compression and token accounting (S-40), recovery overlap de-dup (S-41), the model
/// fallback chain (S-42), XML tool-call fallback (S-43), prepared requests/hooks/telemetry (S-44), auto-memory (S-45),
/// recording (S-03).</para>
/// </remarks>
public sealed partial class LlmChat : ILlmChat
{
    private static readonly DebugLogger Logger = DebugLogger.Create("BEANCODE_CHAT");

    private readonly IContentGenerator _generator;
    private readonly LlmChatOptions _options;
    private readonly IDelayProvider _delay;
    private readonly HttpRetryOptions _httpRetry;
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    // One lock guards the history, the generation config and the partial-push marker.
    private readonly Lock _state = new();
    private List<Content> _history = [];
    private string? _systemInstruction;
    private IReadOnlyList<Tool>? _tools;

    // The index of the in-memory model turn holding a partial tool_use (the recording record of upstream's marker pair is
    // chat recording, S-03). Set and cleared together with every history mutation; role-checked before use.
    private int? _pendingPartialAssistantTurnIndex;

    private string? _lastObservedClosedFinishReason;
    private int _userContentPushCount;

    public LlmChat(
        IContentGenerator generator,
        LlmChatOptions? options = null,
        string? systemInstruction = null,
        IReadOnlyList<Tool>? tools = null,
        IDelayProvider? delay = null,
        IEnumerable<Content>? history = null)
    {
        ArgumentNullException.ThrowIfNull(generator);
        _generator = generator;
        _options = options ?? new LlmChatOptions();
        _delay = delay ?? SystemDelayProvider.Instance;
        var extraCodes = _options.ExtraRateLimitCodes;
        _httpRetry = new HttpRetryOptions
        {
            MaxAttempts = _options.Http.MaxAttempts,
            InitialDelayMs = _options.Http.InitialDelayMs,
            MaxDelayMs = _options.Http.MaxDelayMs,
            SingleAttempt = _options.Http.SingleAttempt,
            JitterRatio = _options.Http.JitterRatio,
            Random = _options.Http.Random,
            OnRetry = _options.Http.OnRetry,
            ExtraRetryErrorCodes = extraCodes,
            // Establishment predicate of llm-chat.ts:6300-6330 unless the host supplied its own.
            ShouldRetryOnError = _options.Http.ShouldRetryOnError ?? (error => HttpRetry.ShouldRetryEstablishment(error, extraCodes)),
        };
        _systemInstruction = systemInstruction;
        _tools = tools;
        if (history is not null)
        {
            var copy = HistoryCloning.CloneAll(history);
            CuratedHistory.ValidateHistory(copy);
            _history = copy;
        }
    }

    // ---- configuration ------------------------------------------------------------------------------------------------

    public void SetSystemInstruction(string systemInstruction)
    {
        lock (_state)
        {
            _systemInstruction = systemInstruction;
        }
    }

    public void SetTools(IReadOnlyList<Tool> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        lock (_state)
        {
            _tools = tools;
        }
    }

    /// <summary>The request config of one send: the chat's system instruction and tools, overridden by the caller's config.</summary>
    private GenerateContentConfig MergeConfig(GenerateContentConfig? callerConfig)
    {
        lock (_state)
        {
            return new GenerateContentConfig
            {
                SystemInstruction = callerConfig?.SystemInstruction ?? _systemInstruction,
                Tools = callerConfig?.Tools ?? _tools,
                MaxOutputTokens = callerConfig?.MaxOutputTokens,
                Temperature = callerConfig?.Temperature,
                TopP = callerConfig?.TopP,
            };
        }
    }

    // ---- history reads ------------------------------------------------------------------------------------------------

    /// <summary>
    /// The chat history as deep copies. The <em>curated</em> history holds only the valid turns that later requests send
    /// (invalid model runs dropped, adjacent user turns merged); the comprehensive one holds everything.
    /// </summary>
    public IReadOnlyList<Content> GetHistory(bool curated = false)
    {
        lock (_state)
        {
            return HistoryCloning.CloneAll(curated ? CuratedHistory.ExtractCuratedHistory(_history) : _history);
        }
    }

    /// <summary>A deep-copied tail of the history, so callers that need recent context do not clone the whole session.</summary>
    public IReadOnlyList<Content> GetHistoryTail(int count, bool curated = false)
    {
        if (count <= 0)
        {
            return [];
        }

        lock (_state)
        {
            var source = curated ? CuratedHistory.ExtractCuratedHistory(_history) : _history;
            return HistoryCloning.CloneAll(source.TakeLast(count));
        }
    }

    /// <summary>
    /// The tail of the history without cloning the payload objects; for hot read-only paths. Entries are immutable records;
    /// callers must not mutate the <c>JsonObject</c> leaves.
    /// </summary>
    public IReadOnlyList<Content> GetHistoryTailShallow(int count, bool curated = false)
    {
        if (count <= 0)
        {
            return [];
        }

        lock (_state)
        {
            var source = curated ? CuratedHistory.ExtractCuratedHistory(_history) : _history;
            return [.. source.TakeLast(count)];
        }
    }

    /// <summary>A defensive copy of the last raw history entry, or <c>null</c> when the history is empty.</summary>
    public Content? GetLastHistoryEntry() => GetHistoryTail(1).FirstOrDefault();

    public int GetHistoryLength()
    {
        lock (_state)
        {
            return _history.Count;
        }
    }

    /// <summary>
    /// How many user-content pushes survived into the history; compare before and after a send to learn whether the content
    /// landed (a history-length delta cannot tell once compression exists).
    /// </summary>
    public int GetUserContentPushCount()
    {
        lock (_state)
        {
            return _userContentPushCount;
        }
    }

    /// <summary>The <c>functionResponse.id</c> of every user turn (walk only, no clone).</summary>
    public IReadOnlySet<string> GetHistoryFunctionResponseIds()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        lock (_state)
        {
            foreach (var entry in _history.Where(e => e.Role == "user"))
            {
                foreach (var part in entry.Parts ?? [])
                {
                    if (!string.IsNullOrEmpty(part.FunctionResponse?.Id))
                    {
                        ids.Add(part.FunctionResponse.Id);
                    }
                }
            }
        }

        return ids;
    }

    /// <summary>The ids whose answering <c>functionResponse</c> is a synthesized orphan-repair placeholder.</summary>
    public IReadOnlySet<string> GetSynthesizedRepairCallIds()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        lock (_state)
        {
            foreach (var entry in _history.Where(e => e.Role == "user"))
            {
                foreach (var part in entry.Parts ?? [])
                {
                    if (!string.IsNullOrEmpty(part.FunctionResponse?.Id) && HistoryRepair.IsSynthesizedRepairPart(part))
                    {
                        ids.Add(part.FunctionResponse.Id);
                    }
                }
            }
        }

        return ids;
    }

    /// <summary>
    /// Replaces the synthesized placeholder answering <paramref name="callId"/> with the tool's real response parts, in the
    /// placeholder's slot (the adjacency-correct position the repair chose). Returns <c>false</c>, leaving the history
    /// untouched, when the id is answered by a genuine response or not at all.
    /// </summary>
    public bool ReplaceSynthesizedToolResponse(string callId, IReadOnlyList<Part> realParts)
    {
        ArgumentNullException.ThrowIfNull(realParts);
        lock (_state)
        {
            for (var turn = 0; turn < _history.Count; turn++)
            {
                var entry = _history[turn];
                if (entry.Role != "user" || entry.Parts is not { } parts)
                {
                    continue;
                }

                for (var i = 0; i < parts.Count; i++)
                {
                    if (parts[i].FunctionResponse?.Id != callId)
                    {
                        continue;
                    }

                    if (!HistoryRepair.IsSynthesizedRepairPart(parts[i]))
                    {
                        return false;
                    }

                    List<Part> replaced = [.. parts.Take(i), .. realParts.Select(HistoryCloning.Clone), .. parts.Skip(i + 1)];
                    _history[turn] = entry with { Parts = replaced };
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Handled tool-call id → (name, args) fingerprint, for duplicate provider-id replay detection: model-turn
    /// <c>functionCall</c>s whose id has a matching user-turn <c>functionResponse</c>. A loop-skipped result pairs with its
    /// call on the wire without making it count as handled; a provider id (alias) counts through its result's id.
    /// </summary>
    public IReadOnlyDictionary<string, string> GetHistoryToolCallFingerprints(ISet<string>? onlyCallIds = null)
    {
        // TODO(port): S-47 legacy loop-skipped responses recognised by their error text (isLegacyLoopSkippedResponse) — skipped because they only occur in legacy transcripts
        lock (_state)
        {
            var responses = new Dictionary<string, Part>(StringComparer.Ordinal);
            foreach (var entry in _history.Where(e => e.Role == "user"))
            {
                foreach (var part in entry.Parts ?? [])
                {
                    if (!string.IsNullOrEmpty(part.FunctionResponse?.Id))
                    {
                        responses.TryAdd(part.FunctionResponse.Id, part);
                    }
                }
            }

            var handled = new Dictionary<string, string>(StringComparer.Ordinal);
            var aliasSources = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in _history.Where(e => e.Role != "user"))
            {
                foreach (var part in entry.Parts ?? [])
                {
                    var functionCall = part.FunctionCall;
                    if (string.IsNullOrEmpty(functionCall?.Id) || handled.ContainsKey(functionCall.Id))
                    {
                        continue;
                    }

                    if (!responses.TryGetValue(functionCall.Id, out var response))
                    {
                        continue;
                    }

                    if (response.PartMetadata?[Part.ToolLoopSkippedMetadata] is JsonValue skipped
                        && skipped.TryGetValue<bool>(out var wasSkipped)
                        && wasSkipped)
                    {
                        continue;
                    }

                    handled[functionCall.Id] = ToolCallIdUtils.GetFunctionCallFingerprint(functionCall);
                    if (part.PartMetadata?[Part.ProviderToolCallIdMetadata] is JsonValue idNode
                        && idNode.TryGetValue<string>(out var providerId)
                        && !aliasSources.ContainsKey(providerId)
                        && !HistoryRepair.IsSynthesizedRepairPart(response))
                    {
                        aliasSources[providerId] = functionCall.Id;
                    }
                }
            }

            var selected = onlyCallIds is null
                ? new Dictionary<string, string>(handled, StringComparer.Ordinal)
                : handled.Where(pair => onlyCallIds.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            foreach (var (providerId, callId) in aliasSources)
            {
                if (!handled.ContainsKey(providerId) && (onlyCallIds is null || onlyCallIds.Contains(callId)))
                {
                    selected[providerId] = handled[callId];
                }
            }

            return selected;
        }
    }

    // ---- history writes -----------------------------------------------------------------------------------------------

    /// <summary>Clears the history.</summary>
    public void ClearHistory()
    {
        lock (_state)
        {
            _history = [];
            ClearPendingPartialStateLocked();
        }
    }

    /// <summary>Appends an entry (a copy is stored).</summary>
    public void AddHistory(Content content)
    {
        ArgumentNullException.ThrowIfNull(content);
        lock (_state)
        {
            _history.Add(HistoryCloning.Clone(content));
            if (_pendingPartialAssistantTurnIndex is not null)
            {
                Logger.Error("[INVARIANT_VIOLATION] AddHistory called while a partial-push marker is active — clearing it.");
            }

            ClearPendingPartialStateLocked();
        }
    }

    /// <summary>Replaces the whole history (a copy is stored).</summary>
    public void SetHistory(IEnumerable<Content> history)
    {
        ArgumentNullException.ThrowIfNull(history);
        var copy = HistoryCloning.CloneAll(history);
        lock (_state)
        {
            _history = copy;
            ClearPendingPartialStateLocked();
        }
    }

    /// <summary>Keeps the first <paramref name="keepCount"/> entries.</summary>
    public void TruncateHistory(int keepCount)
    {
        lock (_state)
        {
            _history = [.. _history.Take(Math.Max(0, keepCount))];
            ClearPendingPartialStateLocked();
        }
    }

    /// <summary>Removes every thought part (and the entries that held nothing else).</summary>
    public void StripThoughtsFromHistory()
    {
        lock (_state)
        {
            _history = [.. _history.Select(CuratedHistory.StripThoughtParts).OfType<Content>()];
            ClearPendingPartialStateLocked();
        }
    }

    /// <summary>
    /// Pops the orphaned trailing user entries: in a valid conversation the last entry is a model response, so trailing
    /// user entries are leftovers of a request that failed. Returns what was removed, oldest first.
    /// </summary>
    public IReadOnlyList<Content> StripOrphanedUserEntriesFromHistory()
    {
        // TODO(port): S-44 recoveryHistoryBoundary/completedToolCallIds (the boundary is always 0 here) — skipped because completed-tool-call ids are legacy transcript handling
        // TODO(port): S-90 stopping at system-reminder and agent-envelope entries (isSystemReminderContent, isAgentEnvelopeContent) — skipped because plan mode with system reminders and session agents are Phase 3
        var stripped = new List<Content>();
        lock (_state)
        {
            while (_history.Count > 0 && _history[^1].Role == "user")
            {
                stripped.Insert(0, _history[^1]);
                _history.RemoveAt(_history.Count - 1);
            }

            ClearPendingPartialStateLocked();
        }

        return stripped;
    }

    /// <summary>
    /// Closes every dangling <c>model[functionCall]</c> of the history (<see cref="HistoryRepair"/>): synthesizes, hoists and
    /// drops responses. Returns the synthesized ids so a late real result can replace its placeholder.
    /// </summary>
    public RepairResult RepairOrphanedToolUseTurns(string? reason = null, RepairOrphanedToolUseOptions? options = null)
    {
        lock (_state)
        {
            return HistoryRepair.RepairOrphanedToolUseTurns(_history, reason, options);
        }
    }

    // ---- partial-push marker --------------------------------------------------------------------------------------------

    /// <summary>The partial-push marker (test hook: the marker only lives within one send, so tests plant it here).</summary>
    internal int? PendingPartialAssistantTurnIndex
    {
        get
        {
            lock (_state)
            {
                return _pendingPartialAssistantTurnIndex;
            }
        }

        set
        {
            lock (_state)
            {
                _pendingPartialAssistantTurnIndex = value;
            }
        }
    }

    /// <summary>The marker is paired with every history mutation: a stale index must never splice an unrelated turn.</summary>
    private void ClearPendingPartialStateLocked() => _pendingPartialAssistantTurnIndex = null;

    private void ClearPendingPartialState()
    {
        lock (_state)
        {
            ClearPendingPartialStateLocked();
        }
    }

    /// <summary>Rolls back the partial assistant turn of a failed attempt (index and role are both checked).</summary>
    private void PopPendingPartialAssistantTurn()
    {
        lock (_state)
        {
            if (_pendingPartialAssistantTurnIndex is not { } index)
            {
                return;
            }

            if (_history.Count > index && _history[index].Role == "model")
            {
                _history.RemoveAt(index);
            }
            else
            {
                Logger.Warn($"[PARTIAL_POP] Splice skipped: idx={index}, historyLength={_history.Count}, roleAtIdx={(index < _history.Count ? _history[index].Role : "undefined")}");
            }

            ClearPendingPartialStateLocked();
        }
    }

    // ---- small locked helpers used by the send loop ---------------------------------------------------------------------

    private void HistoryAdd(Content content)
    {
        lock (_state)
        {
            _history.Add(content);
        }
    }

    private Content? HistoryLast()
    {
        lock (_state)
        {
            return _history.Count > 0 ? _history[^1] : null;
        }
    }

    private void HistoryAddPartial(Content content)
    {
        lock (_state)
        {
            _history.Add(content);
            _pendingPartialAssistantTurnIndex = _history.Count - 1;
        }
    }

    /// <summary>
    /// Merges <paramref name="pairCount"/> trailing (userRecovery, modelContinuation) pairs back into the model turn that
    /// precedes them, so the internal recovery control prompt does not persist in durable history as if the user sent it.
    /// Expected tail per iteration: <c>[..., precedingModel, userRecovery, modelContinuation]</c>; a pair that does not match
    /// that shape stops the merge defensively.
    /// </summary>
    private void CoalesceRecoveryPairs(int pairCount)
    {
        lock (_state)
        {
            for (var i = 0; i < pairCount; i++)
            {
                var len = _history.Count;
                if (len < 3)
                {
                    return;
                }

                var modelContinuation = _history[len - 1];
                var userRecovery = _history[len - 2];
                var precedingModel = _history[len - 3];
                if (modelContinuation.Role != "model" || userRecovery.Role != "user" || precedingModel.Role != "model")
                {
                    return;
                }

                // Re-run the trailing-only dangling-thought check BEFORE merging: after the merge the dangling episode is
                // no longer trailing.
                var precedingParts = new List<Part>(precedingModel.Parts ?? []);
                if (precedingModel.Parts is not null)
                {
                    ModelResponseParts.DropDanglingUnsignedTrailingThought(
                        precedingParts,
                        (modelContinuation.Parts ?? []).Any(p => p.FunctionCall is not null));
                }

                var merged = ModelResponseParts.AppendRecoveryContinuationParts(precedingParts, modelContinuation.Parts);
                _history[len - 3] = precedingModel with { Parts = merged };
                _history.RemoveRange(len - 2, 2);
                if (_pendingPartialAssistantTurnIndex == len - 1)
                {
                    _pendingPartialAssistantTurnIndex = len - 3;
                }
            }
        }
    }
}
