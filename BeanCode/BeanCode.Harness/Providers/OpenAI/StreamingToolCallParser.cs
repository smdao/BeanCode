using System.Text;
using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Diagnostics;
using BeanCode.Harness.Core.Utils;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>Result of parsing a JSON chunk of a tool call (<c>ToolCallParseResult</c>).</summary>
/// <param name="ActualIndex">The parser slot that received the chunk after collision remapping.</param>
/// <param name="Complete">Whether the JSON parsing is complete.</param>
/// <param name="Value">The parsed JSON value (only when <paramref name="Complete"/>); any JSON, not only objects.</param>
/// <param name="Error">Why the buffer did not parse (depth-0 malformed JSON).</param>
/// <param name="Repaired">Whether the JSON was repaired (an unclosed string was auto-closed).</param>
public sealed record ToolCallParseResult(
    int? ActualIndex = null,
    bool Complete = false,
    JsonNode? Value = null,
    Exception? Error = null,
    bool Repaired = false);

/// <summary>Metadata of one tool-call slot.</summary>
public readonly record struct ToolCallMeta(string? Id, string? Name, string? ThoughtSignature);

/// <summary>JSON nesting state of one tool-call slot (<c>getState</c>).</summary>
public readonly record struct ToolCallParserState(int Depth, bool InString, bool Escape);

/// <summary>
/// A tool call ready to be emitted. (Upstream's anonymous result type; named <c>ParsedToolCall</c> here so it is not
/// confused with <c>Core.Scheduling.CompletedToolCall</c>.)
/// </summary>
public sealed record ParsedToolCall(string? Id, string Name, JsonObject Args, int Index, string? ThoughtSignature = null);

/// <summary>
/// Handles streaming tool-call objects with inconsistent chunk formats
/// (<c>core/openaiContentGenerator/streamingToolCallParser.ts</c>): chunks arrive with varying shapes (empty strings,
/// partial JSON, complete objects), calls may lack ids, names or consistent indices, several calls stream
/// interleaved, indices are reused for different calls, and the JSON arguments are fragmented across chunks.
/// </summary>
/// <remarks>
/// One instance per stream (trap T-17, upstream issue #3516); it is not thread-safe. The buffer of a slot is a
/// <see cref="StringBuilder"/> (upstream relies on JS ropes) with a cached "has a non-whitespace character" flag, so a
/// long argument string is not copied per chunk.
/// </remarks>
public sealed class StreamingToolCallParser
{
    private static readonly DebugLogger Logger = DebugLogger.Create("STREAMING_TOOL_CALL_PARSER");

    private sealed class Slot
    {
        public StringBuilder Buffer { get; } = new();

        /// <summary>Whether <see cref="Buffer"/> holds any non-whitespace (JS <c>buffer.trim()</c> is non-empty).</summary>
        public bool HasNonWhitespace { get; set; }

        public int Depth { get; set; }

        public bool InString { get; set; }

        public bool Escape { get; set; }

        public string? Id { get; set; }

        public string? Name { get; set; }

        public string? ThoughtSignature { get; set; }

        public string BufferText => Buffer.ToString();
    }

    /// <summary>Per-index state; JS <c>Map</c> iterates in insertion order, so the order is kept explicitly.</summary>
    private readonly Dictionary<int, Slot> _slots = [];

    private readonly List<int> _order = [];

    private readonly HashSet<int> _namelessToolCallIndices = [];

    /// <summary>Map from tool call ID to the actual index used for storage.</summary>
    private readonly Dictionary<string, int> _idToIndexMap = new(StringComparer.Ordinal);

    /// <summary>
    /// Maps a provider index to the actual slot it was remapped to on collision. Two readers consume it: an id that
    /// arrives after its name/args adopts the slot, and later id-less continuation chunks at the same provider index are
    /// routed to it.
    /// </summary>
    private readonly Dictionary<int, int> _pendingIndexRemaps = [];

    private int _nextAvailableIndex;

    private bool _conflictingToolCallIdentity;

    private bool _invalidToolCallIndex;

