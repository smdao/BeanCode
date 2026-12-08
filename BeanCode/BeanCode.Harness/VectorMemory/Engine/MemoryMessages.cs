using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using Microsoft.Extensions.AI;
using System.Globalization;

namespace BeanCode.Sdk;

/// <summary>Something that happened in the long-term memory. <see cref="MemoryHub.Published"/> raises it after the change was committed.</summary>
public interface IMemoryEvent
{
}

/// <summary>A request to the long-term memory. Send it with <see cref="MemoryHub.SendAsync{TResult}"/>; <typeparamref name="TResult"/> is what comes back.</summary>
/// <typeparam name="TResult">The kind of answer this command gets.</typeparam>
public interface IMemoryCommand<TResult> where TResult : MemoryResult
{
}

// ---- results ----

/// <summary>The answer to a memory command. When <see cref="Problem"/> is set the notes could not be reached and the other values are empty.</summary>
public abstract record MemoryResult
{
	/// <summary>A sentence for the user or the model when the command could not be done (for example the memory file is damaged). Null when it worked.</summary>
	public string? Problem { get; init; }
}

/// <summary>One saved note.</summary>
/// <param name="Id">The record id; it stays the same while the note exists.</param>
/// <param name="Number">The place of the note in time order, counting from 1 (the oldest). <c>/memory forget N</c> takes this number.</param>
/// <param name="Text">The note on one line.</param>
/// <param name="CreatedAt">When the note was saved.</param>
/// <param name="Score">How well the note matched a search, 0 to 1; 0 when it was not found by meaning.</param>
public sealed record MemoryHit(long Id, int Number, string Text, DateTimeOffset CreatedAt, double Score)
{
	/// <summary>The note as one dated line, <c>- yyyy-MM-dd HH:mm · text</c> in local time. The recall tool and /memory both show it.</summary>
	public string Line => $"- {CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} · {Text}";
}

/// <summary>The answer to <see cref="SaveMemory"/>.</summary>
/// <param name="Count">How many notes the memory holds after the save.</param>
/// <param name="Updated">True when an older note was replaced (the same text, or the same fact) instead of a new one added.</param>
/// <param name="Related">A note on a similar subject that was kept next to the new one, so the user can be asked whether it is outdated; null when none.</param>
public sealed record SaveResult(int Count, bool Updated, MemoryHit? Related) : MemoryResult;

/// <summary>Notes found by <see cref="SearchMemory"/> or listed by <see cref="ListMemories"/>.</summary>
/// <param name="Hits">The notes: matches by words first, then matches by meaning.</param>
/// <param name="Total">How many notes the memory holds.</param>
public sealed record MemoryHits(IReadOnlyList<MemoryHit> Hits, int Total) : MemoryResult;

/// <summary>The answer to <see cref="GetRecentMemories"/>: note texts, oldest first.</summary>
/// <param name="Texts">The texts, each cut to a short length.</param>
public sealed record MemoryTexts(IReadOnlyList<string> Texts) : MemoryResult;

/// <summary>The answer to <see cref="ForgetMemory"/>.</summary>
/// <param name="Forgotten">False when there is no note with that number.</param>
/// <param name="Count">How many notes the memory holds after the command.</param>
public sealed record ForgetResult(bool Forgotten, int Count) : MemoryResult;

/// <summary>The answer to <see cref="ReindexMemory"/>.</summary>
/// <param name="Embedded">How many notes got a vector; 0 when another rebuild is already running.</param>
public sealed record ReindexResult(int Embedded) : MemoryResult;

/// <summary>The answer to <see cref="ImportLegacyNotes"/>.</summary>
/// <param name="Imported">How many notes were added from the old file.</param>
public sealed record ImportResult(int Imported) : MemoryResult;

