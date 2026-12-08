using System.Text.Json.Serialization;

namespace BeanCode.Harness.Core.Events;

public enum CompressionStatus
{
    /// <summary>The compression was successful.</summary>
    Compressed = 1,
    /// <summary>The compression failed because it inflated the token count.</summary>
    CompressionFailedInflatedTokenCount = 2,
    /// <summary>The compression failed due to an error counting tokens.</summary>
    CompressionFailedTokenCountError = 3,
    /// <summary>The compression failed due to receiving an empty or null summary.</summary>
    CompressionFailedEmptySummary = 4,
    /// <summary>The compression was not necessary and no action was taken.</summary>
    Noop = 5,
    /// <summary>The summary reached the requested output budget, indicating likely truncation; it is dropped.</summary>
    CompressionFailedOutputTruncated = 6,
    /// <summary>The compression side-query failed before producing a summary.</summary>
    CompressionFailedApiError = 7,
}

public static class CompressionStatuses
{
    /// <summary><c>isCompressionFailureStatus</c> (<c>core/turn.ts:537-547</c>).</summary>
    public static bool IsCompressionFailureStatus(CompressionStatus? status) =>
        status is CompressionStatus.CompressionFailedInflatedTokenCount
            or CompressionStatus.CompressionFailedTokenCountError
            or CompressionStatus.CompressionFailedEmptySummary
            or CompressionStatus.CompressionFailedOutputTruncated
            or CompressionStatus.CompressionFailedApiError;
}

/// <summary>Why an auto-compaction fired (<c>CompactionTriggerReason</c>).</summary>
public enum CompactionTriggerReason
{
    [JsonStringEnumMemberName("token_limit")] TokenLimit,
    [JsonStringEnumMemberName("image_overflow")] ImageOverflow,
    [JsonStringEnumMemberName("payload_overflow")] PayloadOverflow,
    [JsonStringEnumMemberName("manual")] Manual,
}

public sealed record ChatCompressionInfo
{
    /// <summary>Synthetic prefix length; retained original operations follow it.</summary>
    public int? SummaryPrefixLength { get; init; }

    public required int OriginalTokenCount { get; init; }

    public required int NewTokenCount { get; init; }

    public bool? OriginalTokenCountIsEstimated { get; init; }

    public bool? NewTokenCountIsEstimated { get; init; }

    public required CompressionStatus CompressionStatus { get; init; }

    public CompactionTriggerReason? TriggerReason { get; init; }

    /// <summary>Set when the compaction model was swapped for the main model at runtime.</summary>
    public string? Warning { get; init; }
}