    /// <summary>
    /// Processes a new chunk of tool call data and attempts to parse complete JSON objects: resolves index collisions
    /// when the same index is reused, routes chunks without ids to the correct incomplete call, tracks JSON state
    /// (depth, string boundaries, escapes) per call, attempts parsing only at depth 0, and repairs an unclosed string.
    /// </summary>
    /// <param name="index">Tool call index from the streaming response (may collide with existing calls).</param>
    /// <param name="chunk">String chunk that may be empty, partial JSON, or complete data.</param>
    /// <param name="id">Optional tool call id for collision detection and chunk routing.</param>
    /// <param name="name">Optional function name stored as metadata.</param>
    /// <param name="thoughtSignature">Optional opaque Gemini thought signature (carried, not interpreted: S-26).</param>
    public ToolCallParseResult AddChunk(
        long index,
        string chunk,
        string? id = null,
        string? name = null,
        string? thoughtSignature = null)
    {
        var validName = NormalizeName(name);
        var hasId = !string.IsNullOrEmpty(id);
        var isSignatureOnlyDelta = thoughtSignature is not null && !hasId && validName is null && chunk.Length == 0;
        if (index < 0 || index > int.MaxValue)
        {
            _conflictingToolCallIdentity = true;
            _invalidToolCallIndex = true;
            return new ToolCallParseResult(Error: new InvalidOperationException($"Invalid tool call index: {index}"));
        }

        var providerIndex = (int)index;
        if (!hasId && validName is null && JsCompat.Trim(chunk).Length == 0 && thoughtSignature is null)
        {
            if (!_slots.TryGetValue(providerIndex, out var idle) || (idle.Depth == 0 && !idle.InString))
            {
                return new ToolCallParseResult();
            }
        }

        var actualIndex = providerIndex;
        var isKnownId = hasId && _idToIndexMap.ContainsKey(id!);
        _slots.TryGetValue(providerIndex, out var providerSlot);
        var existingName = providerSlot?.Name;
        var isNameOnlyDelta = validName is not null
            && chunk.Length == 0
            && (string.IsNullOrEmpty(existingName) || existingName == validName);

        // Handle tool call ID mapping for collision detection
        if (hasId)
        {
            // This is the start of a new tool call with an ID
            if (_idToIndexMap.TryGetValue(id!, out var mapped))
            {
                // We've seen this ID before, use the existing mapped index
                actualIndex = mapped;
            }
            else if (_pendingIndexRemaps.TryGetValue(providerIndex, out var remapped) && SlotHasNoId(remapped))
            {
                // Some providers stream name or arguments before the stable ID. Only adopt the remapped slot while it
                // has not yet been claimed by an id: once it has one, the remap only exists to route later id-less
                // continuation chunks, so a brand-new id must not hijack that slot. The remap is deliberately left in
                // place — the re-registration on the common path below keeps `index -> actualIndex` alive so
                // subsequent id-less continuation chunks at this provider index still resolve here.
                actualIndex = remapped;
                _idToIndexMap[id!] = actualIndex;
            }
            else
            {
                // New tool call ID. Check if the requested index is already occupied by a different complete call.
                if (providerSlot is not null)
                {
                    if (providerSlot.Id is not null && providerSlot.Id != id)
                    {
                        var existingComplete = providerSlot.Depth == 0;
                        if (existingComplete && providerSlot.HasNonWhitespace)
                        {
                            existingComplete = SafeJson.TryParse(providerSlot.BufferText, out _);
                        }

                        if (existingComplete)
                        {
                            actualIndex = 0;
                            while (_slots.ContainsKey(actualIndex))
                            {
                                actualIndex++;
                            }

                            if (string.IsNullOrEmpty(providerSlot.Name))
                            {
                                _conflictingToolCallIdentity = true;
                            }
                        }
                        else
                        {
                            _conflictingToolCallIdentity = true;
                        }
                    }
                }

                // Map this ID to the actual index we're using
                _idToIndexMap[id!] = actualIndex;
            }
        }
        else if (!isNameOnlyDelta)
        {
            // No ID provided - this is a continuation chunk. Try to find which tool call this belongs to based on
            // the index: look for an existing tool call at this index that's not complete.
            if (_pendingIndexRemaps.TryGetValue(providerIndex, out var remapped))
            {
                // Keep later argument chunks on the remapped slot until the ID arrives.
                actualIndex = remapped;
                if (!isSignatureOnlyDelta
                    && _slots.TryGetValue(actualIndex, out var existing)
                    && existing.Depth == 0
                    && existing.HasNonWhitespace
                    && SafeJson.TryParse(existing.BufferText, out _))
                {
                    actualIndex = FindMostRecentIncompleteIndex();
                }

                // else: the remapped buffer is still incomplete; append below.
            }
            else if (providerSlot is not null)
            {
                // If there's an incomplete tool call at this index, continue with it
                if (providerSlot.Depth > 0 || !providerSlot.HasNonWhitespace || isSignatureOnlyDelta)
                {
                    actualIndex = providerIndex;
                }
                else
                {
                    // Check if the buffer at this index is complete
                    actualIndex = SafeJson.TryParse(providerSlot.BufferText, out _)
                        // Buffer is complete, this chunk might belong to a different tool call: find the most recent
                        // incomplete tool call.
                        ? FindMostRecentIncompleteIndex()
                        // Buffer is incomplete, continue with this index
                        : providerIndex;
                }
            }
        }

        // Initialize state for the actual index if not exists
        if (!_slots.TryGetValue(actualIndex, out var slot))
        {
            slot = new Slot();
            _slots[actualIndex] = slot;
            _order.Add(actualIndex);
        }

        if (thoughtSignature is not null)
        {
            slot.ThoughtSignature = thoughtSignature;
        }

        if (chunk.Length == 0 && (hasId || validName is not null))
        {
            if (hasId)
            {
                slot.Id = id;
            }

            if (validName is not null && string.IsNullOrEmpty(slot.Name))
            {
                slot.Name = validName;
            }

            if (string.IsNullOrEmpty(slot.Name) && slot.Id is not null)
            {
                _namelessToolCallIndices.Add(actualIndex);
            }
            else
            {
                _namelessToolCallIndices.Remove(actualIndex);
            }

            if (actualIndex != providerIndex)
            {
                _pendingIndexRemaps[providerIndex] = actualIndex;
            }

            return new ToolCallParseResult(ActualIndex: actualIndex);
        }

        if (isKnownId && slot.Depth == 0 && slot.HasNonWhitespace && SafeJson.TryParse(slot.BufferText, out _))
        {
            Logger.Debug($"Ignoring replay chunk for completed toolCall id={id}");
            return new ToolCallParseResult(ActualIndex: actualIndex);
        }

        // else: not complete yet; append the incoming chunk below.

        // Update metadata
        var identityChanged = hasId && slot.Id is not null && slot.Id != id;
        if (hasId)
        {
            slot.Id = id;
        }

        if (validName is not null)
        {
            if (!identityChanged && !string.IsNullOrEmpty(slot.Name) && slot.Name != validName)
            {
                _conflictingToolCallIdentity = true;
            }
            else
            {
                slot.Name = validName;
            }
        }

        if (actualIndex != providerIndex)
        {
            _pendingIndexRemaps[providerIndex] = actualIndex;
        }

        // Add chunk to buffer
        slot.Buffer.Append(chunk);
        if (!slot.HasNonWhitespace && ContainsNonWhitespace(chunk))
        {
            slot.HasNonWhitespace = true;
        }

        if (string.IsNullOrEmpty(slot.Name) && (slot.Id is not null || slot.HasNonWhitespace))
        {
            _namelessToolCallIndices.Add(actualIndex);
        }
        else
        {
            _namelessToolCallIndices.Remove(actualIndex);
        }

        // Track JSON structure depth - only count brackets/braces outside of strings
        var depth = slot.Depth;
        var inString = slot.InString;
        var escape = slot.Escape;
        foreach (var ch in chunk)
        {
            if (!inString)
            {
                if (ch is '{' or '[')
                {
                    depth++;
                }
                else if (ch is '}' or ']')
                {
                    depth--;
                }
            }

            // Track string boundaries - toggle inString state on unescaped quotes
            if (ch == '"' && !escape)
            {
                inString = !inString;
            }

            // Track escape sequences - backslash followed by any character is escaped
            escape = ch == '\\' && !escape;
        }

        slot.Depth = depth;
        slot.InString = inString;
        slot.Escape = escape;

        // Attempt parse when we're back at root level (depth 0) and have data
        if (depth == 0 && slot.HasNonWhitespace)
        {
            var newBuffer = slot.BufferText;
            if (SafeJson.TryParse(newBuffer, out var parsed, out var error))
            {
                // Standard JSON parsing attempt
                return new ToolCallParseResult(actualIndex, true, parsed);
            }

            // Intelligent repair: try auto-closing unclosed strings
            if (inString && SafeJson.TryParse(newBuffer + "\"", out var repaired))
            {
                return new ToolCallParseResult(actualIndex, true, repaired, Repaired: true);
            }

            return new ToolCallParseResult(actualIndex, false, Error: error);
        }

        // JSON structure is incomplete, continue accumulating chunks
        return new ToolCallParseResult(ActualIndex: actualIndex);
    }

