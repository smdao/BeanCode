using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using System.Text;

namespace BeanCode.Harness.Core.Agent;

/// <summary>
/// The conversation's task list. Every step has an id so the model can change one step without
/// resending the list, and the list survives across messages and app restarts.
/// </summary>
internal sealed class TaskBoard
{
	readonly object _gate = new();
	readonly List<PlanStep> _steps = [];
	int _nextId = 1;

	public event Action? Changed;

	public IReadOnlyList<PlanStep> Steps
	{
		get { lock (_gate) return [.. _steps]; }
	}

	public PlanStep Add(string text, PlanStatus status = PlanStatus.Pending) => Add(text, out _, status);

	/// <param name="warning">Set when another step was in progress and was set back to pending, because only one step can be in progress (the newest stays).</param>
	public PlanStep Add(string text, out string? warning, PlanStatus status = PlanStatus.Pending, string? description = null, string? activeForm = null)
	{
		PlanStep step;
		lock (_gate)
		{
			step = new PlanStep(text.Trim(), status, _nextId++, Clean(description), Clean(activeForm));
			_steps.Add(step);
			warning = status == PlanStatus.InProgress ? KeepOnlyInProgress(step.Id) : null;
		}
		Changed?.Invoke();
		return step;
	}

	static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

	/// <summary>Sets every in-progress step except <paramref name="keep"/> back to pending. Call inside the lock. Returns a warning for the model, or null when nothing changed.</summary>
	string? KeepOnlyInProgress(int keep)
	{
		var demoted = new List<int>();
		for (var i = 0; i < _steps.Count; i++)
		{
			if (_steps[i].Status == PlanStatus.InProgress && _steps[i].Id != keep)
			{
				_steps[i] = _steps[i] with { Status = PlanStatus.Pending };
				demoted.Add(_steps[i].Id);
			}
		}
		return demoted.Count == 0
			? null
			: $"Warning: only one task can be in_progress. Task{(demoted.Count == 1 ? "" : "s")} {string.Join(", ", demoted)} {(demoted.Count == 1 ? "was" : "were")} set back to pending; task {keep} stays in_progress. Finish a task before you start the next.";
	}

	public PlanStep? Get(int id)
	{
		lock (_gate)
			return _steps.FirstOrDefault(s => s.Id == id);
	}

	public PlanStep? Update(int id, string? text, PlanStatus? status) => Update(id, text, status, out _);

	/// <param name="warning">Set when another step was in progress and was set back to pending (see <see cref="Add(string, out string?, PlanStatus, string?, string?)"/>).</param>
	public PlanStep? Update(int id, string? text, PlanStatus? status, out string? warning, string? description = null, string? activeForm = null, bool exclusive = true)
	{
		PlanStep? updated = null;
		warning = null;
		lock (_gate)
		{
			var index = _steps.FindIndex(s => s.Id == id);
			if (index >= 0)
			{
				updated = _steps[index] with
				{
					Text = string.IsNullOrWhiteSpace(text) ? _steps[index].Text : text.Trim(),
					Status = status ?? _steps[index].Status,
					Description = string.IsNullOrWhiteSpace(description) ? _steps[index].Description : description.Trim(),
					ActiveForm = string.IsNullOrWhiteSpace(activeForm) ? _steps[index].ActiveForm : activeForm.Trim(),
				};
				_steps[index] = updated;
				// A helper updates only its own task and must not demote the tasks of the main agent or of other helpers (exclusive false).
				if (status == PlanStatus.InProgress && exclusive)
					warning = KeepOnlyInProgress(id);
			}
		}
		if (updated is not null)
			Changed?.Invoke();
		return updated;
	}

	public bool Remove(int id)
	{
		bool removed;
		lock (_gate)
			removed = _steps.RemoveAll(s => s.Id == id) > 0;
		if (removed)
			Changed?.Invoke();
		return removed;
	}

	/// <summary>Replaces the whole list (TodoWrite); steps get fresh ids 1..n. When several steps are in progress the last one stays; the result is a warning for the model, or null.</summary>
	public string? Replace(IEnumerable<PlanStep> steps)
	{
		string? warning = null;
		lock (_gate)
		{
			_steps.Clear();
			_nextId = 1;
			foreach (var step in steps)
				_steps.Add(step with { Id = _nextId++ });
			var last = _steps.FindLastIndex(s => s.Status == PlanStatus.InProgress);
			if (last >= 0)
				warning = KeepOnlyInProgress(_steps[last].Id);
		}
		Changed?.Invoke();
		return warning;
	}

	public void Clear()
	{
		lock (_gate)
		{
			_steps.Clear();
			_nextId = 1;
		}
		Changed?.Invoke();
	}

	/// <summary>Restores saved steps keeping their ids.</summary>
	public void Load(IEnumerable<PlanStep> steps)
	{
		lock (_gate)
		{
			_steps.Clear();
			_steps.AddRange(steps);
			_nextId = _steps.Count == 0 ? 1 : _steps.Max(s => s.Id) + 1;
		}
		Changed?.Invoke();
	}

	public string Format()
	{
		var steps = Steps;
		if (steps.Count == 0)
			return "The task list is empty.";
		var text = new StringBuilder($"Tasks ({steps.Count(s => s.Status == PlanStatus.Done)}/{steps.Count} done):\n");
		foreach (var step in steps)
		{
			var mark = step.Status switch { PlanStatus.Done => "[x]", PlanStatus.InProgress => "[>]", _ => "[ ]" };
			text.Append($"{step.Id}. {mark} {step.Text}\n");
		}
		return text.ToString().TrimEnd();
	}

	/// <summary>One step with every field, for TaskGet.</summary>
	public static string FormatStep(PlanStep step) =>
		$"Task {step.Id}: {step.Text} (status: {step.Status.ToString().ToLowerInvariant()})"
		+ (step.Description is { } description ? $"\nDescription: {description}" : "")
		+ (step.ActiveForm is { } form ? $"\nActive form: {form}" : "");
}
