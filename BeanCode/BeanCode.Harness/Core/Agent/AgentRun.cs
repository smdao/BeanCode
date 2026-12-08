using BeanCode.Sdk;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Core.Agent;

/// <summary>State shared by the agent loop and every tool during one user request.</summary>
internal sealed partial class AgentRun : IDisposable
{
	// The tool call currently executing on this async flow, so tools can report progress without
	// knowing their call id. Apple's native tool callbacks preserve the .NET execution context.
	static readonly AsyncLocal<string?> s_currentCallId = new();

	readonly CancellationTokenSource _cts;
	readonly CancellationTokenSource? _timeout;
	readonly Action<AgentEvent> _emit;
	readonly object _gate = new();
	readonly List<Source> _sources = [];
	readonly HashSet<string> _knownUrls = [];
	readonly Dictionary<string, string> _snippets = [];
	string? _lastCallKey;
	int _repeatCount;
	int _searches;
	int _questions;
	int _planUpdates;

	public AgentRun(IChatClient model, IAgentHost host, AgentOptions options, Action<AgentEvent> emit, CancellationToken cancellationToken)
	{
		Model = model;
		Host = host;
		Options = options;
		_emit = emit;
		// The time limit has its own source so a stop caused by it can be told apart from the user pressing Stop.
		_timeout = options.MaxDuration is { } limit ? new CancellationTokenSource(limit) : null;
		_cts = _timeout is null
			? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
			: CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _timeout.Token);
	}

	public IChatClient Model { get; }

	/// <summary>
	/// Makes the agent loop's model transport for <see cref="Model"/>; the second argument finds the function of a tool by name (a model that
	/// runs tools itself calls them). The host sets the one that suits the model (BeanCode.Harness.EssentialsAI for an on-device model); helper runs inherit it.
	/// </summary>
	public Func<IChatClient, Func<string, AIFunction?>, BeanCode.Harness.Core.Providers.IContentGenerator> Generators { get; init; } =
		(client, resolve) => new BeanCode.Harness.Core.Chat.ChatClientContentGenerator(client, resolve);

	public IAgentHost Host { get; }

	public AgentOptions Options { get; }

	/// <summary>Hooks of the client that started this run; helper runs inherit them.</summary>
	public AgentHooks? Hooks { get; set; }

	/// <summary>Takes the notes the main conversation has not seen yet (a background helper finished), as text to add to the next message to the model; null when there are none. Only the main run sets it.</summary>
	public Func<string?>? TakeNotifications { get; set; }

	/// <summary>Gives back notes that a model call took but did not deliver (it failed or was cancelled).</summary>
	public Action<string>? ReturnNotifications { get; set; }

	/// <summary>True for the run of a helper agent: its task updates leave the tasks of the other agents as they are.</summary>
	public bool IsHelper { get; set; }

	/// <summary>Finds instruction files in folders below the workspace when a tool touches a file there; null when the host loads none.</summary>
	public NestedInstructions? Nested { get; set; }

	/// <summary>Tells the model about skills in a folder below the workspace (or with <c>paths:</c>) when a tool touches a file there; null when the host reads no project skills.</summary>
	public Func<string, string?>? NestedSkills { get; set; }

	/// <summary>What the skills started in this run allow and take away (<c>allowed-tools</c>, <c>disallowed-tools</c>). A helper's run has its own.</summary>
	public SkillGrants SkillGrants { get; } = new();

	/// <summary>
	/// The skills the person started with <c>/name</c> for this run, with the text the model got (null when it ran in a helper, <c>context: fork</c>).
	/// The text is already in the conversation, so a Skill call for one of them neither asks nor starts it again (Claude Code tells the model the
	/// same in words).
	/// </summary>
	public System.Collections.Concurrent.ConcurrentDictionary<string, string?> UserStartedSkills { get; } = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>The skills the person agreed to run in this run (asked "Execute skill"), so reading the rest of a long one does not ask again.</summary>
	public System.Collections.Concurrent.ConcurrentDictionary<string, string> PreparedSkills { get; } = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>The conversation, handed to hooks.</summary>
	public string SessionId { get; set; } = "";

	/// <summary>The workspace folder, handed to hooks.</summary>
	public string Cwd { get; set; } = "";

	/// <summary>Asks the host whether a tool may run. <paramref name="input"/> is what the model gave the tool.</summary>
	public Task<PermissionResult> RequestPermissionAsync(string tool, System.Text.Json.Nodes.JsonObject input, string title, string detail, string? reason, CancellationToken ct) =>
		Host.CanUseToolAsync(tool, input, new ToolPermissionContext(CurrentCallId ?? "", title, detail, reason), ct);

	public CancellationToken Token => _cts.Token;

	public string? StopReason { get; private set; }

	/// <summary>True when the run was cancelled because it reached <see cref="AgentOptions.MaxDuration"/>.</summary>
	public bool TimedOut => _timeout?.IsCancellationRequested == true;

	/// <summary>True once a tool returned content from the web or a file; later changes are then confirmed with the user.</summary>
	public bool SawUntrustedContent { get; private set; }

	public void MarkUntrustedContent() => SawUntrustedContent = true;

	/// <summary>The user's message that started this run (a helper agent inherits its parent's), for checks such as "did they ask to save a file".</summary>
	public string? UserRequest { get; set; }

	/// <summary>True when the user started a skill that saves files, so Write does not need the words "save a file" in the request.</summary>
	public bool AllowFileWrites { get; set; }

	public IReadOnlyList<PlanStep> Plan { get; set; } = [];

	/// <summary>Set by the runner while a model call is in flight; find_tools calls it when it loads a tool that was not loaded before.</summary>
	public Action? OnToolsLoaded { get; set; }

	/// <summary>Share of <see cref="AgentOptions.MaxToolResultChars"/> a tool result may keep; the runner lowers it after the model reported a full context window.</summary>
	public double ToolResultScale { get; set; } = 1;

	public IReadOnlyList<Source> Sources
	{
		get { lock (_gate) return [.. _sources]; }
	}

	public void Emit(AgentEvent e) => _emit(e);

	// Links the model may open: the ones the user typed, search results and links inside earlier tool results.
	// A small model asked about "report.pdf" otherwise invents https://www.example.com/report.pdf.
	[GeneratedRegex(@"(?:https?://)?(?:[a-z0-9-]+\.)+[a-z]{2,}(?:[/?#][^\s<>""'\)\]]*)?", RegexOptions.IgnoreCase)]
	private static partial Regex UrlPattern();

	static string NormalizeUrl(string url)
	{
		var text = url.Trim().TrimEnd('.', ',', ';', ':', '!', '?', '/');
		text = Regex.Replace(text, "^https?://", "", RegexOptions.IgnoreCase);
		text = Regex.Replace(text, "^www\\.", "", RegexOptions.IgnoreCase);
		var hash = text.IndexOf('#');
		return (hash >= 0 ? text[..hash] : text).TrimEnd('/').ToLowerInvariant();
	}

	public void NoteUrls(string? text)
	{
		if (string.IsNullOrEmpty(text))
			return;
		lock (_gate)
			foreach (Match m in UrlPattern().Matches(text))
				_knownUrls.Add(NormalizeUrl(m.Value));
	}

	/// <summary>Remembers a search result's snippet so a page that blocks reading can still be answered from it.</summary>
	public void RememberSnippet(string url, string snippet)
	{
		lock (_gate)
			_snippets[NormalizeUrl(url)] = snippet;
	}

	public string? SnippetFor(string url)
	{
		lock (_gate)
			return _snippets.GetValueOrDefault(NormalizeUrl(url));
	}

	public bool IsKnownUrl(string url)
	{
		lock (_gate)
			return _knownUrls.Contains(NormalizeUrl(url));
	}

	public void InheritUrlsFrom(AgentRun parent)
	{
		UserRequest ??= parent.UserRequest;
		Hooks ??= parent.Hooks;
		if (SessionId.Length == 0)
			SessionId = parent.SessionId;
		if (Cwd.Length == 0)
			Cwd = parent.Cwd;
		AllowFileWrites |= parent.AllowFileWrites;
		string[] urls;
		lock (parent._gate)
			urls = [.. parent._knownUrls];
		lock (_gate)
			_knownUrls.UnionWith(urls);
	}

	internal string? CurrentCallId
	{
		get => s_currentCallId.Value;
		set => s_currentCallId.Value = value;
	}

	/// <summary>Called by a tool to tell the UI what it is doing right now.</summary>
	public void ReportProgress(string message, bool waitingForUser = false)
	{
		if (CurrentCallId is { } callId)
			Emit(new ToolProgress(callId, message, waitingForUser));
	}

	public void Stop(string reason)
	{
		StopReason ??= reason;
		_cts.Cancel();
	}

	// Calls whose tool asked a question of its own and was told to stop.
	readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _stopAfter = new();

	/// <summary>For a tool that asks the user a question of its own and is refused with "stop": the tool's wrapper ends the run once this call's result is in, as for a refused approval.</summary>
	public void StopAfterCall()
	{
		if (CurrentCallId is { } callId)
			_stopAfter[callId] = 0;
	}

	/// <summary>True, once, when <see cref="StopAfterCall"/> was called during the call.</summary>
	public bool TakeStopAfterCall(string callId) => _stopAfter.TryRemove(callId, out _);

	public void SetStopReason(string reason) => StopReason ??= reason;

	public int IncrementSearches() => Interlocked.Increment(ref _searches);

	public int IncrementQuestions() => Interlocked.Increment(ref _questions);

	public int IncrementPlanUpdates() => Interlocked.Increment(ref _planUpdates);

	public void AddSource(string title, string url)
	{
		lock (_gate)
		{
			if (!_sources.Any(s => s.Url == url))
				_sources.Add(new Source(title, url));
		}
	}

	/// <summary>Returns how many times in a row this exact call has now been made.</summary>
	public int TrackCall(string key)
	{
		lock (_gate)
		{
			if (key == _lastCallKey)
				return ++_repeatCount;
			_lastCallKey = key;
			return _repeatCount = 1;
		}
	}

	public void Dispose()
	{
		_cts.Dispose();
		_timeout?.Dispose();
	}
}
