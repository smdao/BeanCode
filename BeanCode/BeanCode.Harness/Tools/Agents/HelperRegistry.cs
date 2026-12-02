using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;

namespace BeanCode.Sdk;

/// <summary>Where a helper agent is in its work.</summary>
public enum HelperState { Running, Done, Failed, Stopped }

/// <summary>A helper agent started with Agent, as a screen shows it: one block per helper.</summary>
/// <param name="Id">The agent id (<c>agent-1</c>); SendMessage takes it.</param>
/// <param name="Type">The subagent type (<c>Explore</c>, <c>general-purpose</c>, a name you defined...).</param>
/// <param name="Task">The task it was given.</param>
/// <param name="ToolCount">How many tools it has run.</param>
/// <param name="EndedAt">When it finished; null while it works.</param>
/// <param name="CurrentTool">What its tool is doing now; null when none is running.</param>
/// <param name="Summary">Its final summary, once it finished.</param>
/// <param name="ToolLog">One line per tool it ran, oldest first.</param>
public sealed record HelperInfo(string Id, string Type, string Task, HelperState State, int ToolCount, DateTimeOffset StartedAt, DateTimeOffset? EndedAt,
	string? CurrentTool, string? Summary, IReadOnlyList<string> ToolLog)
{
	/// <summary>How long it has worked, or worked in all when it finished.</summary>
	public TimeSpan Elapsed => (EndedAt ?? DateTimeOffset.Now) - StartedAt;
}

/// <summary>One helper agent: its history (kept so SendMessage can continue it), state and counters. Only in memory.</summary>
internal sealed class HelperRecord(string id, string type, string task, string? model)
{
	readonly object _gate = new();
	readonly List<string> _toolLog = [];
	HelperState _state = HelperState.Running;
	DateTimeOffset _startedAt = DateTimeOffset.Now;
	DateTimeOffset? _endedAt;
	int _toolCount;
	string? _currentTool;
	string? _summary;

	public string Id { get; } = id;

	public string Type { get; } = type;

	public string Task { get; } = task;

	/// <summary>The model name the helper runs on; null is the session's model.</summary>
	public string? Model { get; } = model;

	/// <summary>The helper's conversation. Lock it when reading.</summary>
	public List<ChatMessage> History { get; } = [];

	public HelperState State
	{
		get { lock (_gate) return _state; }
	}

	/// <summary>Starts another run of a helper that finished (SendMessage). False when it is still running or was stopped.</summary>
	public bool TryResume()
	{
		lock (_gate)
		{
			if (_state is not (HelperState.Done or HelperState.Failed))
				return false;
			_state = HelperState.Running;
			_startedAt = DateTimeOffset.Now;
			_endedAt = null;
			_toolCount = 0;
			_toolLog.Clear();
			_currentTool = null;
			return true;
		}
	}

	public void ToolStarted(string summary)
	{
		lock (_gate)
			_currentTool = summary;
	}

	public void ToolCompleted(string summary)
	{
		lock (_gate)
		{
			_toolCount++;
			_toolLog.Add(summary);
			_currentTool = null;
		}
	}

	public void Finish(HelperState state, string? summary)
	{
		lock (_gate)
		{
			// The first end counts: a stopped run that returns later, or a run that ends as it is stopped, does not change it.
			if (_state != HelperState.Running)
				return;
			_state = state;
			_endedAt = DateTimeOffset.Now;
			_currentTool = null;
			_summary = summary;
		}
	}

	public HelperInfo ToInfo()
	{
		lock (_gate)
			return new HelperInfo(Id, Type, Task, _state, _toolCount, _startedAt, _endedAt, _currentTool, _summary, [.. _toolLog]);
	}
}

/// <summary>The helper agents of one client, by id. A host reads them to draw a block per helper; SendMessage finds a helper to continue.</summary>
internal sealed class HelperRegistry
{
	const int MaxKept = 50;
	readonly object _gate = new();
	readonly List<HelperRecord> _helpers = [];
	int _next = 1;

	/// <summary>Raised, on any thread, when a helper starts, runs a tool or finishes.</summary>
	public event Action<HelperInfo>? Changed;

	public HelperRecord Create(string type, string task, string? model)
	{
		HelperRecord helper;
		lock (_gate)
		{
			helper = new HelperRecord($"agent-{_next++}", type, task, model);
			_helpers.Add(helper);
			// Memory is bounded: the oldest finished helpers (and their histories) are forgotten past this many.
			while (_helpers.Count > MaxKept && _helpers.FindIndex(h => h.State != HelperState.Running) is >= 0 and var old)
				_helpers.RemoveAt(old);
		}
		Publish(helper);
		return helper;
	}

	public HelperRecord? Get(string id)
	{
		lock (_gate)
			return _helpers.FirstOrDefault(h => h.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase));
	}

	public IReadOnlyList<HelperInfo> List()
	{
		lock (_gate)
			return [.. _helpers.Select(h => h.ToInfo())];
	}

	public IReadOnlyList<string> Ids()
	{
		lock (_gate)
			return [.. _helpers.Select(h => h.Id)];
	}

	public void Publish(HelperRecord helper)
	{
		try
		{
			Changed?.Invoke(helper.ToInfo());
		}
		catch (Exception)
		{
			// A faulty listener must not break the helper.
		}
	}

	/// <summary>Forgets every helper (a new conversation). Ids keep counting.</summary>
	public void Clear()
	{
		lock (_gate)
			_helpers.Clear();
	}
}