    /// <summary>The current metadata of a slot (all <c>null</c> when the index is unknown).</summary>
    public ToolCallMeta GetToolCallMeta(int index) =>
        _slots.TryGetValue(index, out var slot) ? new ToolCallMeta(slot.Id, slot.Name, slot.ThoughtSignature) : default;

    public bool HasNamelessToolCall() => _namelessToolCallIndices.Count > 0;

    public bool HasConflictingToolCallIdentity() => _conflictingToolCallIdentity;

    public bool HasInvalidToolCallIndex() => _invalidToolCallIndex;

    /// <summary>True when a named call's non-empty buffer is not a strict JSON object.</summary>
    public bool HasInvalidToolCallArguments()
    {
        foreach (var index in _order)
        {
            var slot = _slots[index];
            if (string.IsNullOrEmpty(slot.Name) || slot.Buffer.Length == 0)
            {
                continue;
            }

            if (!ToolCallArguments.Parse(slot.BufferText).Ok)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Gets all completed tool calls that are ready to be emitted. Attempts to parse each accumulated buffer with, in
    /// order: strict JSON, auto-closing an unclosed string, then <see cref="JsonRepair"/> (the <c>safeJsonParse</c>
    /// fallback). Only calls with a name are returned. An empty buffer yields empty arguments (<c>{}</c>), matching the
    /// non-streaming path for no-argument tools. Call when streaming is complete (finish_reason is present).
    /// </summary>
    public IReadOnlyList<ParsedToolCall> GetCompletedToolCalls()
    {
        var completed = new List<ParsedToolCall>();
        var emittedIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var index in _order)
        {
            var slot = _slots[index];
            if (string.IsNullOrEmpty(slot.Name))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(slot.Id) && !emittedIds.Add(slot.Id))
            {
                continue;
            }

            JsonObject args;

            // An empty buffer is a legal end state: for no-argument tools some providers stream `arguments: ""` (or
            // omit the field entirely) and never send an argument fragment. Keep args as {} to match the
            // non-streaming path.
            if (slot.HasNonWhitespace)
            {
                var buffer = slot.BufferText;
                JsonNode? parsed;

                // Try to parse the final buffer
                if (!SafeJson.TryParse(buffer, out parsed))
                {
                    // Try with repair (auto-close strings), then the safeJsonParse fallback.
                    if (!(slot.InString && SafeJson.TryParse(buffer + "\"", out parsed))
                        && !JsonRepair.TryRepair(buffer, out parsed))
                    {
                        parsed = new JsonObject();
                    }
                }

                // Tool arguments are always JSON objects; a corrupted buffer can parse or repair to a non-object
                // value (e.g. a bare string), so collapse anything else to {}.
                if (parsed is JsonObject obj)
                {
                    args = obj;
                }
                else
                {
                    Logger.Debug(
                        $"Collapsing non-object arguments for tool call {slot.Name} (id={slot.Id}) at index {index}; buffer likely polluted by a misrouted fragment");
                    args = new JsonObject();
                }
            }
            else
            {
                args = new JsonObject();
                Logger.Debug($"Emitting no-argument tool call {slot.Name} (id={slot.Id}) at index {index} with empty buffer");
            }

            completed.Add(new ParsedToolCall(slot.Id, slot.Name, args, index, slot.ThoughtSignature));
        }

        return completed;
    }

