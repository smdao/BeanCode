using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.Core.Utils;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using Microsoft.Extensions.AI;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeanCode.Sdk;

/// <summary>One line of the conversation: <paramref name="Role"/> is "user" or "assistant".</summary>
/// <param name="At">When the line was written, when the session file says so (<see cref="SessionStore.Load"/>); null for a message of a running client.</param>
public sealed record TranscriptMessage(string Role, string Text, DateTimeOffset? At = null);

/// <summary>
/// What is needed to continue a conversation (like resuming a session in the Claude Agent SDK): the visible dialogue and the
/// task list. Tool calls are kept in the session file for people to look at, but they are not sent back to the model: they
/// are not needed to continue and would not fit a small context.
/// </summary>
/// <param name="Id">The session id, see <see cref="AgentClient.SessionId"/>. It is also the file name in a <see cref="SessionStore"/>.</param>
/// <param name="Title">A name for people to read, or null.</param>
public sealed record AgentSession(string Id, DateTimeOffset Saved, List<TranscriptMessage> Messages, List<PlanStep> Tasks, string? Title = null);

/// <summary>A saved session as a list shows it.</summary>
/// <param name="Saved">When the last line was written.</param>
/// <param name="Started">When the session began.</param>
/// <param name="Preview">The first thing the user said, to recognise the conversation by.</param>
/// <param name="Archived">The session was hidden with <see cref="SessionStore.Archive"/>; it is listed only by <c>List(includeArchived: true)</c>.</param>
public sealed record SessionInfo(string Id, string? Title, DateTimeOffset Saved, int Messages, DateTimeOffset Started = default, string? Preview = null, bool Archived = false);

/// <summary>
/// One line of a session file. <c>T</c> says what it is: <c>meta</c> (the first line), <c>user</c>, <c>assistant</c>, <c>tool</c>
/// (a tool call that ran), <c>tasks</c> (the plan changed), <c>title</c> (the session was named), <c>compact</c> (the conversation was
/// summarized), <c>rewind</c> (the last exchange was taken back), <c>archived</c> (<c>Ok</c> true: the session was hidden from lists, false: shown again)
/// or <c>turn</c> (one query finished).
/// </summary>
public sealed record SessionRecord(
	string T,
	DateTimeOffset At,
	string? Text = null,
	string? Name = null,
	bool? Ok = null,
	List<PlanStep>? Steps = null,
	double? Seconds = null,
	string? Model = null,
	int? ModelCalls = null,
	int? ToolCalls = null,
	string? Outcome = null,
	string? ForkedFrom = null);

/// <summary>
/// Keeps sessions as one append-only file per session (<c>ID.jsonl</c>, one JSON line per message, tool call or change), the way
/// the Claude Agent SDK keeps its transcripts. A session is never overwritten, so nothing is lost when the program stops in the
/// middle of a query, and starting a new conversation leaves the old one in the folder. Files written by earlier versions
/// (<c>ID.json</c>, one object) are still read and are converted the first time they are continued.
/// </summary>
public sealed class SessionStore(string folder)
{
	/// <summary>The id earlier versions used for "the conversation that is reopened when the program starts".</summary>
	public const string CurrentName = "current";

	/// <summary>How the message that replaces a compacted conversation begins.</summary>
	public const string SummaryPrefix = "Summary of our conversation so far: ";

	internal static bool IsSummary(string text) => text.StartsWith(SummaryPrefix, StringComparison.Ordinal);

	/// <summary>The kind of line that holds the instructions of the skills a user message started (or that a summary kept); they join that message when the session is read.</summary>
	internal const string SkillRecord = "skill";

	// The record that hides a session (Ok: true) or shows it again (Ok: false); the last one counts.
	const string ArchivedRecord = "archived";

	static readonly JsonSerializerOptions Line = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
	static readonly JsonSerializerOptions Legacy = new() { WriteIndented = true };
	// One gate for every store in the process: a host makes a new store for each rename, archive or cut while a client appends to the same file through its own, and two
	// appenders of one file overwrite each other's lines (a stream opened to append does not move to the end of the file at each write). Other processes are not covered.
	static readonly object Gate = new();

	public string Folder { get; } = folder;

	/// <summary>The name of the environment variable that moves <c>~/.beancode</c> elsewhere (the way <c>CLAUDE_CONFIG_DIR</c> does for Claude Code).</summary>
	public const string ConfigDirEnvironmentVariable = "BEANCODE_CONFIG_DIR";

