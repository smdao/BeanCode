namespace BeanCode.Harness.Core.Scheduling;

/// <summary>
/// Counts how often the SAME tool failed the SAME way (<c>validationRetryCounts</c>, <c>core/coreToolScheduler.ts:1946,3153-3219</c>), so a
/// model that repeats an identical validation mistake is told to stop (<see cref="SchedulerMessages.RetryLoopStopDirective"/>). Thread-safe:
/// every access is behind one lock (trap T-03), and no callback runs under it.
/// </summary>
/// <remarks>
/// A scheduler owns one by default. <see cref="SchedulerToolExecutor"/> shares one tracker between the per-batch schedulers it creates:
/// upstream's executor builds a fresh scheduler per batch, which would reset the counters between model rounds and make the detection
/// unreachable (DEV-C64).
/// </remarks>
public sealed class ValidationRetryTracker
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Tool, string Message), int> _counts = [];

    /// <summary>The number of distinct (tool, message) counters currently held.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _counts.Count;
            }
        }
    }

    /// <summary>The current count for a (tool, message) pair; 0 when none.</summary>
    public int Get(string toolName, string errorMessage)
    {
        lock (_gate)
        {
            return _counts.GetValueOrDefault((toolName, errorMessage));
        }
    }

    /// <summary>
    /// <c>recordRetryableToolError</c>: increments the counter of a (tool, message) pair and drops every OTHER counter of the same tool, so a
    /// different failure on the same tool restarts the count instead of tripping the threshold. Returns the new count.
    /// </summary>
    public int Record(string toolName, string errorMessage)
    {
        lock (_gate)
        {
            var key = (toolName, errorMessage);
            var count = _counts.GetValueOrDefault(key) + 1;
            RemoveToolLocked(toolName);
            _counts[key] = count;
            return count;
        }
    }

    /// <summary>
    /// The batch variant (<c>recordBatchRetryableToolError</c>): the same pair seen again in ONE batch counts once. <paramref name="recordedInBatch"/>
    /// is the batch's own map (owned by one flow); a repeat re-installs the earlier count and returns it.
    /// </summary>
    public int RecordInBatch(Dictionary<(string Tool, string Message), int> recordedInBatch, string toolName, string errorMessage)
    {
        ArgumentNullException.ThrowIfNull(recordedInBatch);

        var key = (toolName, errorMessage);
        if (recordedInBatch.TryGetValue(key, out var existing))
        {
            lock (_gate)
            {
                RemoveToolLocked(toolName);
                _counts[key] = existing;
            }

            return existing;
        }

        var count = Record(toolName, errorMessage);
        recordedInBatch[key] = count;
        return count;
    }

    /// <summary>A successful execution (or a call that passed validation) resets every counter of the tool (<c>clearRetryCountsForTool</c>).</summary>
    public void ClearForTool(string toolName)
    {
        lock (_gate)
        {
            RemoveToolLocked(toolName);
        }
    }

    /// <summary>Keeps only the counters of the tools in <paramref name="toolNames"/> (the tools present in the current batch).</summary>
    public void PruneTo(IReadOnlySet<string> toolNames)
    {
        ArgumentNullException.ThrowIfNull(toolNames);

        lock (_gate)
        {
            foreach (var key in _counts.Keys.Where(key => !toolNames.Contains(key.Tool)).ToList())
            {
                _counts.Remove(key);
            }
        }
    }

    private void RemoveToolLocked(string toolName)
    {
        foreach (var key in _counts.Keys.Where(key => key.Tool == toolName).ToList())
        {
            _counts.Remove(key);
        }
    }
}
