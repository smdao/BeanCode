using BeanCode.Harness.Core.Permissions;

namespace BeanCode.Harness.Core;

/// <summary>
/// The plain session configuration the harness reads (the slice of upstream's <c>Config</c> that Phase 1
/// needs). Properties are set up front by the host; <see cref="ApprovalMode"/> and
/// <see cref="ToolResultBytesWritten"/> may change at run time and are thread-safe.
/// </summary>
public sealed class HarnessConfig
{
    /// <summary>Default <c>DEFAULT_TRUNCATE_TOOL_OUTPUT_THRESHOLD</c> (<c>config/config.ts:1033</c>).</summary>
    public const int DefaultTruncateToolOutputThreshold = 25_000;

    /// <summary>Default <c>DEFAULT_TRUNCATE_TOOL_OUTPUT_LINES</c> (<c>config/config.ts:1034</c>).</summary>
    public const int DefaultTruncateToolOutputLines = 1000;

    private int _approvalMode = (int)Permissions.ApprovalMode.Default;
    private long _toolResultBytesWritten;

    /// <summary>The directory the session works in (usually the current directory).</summary>
    public required string TargetDir { get; init; }

    /// <summary>The directories tools may touch.</summary>
    public required WorkspaceContext Workspace { get; init; }

    /// <summary>The current approval mode; settable at run time (thread-safe).</summary>
    public ApprovalMode ApprovalMode
    {
        get => (ApprovalMode)Volatile.Read(ref _approvalMode);
        set => Volatile.Write(ref _approvalMode, (int)value);
    }

    /// <summary>
    /// Whether a person can answer approval prompts. When false, anything that would need confirmation is
    /// denied (plan A-12).
    /// </summary>
    public bool Interactive { get; init; } = true;

    public string SessionId { get; init; } = Guid.NewGuid().ToString();

    /// <summary>Where per-session runtime files (todo lists, ...) live.</summary>
    public string? RuntimeDir { get; init; }

    public string? ProjectTempDir { get; init; }

    /// <summary>Where oversized tool results are persisted (<c>&lt;callId&gt;.txt</c>).</summary>
    public string? ToolResultsDir { get; init; }

    public int TruncateToolOutputThreshold { get; init; } = DefaultTruncateToolOutputThreshold;

    public int TruncateToolOutputLines { get; init; } = DefaultTruncateToolOutputLines;

    /// <summary>True when the host set the threshold explicitly (the scheduler's gate then differs).</summary>
    public bool TruncateThresholdExplicit { get; init; }

    /// <summary>Upper bound of session turns; zero or less means unlimited (<c>getMaxSessionTurns</c>).</summary>
    public int MaxSessionTurns { get; init; } = -1;

    /// <summary>Bytes of persisted tool results this session has written (cap enforcement, trap T-03).</summary>
    public long ToolResultBytesWritten => Interlocked.Read(ref _toolResultBytesWritten);

    /// <summary>Atomically adds <paramref name="bytes"/> and returns the new total.</summary>
    public long AddToolResultBytesWritten(long bytes) => Interlocked.Add(ref _toolResultBytesWritten, bytes);

    /// <summary>
    /// Atomically reserves <paramref name="bytes"/> of the session tool-result budget when that keeps the total at or below
    /// <paramref name="maxBytes"/> (trap T-03: parallel tool calls must not all pass the check and then all write — the check
    /// and the reservation are one compare-and-swap loop). Give the bytes back with <see cref="ReleaseToolResultBytes"/> when the
    /// write fails.
    /// </summary>
    public bool TryReserveToolResultBytes(long bytes, long maxBytes)
    {
        while (true)
        {
            var current = Interlocked.Read(ref _toolResultBytesWritten);
            if (current + bytes > maxBytes)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _toolResultBytesWritten, current + bytes, current) == current)
            {
                return true;
            }
        }
    }

    /// <summary>Atomically gives back bytes that were reserved but not written.</summary>
    public long ReleaseToolResultBytes(long bytes) => Interlocked.Add(ref _toolResultBytesWritten, -bytes);

    /// <summary>Creates a config whose workspace is <paramref name="targetDir"/> (resolved).</summary>
    public static HarnessConfig Create(string targetDir, Action<HarnessConfigOptions>? configure = null)
    {
        var options = new HarnessConfigOptions();
        configure?.Invoke(options);
        var config = new HarnessConfig
        {
            TargetDir = targetDir,
            Workspace = new WorkspaceContext(targetDir, options.AdditionalDirectories),
            Interactive = options.Interactive,
            SessionId = options.SessionId ?? Guid.NewGuid().ToString(),
            RuntimeDir = options.RuntimeDir,
            ProjectTempDir = options.ProjectTempDir,
            ToolResultsDir = options.ToolResultsDir,
            TruncateToolOutputThreshold = options.TruncateToolOutputThreshold ?? DefaultTruncateToolOutputThreshold,
            TruncateToolOutputLines = options.TruncateToolOutputLines ?? DefaultTruncateToolOutputLines,
            TruncateThresholdExplicit = options.TruncateToolOutputThreshold is not null,
            MaxSessionTurns = options.MaxSessionTurns,
        };
        config.ApprovalMode = options.ApprovalMode;
        return config;
    }
}

/// <summary>Knobs for <see cref="HarnessConfig.Create"/>.</summary>
public sealed class HarnessConfigOptions
{
    public IReadOnlyList<string>? AdditionalDirectories { get; set; }

    public ApprovalMode ApprovalMode { get; set; } = ApprovalMode.Default;

    public bool Interactive { get; set; } = true;

    public string? SessionId { get; set; }

    public string? RuntimeDir { get; set; }

    public string? ProjectTempDir { get; set; }

    public string? ToolResultsDir { get; set; }

    public int? TruncateToolOutputThreshold { get; set; }

    public int? TruncateToolOutputLines { get; set; }

    public int MaxSessionTurns { get; set; } = -1;
}