	/// <summary>The default place for every project's conversations: <c>~/.beancode/projects</c>, or <c>$BEANCODE_CONFIG_DIR/projects</c> when that is set.</summary>
	public static string DefaultRoot => Path.Combine(
		Environment.GetEnvironmentVariable(ConfigDirEnvironmentVariable) is { Length: > 0 } dir
			? dir
			: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".beancode"),
		"projects");

	/// <summary>
	/// The folder name of a project: its absolute path with every character that is not an ASCII letter or digit (<c>/</c>, <c>\</c>, <c>:</c>,
	/// <c>.</c>, spaces, <c>@</c>, ...) replaced by <c>-</c>, so <c>/Users/me/app.web</c> becomes <c>-Users-me-app-web</c>. This is how Claude Code
	/// names its project folders (checked against its own transcripts for spaces, dots and <c>@</c>).
	/// </summary>
	public static string ProjectFolderName(string workingDirectory)
	{
		var full = Path.GetFullPath(workingDirectory);
		if (full.Length > 1)
			full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		return new string([.. full.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]);
	}

	/// <summary>
	/// The store for one working directory: <c>~/.beancode/projects/&lt;project folder name&gt;/</c>, or under <paramref name="root"/>
	/// when given. Each conversation is one <c>&lt;session id&gt;.jsonl</c> file in it. The folder is created on the first save.
	/// </summary>
	public static SessionStore ForProject(string workingDirectory, string? root = null) =>
		new(Path.Combine(root ?? DefaultRoot, ProjectFolderName(workingDirectory)));

	string LogPath(string id) => Path.Combine(Folder, SafeName(id) + ".jsonl");

	string LegacyPath(string id) => Path.Combine(Folder, SafeName(id) + ".json");

	public static string SafeName(string name)
	{
		var cleaned = new string([.. name.Trim().Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-')]).Trim('-');
		return cleaned.Length == 0 ? "chat" : cleaned.Length > 60 ? cleaned[..60] : cleaned;
	}

	/// <summary>Adds lines to the end of a session's file, creating it (with its first line) when it does not exist yet.</summary>
	public void Append(string id, IEnumerable<SessionRecord> records, string? forkedFrom = null)
	{
		var list = records.ToList();
		if (list.Count == 0)
			return;
		lock (Gate)
		{
			Directory.CreateDirectory(Folder);
			var path = LogPath(id);
			var lines = new List<string>();
			if (!File.Exists(path))
			{
				lines.Add(JsonSerializer.Serialize(new SessionRecord("meta", DateTimeOffset.Now, Text: SafeName(id), ForkedFrom: forkedFrom), Line));
				// A conversation an earlier version saved as one object: carry it over before continuing it.
				if (ReadLegacy(id) is { } old)
				{
					lines.AddRange(From(old).Select(r => JsonSerializer.Serialize(r, Line)));
					File.Delete(LegacyPath(id));
				}
			}
			else if (!EndsWithLineBreak(path))
			{
				// A program that stopped in the middle of a write leaves a last line with no line break. What is appended would be glued to it and both lost, so that line is ended first.
				lines.Add(string.Empty);
			}
			lines.AddRange(list.Select(r => JsonSerializer.Serialize(r, Line)));
			File.AppendAllLines(path, lines);
		}
	}

	/// <summary>True when the file is empty or its last byte ends a line.</summary>
	static bool EndsWithLineBreak(string path)
	{
		using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		if (stream.Length == 0)
			return true;
		stream.Seek(-1, SeekOrigin.End);
		return stream.ReadByte() == '\n';
	}

	/// <summary>Writes a whole session as a new file (or replaces the file of that id). <see cref="AgentClient"/> appends instead.</summary>
	public void Save(AgentSession session)
	{
		lock (Gate)
		{
			Directory.CreateDirectory(Folder);
			var path = LogPath(session.Id);
			var temp = path + ".tmp";
			var lines = new List<SessionRecord> { new("meta", session.Saved, Text: SafeName(session.Id)) };
			lines.AddRange(From(session));
			File.WriteAllLines(temp, lines.Select(r => JsonSerializer.Serialize(r, Line)));
			File.Move(temp, path, overwrite: true);
			if (File.Exists(LegacyPath(session.Id)))
				File.Delete(LegacyPath(session.Id));
		}
	}

	static IEnumerable<SessionRecord> From(AgentSession session)
	{
		if (!string.IsNullOrWhiteSpace(session.Title))
			yield return new SessionRecord("title", session.Saved, Text: session.Title);
		foreach (var message in session.Messages)
			yield return new SessionRecord(message.Role, message.At ?? session.Saved, Text: message.Text);
		if (session.Tasks.Count > 0)
			yield return new SessionRecord("tasks", session.Saved, Steps: session.Tasks);
	}

	/// <summary>The session as the model needs it to continue, or null when there is none with that id.</summary>
	public AgentSession? Load(string id) => Read(id) is { } all ? ToSession(SafeName(id), all) : null;

	static AgentSession ToSession(string id, IReadOnlyList<SessionRecord> records)
	{
		var messages = new List<TranscriptMessage>();
		List<PlanStep> tasks = [];
		string? title = null;
		DateTimeOffset saved = default;
		foreach (var r in records)
		{
			// Hiding a session is no activity in it: it keeps the time of its last message.
			if (r.T != ArchivedRecord)
				saved = r.At > saved ? r.At : saved;
			switch (r.T)
			{
				case "user" or "assistant" when !string.IsNullOrWhiteSpace(r.Text):
					messages.Add(new TranscriptMessage(r.T, r.Text!, r.At));
					break;
				case "compact" when !string.IsNullOrWhiteSpace(r.Text):
					// The conversation was summarized here: what the model sees from now on starts with the summary.
					messages.Clear();
					messages.Add(new TranscriptMessage("user", SummaryPrefix + r.Text, r.At));
					messages.Add(new TranscriptMessage("assistant", "Understood. I will continue from that summary.", r.At));
					break;
				case SkillRecord when !string.IsNullOrWhiteSpace(r.Text) && messages.FindLastIndex(m => m.Role == "user") is var owner and >= 0:
					// The skill's instructions follow the words of the message that started it (or the summary that kept them): the model gets them, the transcript does not show them.
					messages[owner] = messages[owner] with { Text = messages[owner].Text + r.Text };
					break;
				case "rewind":
					// The user took back their last message and what followed it.
					var at = messages.FindLastIndex(m => m.Role == "user");
					if (at >= 0 && !IsSummary(messages[at].Text))
						messages.RemoveRange(at, messages.Count - at);
					break;
				case "tasks":
					tasks = r.Steps ?? [];
					break;
				case "title":
					title = r.Text;
					break;
			}
		}
		return new AgentSession(id, saved, messages, tasks, title);
	}

	/// <summary>Every line of a session (an old one-object file is shown as lines too), or null when there is none.</summary>
	public IReadOnlyList<SessionRecord>? Read(string id)
	{
		var path = LogPath(id);
		if (File.Exists(path))
		{
			var records = new List<SessionRecord>();
			foreach (var line in File.ReadLines(path))
			{
				if (string.IsNullOrWhiteSpace(line))
					continue;
				try
				{
					if (JsonSerializer.Deserialize<SessionRecord>(line, Line) is { } record)
						records.Add(record);
				}
				catch (JsonException)
				{
					// A half-written last line (the program stopped while writing) must not make the session unreadable.
				}
			}
			return records;
		}
		return ReadLegacy(id) is { } old ? [new SessionRecord("meta", old.Saved, Text: old.Id), .. From(old)] : null;
	}

	AgentSession? ReadLegacy(string id)
	{
		var path = LegacyPath(id);
		if (!File.Exists(path))
			return null;
		try
		{
			var session = JsonSerializer.Deserialize<AgentSession>(File.ReadAllText(path), Legacy);
			// Files written before sessions had ids hold a Name instead: the file name is the id. A file may also lack its Messages or Tasks (or hold an empty entry): they read as empty.
			return session is null ? null : session with
			{
				Id = string.IsNullOrWhiteSpace(session.Id) ? Path.GetFileNameWithoutExtension(path) : session.Id,
				Messages = session.Messages?.Where(m => m is not null).ToList() ?? [],
				Tasks = session.Tasks ?? [],
			};
		}
		catch (JsonException)
		{
			return null;
		}
	}

	/// <summary>Saved sessions, newest first. Sessions with nothing said in them are left out, and so are archived ones unless <paramref name="includeArchived"/> is true, and a file that cannot be read.</summary>
	/// <param name="includeArchived">Also list the sessions hidden with <see cref="Archive"/> (their <see cref="SessionInfo.Archived"/> is true).</param>
	public IReadOnlyList<SessionInfo> List(bool includeArchived = false)
	{
		if (!Directory.Exists(Folder))
			return [];
		var ids = Directory.EnumerateFiles(Folder, "*.jsonl").Concat(Directory.EnumerateFiles(Folder, "*.json"))
			.Select(Path.GetFileNameWithoutExtension).Distinct().Where(id => id is { Length: > 0 }).Cast<string>();
		var list = new List<SessionInfo>();
		foreach (var id in ids)
		{
			IReadOnlyList<SessionRecord>? records;
			try
			{
				records = Read(id);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				// A file that cannot be read (taken away, or not readable by this user) is left out of the list; the others are listed.
				continue;
			}
			if (records is null)
				continue;
			var session = ToSession(id, records);
			var messages = session.Messages.Count;
			if (messages == 0)
				continue;
			var archived = records.LastOrDefault(r => r.T == ArchivedRecord)?.Ok == true;
			if (archived && !includeArchived)
				continue;
			var first = records.FirstOrDefault(r => r.T == "user")?.Text;
			var started = records.FirstOrDefault(r => r.T == "meta")?.At ?? session.Saved;
			list.Add(new SessionInfo(id, session.Title, session.Saved, messages, started, first is null ? null : Shorten(first, 140), archived));
		}
		return [.. list.OrderByDescending(c => c.Saved)];
	}

	/// <summary>The session used last, or null when there is none. Archived sessions do not count.</summary>
	public string? Latest() => List().FirstOrDefault()?.Id;

	/// <summary>
	/// Hides a session from <see cref="List"/> and <see cref="Latest"/> by adding an <c>archived</c> line to its file. Nothing is removed: the session
	/// still loads and resumes by its id, and <see cref="Unarchive"/> shows it again.
	/// </summary>
	/// <exception cref="InvalidOperationException">There is no saved session with that id.</exception>
	public void Archive(string id) => AppendArchived(id, true);

	/// <summary>Shows an archived session in <see cref="List"/> again. Harmless for a session that is not archived.</summary>
	/// <exception cref="InvalidOperationException">There is no saved session with that id.</exception>
	public void Unarchive(string id) => AppendArchived(id, false);

	void AppendArchived(string id, bool archived)
	{
		if (!Exists(id))
			throw new InvalidOperationException($"There is no saved session '{id}'.");
		Append(id, [new SessionRecord(ArchivedRecord, DateTimeOffset.Now, Ok: archived)]);
	}

	bool Exists(string id) => File.Exists(LogPath(id)) || File.Exists(LegacyPath(id));

	/// <summary>
	/// Takes a saved session back to just before one of its user messages, for a host that rewinds a conversation to any earlier message (<see cref="AgentClient.Rewind"/>
	/// takes back the last exchange only). Like Rewind it appends <c>rewind</c> lines, one per user message taken back, so the file only grows and the
	/// session replays shorter. Do not call it while a client holds the same session.
	/// </summary>
	/// <param name="id">The session.</param>
	/// <param name="userMessageIndex">Zero-based position among the session's user messages as they replay now (a <c>/compact</c> summary is the first one of a compacted session). That message and everything after it is taken back; 0 empties the session.</param>
	/// <returns>How many user messages were taken back.</returns>
	/// <exception cref="InvalidOperationException">There is no saved session with that id, or the message is a <c>/compact</c> summary, which is where the conversation starts.</exception>
	/// <exception cref="ArgumentOutOfRangeException"><paramref name="userMessageIndex"/> is not the position of a user message.</exception>
	public int RewindTo(string id, int userMessageIndex)
	{
		var records = Read(id) ?? throw new InvalidOperationException($"There is no saved session '{id}'.");
		var users = ToSession(SafeName(id), records).Messages.Where(m => m.Role == "user").ToList();
		if (userMessageIndex < 0 || userMessageIndex >= users.Count)
			throw new ArgumentOutOfRangeException(nameof(userMessageIndex), userMessageIndex, $"The session has {users.Count} user message(s).");
		if (IsSummary(users[userMessageIndex].Text))
			throw new InvalidOperationException("The message is the summary of a compacted conversation: it is where the conversation starts, so there is nothing before it to go back to.");
		var taken = users.Count - userMessageIndex;
		Append(id, Enumerable.Range(0, taken).Select(_ => new SessionRecord("rewind", DateTimeOffset.Now)));
		return taken;
	}

	public bool Delete(string id)
	{
		var found = false;
		foreach (var path in new[] { LogPath(id), LegacyPath(id) })
		{
			if (!File.Exists(path))
				continue;
			File.Delete(path);
			found = true;
		}
		return found;
	}

	/// <summary>One line of text: line breaks become spaces and a long text is cut with an ellipsis (never in the middle of an emoji).</summary>
	public static string Shorten(string text, int max)
	{
		var one = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
		return one.Length <= max ? one : TextCut.Head(one, max - 1).TrimEnd() + "…";
	}
}
