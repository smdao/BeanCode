namespace BeanCode.Sdk;

/// <summary>Where a linked (child) session is in its work.</summary>
public enum SessionStatus
{
	/// <summary>Waiting for a free place: only <see cref="SessionManagerOptions.MaxConcurrentSessions"/> children run at a time.</summary>
	Queued,

	/// <summary>Working on its task.</summary>
	Running,

	/// <summary>Waiting for the user to answer an approval or a question.</summary>
	WaitingUser,

	/// <summary>Its turn ended and its report was delivered; it can be continued with a message.</summary>
	Idle,

	/// <summary>Its turn ended with an error.</summary>
	Failed,

	/// <summary>Stopped by the user, by closing the parent, or by a restart. Its history is kept: <see cref="SessionManager.ResumeAsync"/> continues it.</summary>
	Stopped,
}

/// <summary>A linked session as a screen shows it.</summary>
/// <param name="SessionId">The child's conversation id.</param>
/// <param name="ParentSessionId">The id of the session that started it.</param>
/// <param name="Name">The short name the parent gave it (SendMessage and /sessions take it).</param>
/// <param name="Title">A longer name, or null.</param>
/// <param name="Status">Where it is.</param>
/// <param name="LastReport">The first 400 characters of its last report, or null.</param>
/// <param name="Cost">What its turns cost in US dollars when <see cref="AgentClientOptions.Pricing"/> is set, else null.</param>
/// <param name="CreatedAt">When it was started.</param>
/// <param name="UpdatedAt">When its row last changed.</param>
public sealed record LinkedSessionInfo(string SessionId, string ParentSessionId, string Name, string? Title, SessionStatus Status, string? LastReport, double? Cost,
	DateTime CreatedAt, DateTime? UpdatedAt);

/// <summary>
/// What the session tools (StartSession, SendMessage) and the client need from the app's session manager. The manager in BeanCode.Sdk implements it
/// and hands it to the clients, so the tools never depend on the SDK.
/// </summary>
internal interface ISessionLinks
{
	/// <summary>True for the view a child session has: it cannot start sessions, and it can only report to its parent.</summary>
	bool IsChild { get; }

	/// <summary>The names of the linked sessions of this group.</summary>
	IReadOnlyList<string> Names();

	/// <summary>The session with this name or id (any case); null when there is none. Throws <see cref="ArgumentException"/> when the text names several.</summary>
	LinkedSessionInfo? Resolve(string target);

	/// <summary>Starts a child session; <c>untrusted</c> when the caller had read content from outside (the child starts as if it had too). Returns the text the tool answers with. A refusal is an <see cref="ArgumentException"/> whose message the model reads.</summary>
	Task<string> StartAsync(string name, string prompt, string? title, bool allowEdits, bool untrusted, CancellationToken cancellationToken);

	/// <summary>Sends a message to a linked session; <c>untrusted</c> when the caller had read content from outside (the session's turn for it begins untrusted). Returns the text the tool answers with; a refusal is an <see cref="ArgumentException"/>.</summary>
	Task<string> SendAsync(string target, string message, bool untrusted, CancellationToken cancellationToken);

	/// <summary>True when a report from a child waits for the parent.</summary>
	bool HasNotes { get; }

	/// <summary>True when a waiting report may wake an idle parent: the number of wake-ups since the user last wrote has not reached the limit.</summary>
	bool HasWakeableNotes { get; }

	/// <summary>
	/// Takes the waiting reports as one text (several in one message) and removes them. <paramref name="wakeIdle"/> is true when an idle parent is woken by them: that counts
	/// towards the limit, and when the limit is reached nothing is taken. A running parent takes them with its next model call and nothing is counted.
	/// </summary>
	string? TakeNotes(bool wakeIdle);

	/// <summary>The user (or a scheduled prompt) wrote to the parent: the wake-up count starts again.</summary>
	void OnUserInput();

	/// <summary>The parent is closed: its children are stopped.</summary>
	Task OnParentDisposedAsync();

	/// <summary>
	/// A session of this group got a new conversation id. Reset and Fork replace the id (the rows follow it); with <paramref name="resumed"/> the session switched to another
	/// saved conversation, so the sessions of the one it left are stopped and the rows stay where they are.
	/// </summary>
	void OnSessionIdChanged(string oldId, string newId, bool resumed);
}