    /// <summary>
    /// Finds the next available index for a new tool call: reuses indices never claimed by a named call or with
    /// incomplete parsing state, skipping indices with complete tool call data (including no-argument calls with empty
    /// buffers) to prevent overwriting.
    /// </summary>
    private int FindNextAvailableIndex()
    {
        while (_slots.TryGetValue(_nextAvailableIndex, out var slot))
        {
            // If the slot was never claimed by a named call or is incomplete (depth > 0), this index is available.
            // An empty buffer alone does not mean available: with name metadata it is a complete no-argument call.
            if (string.IsNullOrEmpty(slot.Name) || slot.Depth > 0 || slot.Id is null)
            {
                return _nextAvailableIndex;
            }

            // A non-empty buffer must parse as complete JSON for the slot to be occupied; an empty buffer is
            // already complete (no-argument call).
            if (slot.HasNonWhitespace && !SafeJson.TryParse(slot.BufferText, out _))
            {
                // If parsing fails, this index is available for reuse
                return _nextAvailableIndex;
            }

            _nextAvailableIndex++;
        }

        return _nextAvailableIndex++;
    }

    /// <summary>
    /// Finds the most recent incomplete tool call index, used when continuation chunks arrive without ids: the
    /// highest index with incomplete parsing state (depth &gt; 0, empty buffer with no name yet, or unparseable JSON),
    /// otherwise a new available index.
    /// </summary>
    private int FindMostRecentIncompleteIndex()
    {
        var maxIndex = -1;
        foreach (var index in _order)
        {
            var slot = _slots[index];

            // An empty buffer counts as incomplete only while no name has arrived: with name metadata it is a
            // complete no-argument call, and stray chunks must not be appended to it.
            if (slot.Id is not null && (slot.Depth > 0 || (!slot.HasNonWhitespace && string.IsNullOrEmpty(slot.Name))))
            {
                maxIndex = Math.Max(maxIndex, index);
            }
            else if (slot.HasNonWhitespace && !SafeJson.TryParse(slot.BufferText, out _))
            {
                // Buffer is incomplete, this could be our target
                maxIndex = Math.Max(maxIndex, index);
            }
        }

        return maxIndex >= 0 ? maxIndex : FindNextAvailableIndex();
    }