/// <summary>What the memory holds and which model its vectors come from, for a status screen.</summary>
/// <param name="Notes">How many notes are saved.</param>
/// <param name="StoredModelId">The model the saved vectors were made with; null before any vector was stored.</param>
/// <param name="EmbedderModelId">The model of the embedder that is plugged in now; null when there is none.</param>
/// <param name="Dimension">The length of the saved vectors; null before any vector was stored.</param>
/// <param name="MissingVectors">How many notes still have no vector, so they are found by words only.</param>
/// <param name="Store">How vectors are stored: <c>sqlite-vec</c>, <c>blob</c>, or <c>unavailable</c> when the memory file cannot be opened.</param>
/// <param name="Reindexing">True while vectors are being rebuilt in the background.</param>
public sealed record MemoryStatus(int Notes, string? StoredModelId, string? EmbedderModelId, int? Dimension,
	int MissingVectors, string Store, bool Reindexing) : MemoryResult;

// ---- commands ----

/// <summary>Saves a note. A note that repeats an older one replaces it; one that is only related is added and the related note is named in the answer.</summary>
/// <param name="Text">The note; line breaks become spaces.</param>
public sealed record SaveMemory(string Text) : IMemoryCommand<SaveResult>;

/// <summary>Finds notes by words and, when an embedder is plugged in, by meaning. An empty query (or one with only very short words) returns every note.</summary>
/// <param name="Query">What to look for; null or empty for every note.</param>
/// <param name="Limit">The most notes to add by meaning. Notes that contain the words are not limited.</param>
public sealed record SearchMemory(string? Query, int Limit = 5) : IMemoryCommand<MemoryHits>;

/// <summary>Lists every note, oldest first.</summary>
public sealed record ListMemories() : IMemoryCommand<MemoryHits>;

/// <summary>The newest notes that fit in a number of characters, for the system prompt.</summary>
/// <param name="MaxChars">The total length allowed; 0 or less gives none.</param>
public sealed record GetRecentMemories(int MaxChars) : IMemoryCommand<MemoryTexts>;

/// <summary>Deletes one note.</summary>
/// <param name="Number">The place of the note in time order, counting from 1.</param>
public sealed record ForgetMemory(int Number) : IMemoryCommand<ForgetResult>;

/// <summary>Gives a vector to every note that has none. Only one rebuild runs at a time.</summary>
public sealed record ReindexMemory() : IMemoryCommand<ReindexResult>;

/// <summary>Moves the notes of the text file that earlier versions kept into the memory, and deletes that file once every note is stored.</summary>
/// <param name="Path">The full path of the old file.</param>
public sealed record ImportLegacyNotes(string Path) : IMemoryCommand<ImportResult>;

/// <summary>Asks how many notes there are and whether their vectors are complete.</summary>
public sealed record GetMemoryStatus() : IMemoryCommand<MemoryStatus>;

// ---- events ----

/// <summary>A new note was added.</summary>
/// <param name="Note">The note.</param>
/// <param name="Count">How many notes the memory holds now.</param>
public sealed record MemorySaved(MemoryHit Note, int Count) : IMemoryEvent;

/// <summary>An older note was replaced by a newer one on the same fact.</summary>
/// <param name="Note">The new note.</param>
/// <param name="Count">How many notes the memory holds now.</param>
public sealed record MemoryUpdated(MemoryHit Note, int Count) : IMemoryEvent;

/// <summary>A note was deleted.</summary>
/// <param name="Number">The number the note had.</param>
/// <param name="Count">How many notes the memory holds now.</param>
public sealed record MemoryForgotten(int Number, int Count) : IMemoryEvent;

/// <summary>A background rebuild of vectors made progress.</summary>
/// <param name="Done">Notes handled so far.</param>
/// <param name="Total">Notes this rebuild has to handle.</param>
public sealed record MemoryReindexProgress(int Done, int Total) : IMemoryEvent;

/// <summary>A background rebuild of vectors ended.</summary>
/// <param name="Embedded">Notes that got a vector in this rebuild.</param>
/// <param name="Missing">Notes that still have none.</param>
public sealed record MemoryReindexed(int Embedded, int Missing) : IMemoryEvent;

/// <summary>The notes of the old file were all stored, and the file was deleted.</summary>
/// <param name="Count">How many notes the file held.</param>
public sealed record LegacyNotesImported(int Count) : IMemoryEvent;

/// <summary>The old file could not be moved completely. It was kept and the next start tries again.</summary>
/// <param name="Reason">What went wrong, for a log or a message.</param>
public sealed record LegacyImportFailed(string Reason) : IMemoryEvent;
