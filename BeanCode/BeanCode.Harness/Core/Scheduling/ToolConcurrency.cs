using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Tools;
using BeanCode.Harness.Core.Utils;

namespace BeanCode.Harness.Core.Scheduling;

/// <summary>
/// A batch of items grouped by concurrency safety (<c>ConcurrencyBatch</c>): <see cref="Concurrent"/> batches may run their
/// <see cref="Calls"/> in parallel, the others run one at a time.
/// </summary>
public sealed record ConcurrencyBatch<T>(bool Concurrent, IReadOnlyList<T> Calls);

/// <summary>
/// Which tool calls may run side by side and how many (<c>isToolCallConcurrencySafe</c>, <c>partitionByConcurrencySafety</c>,
/// <c>core/coreToolScheduler.ts:1674-1798</c>; the cap is <c>runConcurrently</c>, <c>:5658-5692</c>).
/// </summary>
public static class ToolConcurrency
{
    /// <summary>The default cap on tool calls in flight (<c>parsePositiveIntegerEnv(env, 10)</c>).</summary>
    public const int DefaultMaxToolConcurrency = 10;

    /// <summary>The environment variable that overrides <see cref="DefaultMaxToolConcurrency"/>.</summary>
    public const string MaxToolConcurrencyEnvironmentVariable = "BEANCODE_MAX_TOOL_CONCURRENCY";

    /// <summary>
    /// The cap on tool calls running at once in a concurrent batch, read from the environment EVERY time it is asked (upstream reads it
    /// when a batch starts): a positive integer, anything malformed (<c>2abc</c>, <c>0</c>, <c>-1</c>) falls back to
    /// <see cref="DefaultMaxToolConcurrency"/>.
    /// </summary>
    public static int MaxToolConcurrency() =>
        EnvUtils.ParsePositiveIntegerEnv(Environment.GetEnvironmentVariable(MaxToolConcurrencyEnvironmentVariable), DefaultMaxToolConcurrency);

    /// <summary>
    /// True when a call may run concurrently with other safe calls (no side effects, no shared mutable state). <paramref name="kind"/> is
    /// the resolved tool's kind; <c>null</c> when the tool cannot be resolved, which is unsafe (the call runs alone, in order).
    /// </summary>
    /// <remarks>
    /// <c>skill</c> is never safe (it registers hooks and changes permissions), <c>agent</c> (also under its legacy name <c>task</c>) always is
    /// (independent sub-agents), otherwise only <see cref="Kinds.ConcurrencySafe"/> (read, search, fetch). Plan D-13: an <see cref="Kind.Execute"/>
    /// tool is NEVER safe here, whatever its command; <paramref name="args"/> is accepted for parity and not read.
    /// </remarks>
    public static bool IsToolCallConcurrencySafe(string name, Kind? kind, JsonObject? args)
    {
        ArgumentNullException.ThrowIfNull(name);

        var canonicalName = ToolNames.CanonicalToolName(name);
        if (canonicalName == ToolNames.SKILL)
        {
            return false;
        }

        if (canonicalName == ToolNames.AGENT)
        {
            return true;
        }

        // TODO(port): S-37 read-only shell commands (isShellCommandReadOnly) and Code Mode shell batching as concurrency-safe — skipped because the sync read-only checker needs shell-semantics (S-50) and a shell call may write: Execute is always sequential (plan D-13)
        return kind is { } resolved && Kinds.ConcurrencySafe.Contains(resolved);
    }

    /// <summary>
    /// Groups items into consecutive batches by concurrency safety, order preserved: consecutive safe items merge into one concurrent batch,
    /// every unsafe item forms its own sequential batch. <c>[Read, Read, Edit, Read]</c> gives <c>[[Read, Read] concurrent, [Edit], [Read]]</c> —
    /// the last <c>Read</c> is a batch of one, which runs like a sequential call.
    /// </summary>
    public static List<ConcurrencyBatch<T>> PartitionByConcurrencySafety<T>(IReadOnlyList<T> items, Func<T, bool> isSafe)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(isSafe);

        var batches = new List<(bool Concurrent, List<T> Calls)>();
        foreach (var item in items)
        {
            var safe = isSafe(item);
            if (safe && batches.Count > 0 && batches[^1].Concurrent)
            {
                batches[^1].Calls.Add(item);
            }
            else
            {
                batches.Add((safe, [item]));
            }
        }

        return [.. batches.Select(batch => new ConcurrencyBatch<T>(batch.Concurrent, batch.Calls))];
    }
}