    /// <summary>Resets the parser state of one tool call index.</summary>
    public void ResetIndex(int index)
    {
        if (!_slots.ContainsKey(index))
        {
            _order.Add(index);
        }

        _slots[index] = new Slot();
        _namelessToolCallIndices.Remove(index);
        foreach (var (providerIndex, actualIndex) in _pendingIndexRemaps.ToArray())
        {
            if (providerIndex == index || actualIndex == index)
            {
                _pendingIndexRemaps.Remove(providerIndex);
            }
        }
    }

    /// <summary>Resets the whole parser so it can process a new stream without data leakage.</summary>
    public void Reset()
    {
        _slots.Clear();
        _order.Clear();
        _namelessToolCallIndices.Clear();
        _idToIndexMap.Clear();
        _pendingIndexRemaps.Clear();
        _nextAvailableIndex = 0;
        _conflictingToolCallIdentity = false;
        _invalidToolCallIndex = false;
    }

    /// <summary>The accumulated buffer of an index (empty when unknown).</summary>
    public string GetBuffer(int index) => _slots.TryGetValue(index, out var slot) ? slot.BufferText : string.Empty;

    /// <summary>The current parsing state of an index (all zero/false when unknown).</summary>
    public ToolCallParserState GetState(int index) =>
        _slots.TryGetValue(index, out var slot) ? new ToolCallParserState(slot.Depth, slot.InString, slot.Escape) : default;

    /// <summary>
    /// Checks whether any named tool call has incomplete JSON at stream end (unclosed braces, or still inside a string
    /// literal): output truncation that the provider may not report correctly via finish_reason.
    /// </summary>
    public bool HasIncompleteToolCalls()
    {
        foreach (var index in _order)
        {
            var slot = _slots[index];
            if (string.IsNullOrEmpty(slot.Name))
            {
                continue;
            }

            if (slot.Depth > 0 || slot.InString)
            {
                return true;
            }
        }

        return false;
    }

    private bool SlotHasNoId(int index) => !_slots.TryGetValue(index, out var slot) || string.IsNullOrEmpty(slot.Id);

    /// <summary>JS <c>name?.trim() || undefined</c>.</summary>
    private static string? NormalizeName(string? name)
    {
        if (name is null)
        {
            return null;
        }

        var trimmed = JsCompat.Trim(name);
        return trimmed.Length == 0 ? null : trimmed;
    }

    /// <summary>JS <c>/\S/.test(text)</c>.</summary>
    private static bool ContainsNonWhitespace(string text)
    {
        foreach (var c in text)
        {
            if (!JsCompat.IsJsWhiteSpace(c))
            {
                return true;
            }
        }

        return false;
    }
}
