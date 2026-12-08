namespace BeanCode.Sdk;

/// <summary>Limits of a <see cref="SessionManager"/>.</summary>
public sealed class SessionManagerOptions
{
	/// <summary>
	/// How many linked sessions work at the same time; the others wait as <see cref="SessionStatus.Queued"/>. 0 (default): 1 for Apple Intelligence, which answers one request at a time
	/// (three at once took longer than one after the other), and 3 for every other model.
	/// </summary>
	public int MaxConcurrentSessions { get; init; }

	/// <summary>How many linked sessions may be queued, running or waiting for the user at once. Another one is refused. Default 8.</summary>
	public int MaxLiveSessions { get; init; } = 8;

	/// <summary>How many times in a row the reports of linked sessions may wake an idle parent without a message from the user. After that the reports wait for the user. Default 3.</summary>
	public int MaxAutoWakes { get; init; } = 3;

	/// <summary>How many characters of a report are kept and delivered (150 when the parent's model has a small context window). Default 400.</summary>
	public int NoteChars { get; init; } = 400;

	/// <summary>How long a finished session waits for its own background helpers before they are stopped. Default 10 seconds.</summary>
	public TimeSpan BackgroundWait { get; init; } = TimeSpan.FromSeconds(10);

	/// <summary>Makes the id of a new session; null (default) uses a random one. For tests.</summary>
	internal Func<string>? IdFactory { get; init; }
}

/// <summary>What a linked session's client knows of its role: its restrictions and its view of the group. Set by <see cref="SessionManager"/>.</summary>
internal sealed record LinkedChild(ISessionLinks Links, bool AllowEdits, string Name);
