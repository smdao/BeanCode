using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Tools;

/// <summary>Tools for the task list, scheduled prompts and background jobs.</summary>
internal static partial class TaskTools
{
	// ---- task list (one task at a time, with ids) ----

	public static AIFunction CreateTaskCreate(TaskBoard board) => new ToolFunction(
		"TaskCreate",
		"Add one task to the task list and get its id. Use TaskUpdate to change it later. Make a task list for work with 3 or more steps.",
		"""
		{"type":"object","properties":{
		 "text":{"type":"string","description":"Short description of the task, in the imperative (Run the tests)"},
		 "description":{"type":"string","description":"More detail about the task (optional)"},
		 "activeForm":{"type":"string","description":"The task in the present continuous, shown while it runs (Running the tests). Optional"}},
		 "required":["text"]}
		""",
		(args, _) =>
		{
			var text = args.Required("text").Trim();
			// A small model asked to change a task sometimes creates the list again; an unfinished task with the same text is not added twice.
			if (board.Steps.FirstOrDefault(s => s.Status != PlanStatus.Done && string.Equals(s.Text, text, StringComparison.OrdinalIgnoreCase)) is { } same)
				return Task.FromResult($"Task {same.Id} ({same.Text}) is already on the list; nothing was added. Use TaskUpdate with id {same.Id} to change it.\n{board.Format()}");
			var step = board.Add(text, out var warning, PlanStatus.Pending, args.String("description"), args.String("activeForm"));
			return Task.FromResult($"Created task {step.Id}: {step.Text}.\n{board.Format()}{(warning is null ? "" : "\n" + warning)}");
		});

	/// <param name="fromHelper">True when a helper agent calls it: a helper setting its task in_progress does not set the tasks of other agents back to pending.</param>
	public static AIFunction CreateTaskUpdate(TaskBoard board, Func<bool>? fromHelper = null) => new ToolFunction(
		"TaskUpdate",
		"Change the status or text of one task by id. Mark a task in_progress when you start it (only one at a time) and completed right when it is finished.",
		UpdateSchema,
		(args, _) => Task.FromResult(UpdateTask(board, args, fromHelper?.Invoke() == true)));

	const string UpdateSchema = """
		{"type":"object","properties":{
		 "id":{"type":"integer","description":"Task id from TaskList"},
		 "status":{"type":"string","enum":["pending","in_progress","completed","deleted"]},
		 "text":{"type":"string","description":"New description (optional)"},
		 "description":{"type":"string","description":"More detail about the task (optional)"},
		 "activeForm":{"type":"string","description":"The task in the present continuous, shown while it runs (optional)"}},
		 "required":["id"]}
		""";

	static string UpdateTask(TaskBoard board, ToolArgs args, bool fromHelper)
	{
		var id = args.Int("id", 0, 0, int.MaxValue);
		if (board.Get(id) is null)
			return $"Error: there is no task {id}. Call TaskList to see the ids.";
		var status = args.String("status")?.Trim().ToLowerInvariant();
		var newText = args.String("text");
		// Small models put the status in 'text' ({"id":1,"text":"Completed"}), which renamed the task: a status word there is the status.
		if (string.IsNullOrWhiteSpace(status) && newText?.Trim().ToLowerInvariant() is "completed" or "complete" or "done" or "in_progress" or "in progress" or "pending")
		{
			status = newText.Trim().ToLowerInvariant() is "complete" ? "completed" : newText.Trim().ToLowerInvariant();
			newText = null;
		}
		if (status == "deleted")
		{
			board.Remove(id);
			return $"Deleted task {id}.\n{board.Format()}";
		}
		PlanStatus? parsed = status switch
		{
			null or "" => null,
			"pending" => PlanStatus.Pending,
			"in_progress" or "in progress" => PlanStatus.InProgress,
			"done" or "completed" => PlanStatus.Done,
			_ => throw new ToolArgumentException("'status' must be pending, in_progress, completed or deleted"),
		};
		// A call with only the id changes nothing; small models then report the step as done. Say so, so the model calls again.
		if (parsed is null && newText is null && args.String("description") is null && args.String("activeForm") is null)
			throw new ToolArgumentException($"nothing to change for task {id}: pass 'status' (pending, in_progress, completed or deleted), 'text', 'description' or 'activeForm'");
		board.Update(id, newText, parsed, out var warning, args.String("description"), args.String("activeForm"), exclusive: !fromHelper);
		return $"Updated task {id}: {board.Get(id)?.Text}.\n{board.Format()}{(warning is null ? "" : "\n" + warning)}";
	}

	public static AIFunction CreateTaskList(TaskBoard board) => new ToolFunction(
		"TaskList",
		"List every task with its id and status.",
		"""{"type":"object","properties":{}}""",
		(_, _) => Task.FromResult(board.Format()));

	public static AIFunction CreateTaskGet(TaskBoard board) => new ToolFunction(
		"TaskGet",
		"Get one task by id.",
		"""
		{"type":"object","properties":{
		 "id":{"type":"integer","description":"Task id"}},
		 "required":["id"]}
		""",
		(args, _) =>
		{
			var id = args.Int("id", 0, 0, int.MaxValue);
			return Task.FromResult(board.Get(id) is { } step
				? TaskBoard.FormatStep(step)
				: $"Error: there is no task {id}.");
		});

	// ---- scheduled prompts ----

}
