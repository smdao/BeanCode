using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Diagnostics;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Utils;

namespace BeanCode.Harness.Core.Chat;

/// <summary>
/// Tool-call id normalisation and replay detection (<c>core/toolCallIdUtils.ts</c>): ids are unique across the
/// session, same-turn duplicates are dropped, the provider's raw id is kept as an alias, and a replay is a
/// handled provider id whose (name, args) fingerprint matches (trap T-15).
/// </summary>
public static class ToolCallIdUtils
{
    public const string DuplicateIdSuffix = "__beancode_dup_";

    public const string GeneratedIdPrefix = "call_beancode_";

    public const string ProviderToolCallIdMetadata = Part.ProviderToolCallIdMetadata;

    private static readonly DebugLogger Logger = DebugLogger.Create("TOOL_CALL_IDS");

    // Fingerprints are cached against the stable carrier object (a history/stream FunctionCall or a
    // ToolCallRequestInfo) so the args of a given call (e.g. write_file content) are hashed once.
    private static readonly ConditionalWeakTable<object, string> FingerprintCache = new();

    private static string NextAvailableDuplicateId(string rawId, ISet<string> usedIds)
    {
        if (!usedIds.Contains(rawId))
        {
            return rawId;
        }

        for (var suffix = 2; ; suffix++)
        {
            var candidate = $"{rawId}{DuplicateIdSuffix}{suffix}";
            if (!usedIds.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    private static string NextGeneratedId(ISet<string> usedIds)
    {
        for (var suffix = 1; ; suffix++)
        {
            var candidate = $"{GeneratedIdPrefix}{suffix}";
            if (!usedIds.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    public static HashSet<string> CollectToolCallIdsFromHistory(IEnumerable<Content> history)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var content in history)
        {
            foreach (var part in content.Parts ?? [])
            {
                AddId(ids, part.FunctionCall?.Id);
                AddId(ids, part.FunctionResponse?.Id);
                // Keep the alias available for replay checks after compaction removes the call that
                // originally occupied its raw id.
                if (part.FunctionCall is not null
                    && part.PartMetadata?[ProviderToolCallIdMetadata] is JsonValue alias
                    && alias.TryGetValue<string>(out var providerId))
                {
                    AddId(ids, providerId);
                }
            }
        }

        return ids;
    }

    private static void AddId(ISet<string> ids, string? id)
    {
        if (!string.IsNullOrEmpty(id))
        {
            ids.Add(id);
        }
    }

    /// <summary>
    /// Identity of a tool call for duplicate provider-id replay detection: the same canonical (name, args) key
    /// the loop guards use, so "replay" means the exact call the provider already saw answered, not merely a
    /// reused id. Providers whose ids are only unique within one response legitimately reuse ids.
    /// </summary>
    public static string GetToolCallFingerprint(string? name, JsonNode? args) =>
        ToolCallFingerprint.GetToolCallRepeatKey(name ?? string.Empty, args ?? new JsonObject());

    /// <summary>
    /// Cached variant of <see cref="GetToolCallFingerprint"/>, keyed by the stable object carrying the call.
    /// Callers must pass the same name/args the carrier holds; the cache assumes a carrier's call identity
    /// never changes.
    /// </summary>
    public static string GetCachedToolCallFingerprint(object carrier, string? name, JsonNode? args)
    {
        if (!FingerprintCache.TryGetValue(carrier, out var fingerprint))
        {
            fingerprint = GetToolCallFingerprint(name, args);
            FingerprintCache.TryAdd(carrier, fingerprint);
        }

        return fingerprint;
    }

    public static string GetFunctionCallFingerprint(FunctionCall functionCall) =>
        GetCachedToolCallFingerprint(functionCall, functionCall.Name, functionCall.Args);

    /// <summary>
    /// True when an incoming provider tool call replays an already-handled call: the provider id was handled
    /// before AND the fingerprint matches the call that first executed under that id. An id collision with a
    /// different fingerprint is a fresh call and must execute.
    /// </summary>
    public static bool IsReplayOfHandledToolCall(
        IReadOnlyDictionary<string, string> handledToolCallFingerprints,
        string providerCallId,
        string fingerprint) =>
        handledToolCallFingerprints.TryGetValue(providerCallId, out var handled)
        && string.Equals(handled, fingerprint, StringComparison.Ordinal);

    /// <summary>
    /// Records a call admitted for execution. First-occurrence semantics: a provider id keeps naming the call
    /// that first executed under it.
    /// </summary>
    public static void RecordHandledToolCall(
        IDictionary<string, string> handledToolCallFingerprints,
        string providerCallId,
        string fingerprint)
    {
        handledToolCallFingerprints.TryAdd(providerCallId, fingerprint);
    }

    public static List<Part> NormalizeModelToolCallIds(
        IReadOnlyList<Part> parts,
        ISet<string> usedIds,
        ISet<string> rawIdsInCurrentTurn,
        IReadOnlyDictionary<string, string>? reservedIds = null)
    {
        var normalized = new List<Part>();

        foreach (var part in parts)
        {
            var functionCall = part.FunctionCall;
            if (functionCall is null)
            {
                normalized.Add(part);
                continue;
            }

            var rawId = string.IsNullOrEmpty(functionCall.Id) ? null : functionCall.Id;
            if (rawId is not null)
            {
                if (rawIdsInCurrentTurn.Contains(rawId))
                {
                    Logger.Debug($"Dropping same-turn duplicate functionCall id={rawId} name={functionCall.Name}");
                    continue;
                }

                rawIdsInCurrentTurn.Add(rawId);
            }

            string id;
            if (rawId is null)
            {
                id = NextGeneratedId(usedIds);
            }
            else if (reservedIds is not null && reservedIds.TryGetValue(rawId, out var reserved))
            {
                id = reserved;
            }
            else
            {
                id = NextAvailableDuplicateId(rawId, usedIds);
            }

            if (rawId is not null && id != rawId)
            {
                Logger.Debug($"Suffixing cross-turn duplicate functionCall id={rawId} normalizedId={id} name={functionCall.Name}");
            }

            usedIds.Add(id);

            // `with` keeps ArgumentsWereIncomplete (the JS spread would drop the non-enumerable marker and
            // disarm the data-loss guard, #12970); the provider alias is set explicitly as upstream does.
            var normalizedFunctionCall = functionCall with { Id = id, ProviderCallId = rawId };

            var normalizedPart = part with { FunctionCall = normalizedFunctionCall };
            if (rawId is not null && rawId != id)
            {
                var metadata = part.PartMetadata is null ? new JsonObject() : (JsonObject)part.PartMetadata.DeepClone();
                metadata[ProviderToolCallIdMetadata] = rawId;
                normalizedPart = normalizedPart with { PartMetadata = metadata };
            }

            normalized.Add(normalizedPart);
        }

        return normalized;
    }

    public static string ReserveModelToolCallId(
        string rawId,
        ISet<string> usedIds,
        IDictionary<string, string> reservedIds)
    {
        if (reservedIds.TryGetValue(rawId, out var existing) && existing.Length > 0)
        {
            return existing;
        }

        var id = NextAvailableDuplicateId(rawId, usedIds);
        reservedIds[rawId] = id;
        usedIds.Add(id);
        return id;
    }

    public static string? GetProviderToolCallId(FunctionCall functionCall) => functionCall.ProviderCallId;

    /// <summary>Drops later function calls that repeat an earlier call's id; calls without an id are all kept.</summary>
    public static List<T> DedupeToolCallsById<T>(IEnumerable<T> functionCalls, Func<T, string?> getId)
    {
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var deduped = new List<T>();

        foreach (var functionCall in functionCalls)
        {
            var id = getId(functionCall);
            if (!string.IsNullOrEmpty(id))
            {
                if (!seenIds.Add(id))
                {
                    Logger.Debug($"Dropping duplicate functionCall id={id}");
                    continue;
                }
            }

            deduped.Add(functionCall);
        }

        return deduped;
    }
}
