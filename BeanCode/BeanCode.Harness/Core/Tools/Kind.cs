using System.Text.Json.Serialization;

namespace BeanCode.Harness.Core.Tools;

/// <summary>Tool kinds for categorisation and permissions (<c>tools/tools.ts:1337-1348</c>).</summary>
public enum Kind
{
    [JsonStringEnumMemberName("read")] Read,
    [JsonStringEnumMemberName("edit")] Edit,
    [JsonStringEnumMemberName("delete")] Delete,
    [JsonStringEnumMemberName("move")] Move,
    [JsonStringEnumMemberName("search")] Search,
    [JsonStringEnumMemberName("execute")] Execute,
    [JsonStringEnumMemberName("think")] Think,
    [JsonStringEnumMemberName("fetch")] Fetch,
    [JsonStringEnumMemberName("agent")] Agent,
    [JsonStringEnumMemberName("other")] Other,
}

public static class Kinds
{
    /// <summary>Function kinds that have side effects (<c>MUTATOR_KINDS</c>).</summary>
    public static IReadOnlyList<Kind> MutatorKinds { get; } = [Kind.Edit, Kind.Delete, Kind.Move, Kind.Execute];

    /// <summary>
    /// Tool kinds that are safe to execute concurrently (pure reads, no writes) (<c>CONCURRENCY_SAFE_KINDS</c>).
    /// <see cref="Kind.Think"/> is excluded on purpose: some Think tools write to disk (<c>todo_write</c>).
    /// </summary>
    public static IReadOnlySet<Kind> ConcurrencySafe { get; } = new HashSet<Kind> { Kind.Read, Kind.Search, Kind.Fetch };
}
