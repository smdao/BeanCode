using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Tools;

internal static partial class InteractionTools
{
	const int MaxOptions = 4;

	const int MaxPlanUpdates = 6;

	public static AIFunction CreateExitPlanMode(AgentRun run, ToolServices services) => new ToolFunction(
		"ExitPlanMode",
		"Plan mode is on, so you can only read. When your plan is ready, call this with the plan so the user can approve it. After the user approves, plan mode ends and you can carry the plan out.",
		"""
		{"type":"object","properties":{
		 "plan":{"type":"string","description":"The plan, as short markdown"}},
		 "required":["plan"]}
		""",
		async (args, ct) =>
		{
			if (services.Mode() != PermissionMode.Plan)
				return "Plan mode is not on. Carry on with the task.";
			var plan = args.Required("plan");
			run.ReportProgress("Waiting for your approval of the plan", waitingForUser: true);
			var input = new System.Text.Json.Nodes.JsonObject { ["plan"] = plan };
			switch (await run.RequestPermissionAsync(ToolNames.ExitPlanMode, input, "Start working on this plan?", plan, "Plan mode asks before any change.", ct))
			{
				case PermissionResultAllow:
					services.SetMode(PermissionMode.Default);
					return "The user approved the plan. Plan mode is off: carry out the plan now.";
				case PermissionResultDeny deny:
					return $"{InstrumentedTool.DeclinedPrefix} this plan. {(string.IsNullOrWhiteSpace(deny.Message) ? "Ask what to change, then present a new plan." : deny.Message)}";
				default:
					return $"{InstrumentedTool.DeclinedPrefix} this plan. Ask what to change, then present a new plan.";
			}
		});

	public static AIFunction CreateUpdatePlan(AgentRun run, TaskBoard board) => new ToolFunction(
		"TodoWrite",
		"Legacy: sends the whole step-by-step plan at once. Prefer TaskCreate and TaskUpdate, which change one task by id. Send the full list each time. Exactly one step should be in_progress while working.",
		"""
		{"type":"object","properties":{
		 "steps":{"type":"array","description":"The full plan, as many steps as the task needs","items":{"type":"object","properties":{
		  "text":{"type":"string","description":"Short description of the step"},
		  "status":{"type":"string","enum":["pending","in_progress","done"]}},
		  "required":["text","status"]}}},
		 "required":["steps"]}
		""",
		(args, _) =>
		{
			// A small model can keep rewriting the plan without ever doing the work (29 updates in one request).
			if (run.IncrementPlanUpdates() > MaxPlanUpdates)
				return Task.FromResult($"Plan limit reached ({MaxPlanUpdates} updates). Stop planning: do the steps or answer the user with what you have.");
			var steps = ReadSteps(args.Element("steps"));
			if (steps.Count == 0)
				return Task.FromResult("Error: 'steps' must contain at least one step");

			var warning = board.Replace(steps);
			steps = [.. board.Steps];
			run.Plan = steps;

			var text = new StringBuilder($"Plan updated ({steps.Count(s => s.Status == PlanStatus.Done)}/{steps.Count} done):\n");
			foreach (var step in steps)
			{
				var mark = step.Status switch { PlanStatus.Done => "[x]", PlanStatus.InProgress => "[>]", _ => "[ ]" };
				text.Append($"{step.Id}. {mark} {step.Text}\n");
			}
			if (warning is not null)
				text.Append($"{warning}\n");
			return Task.FromResult(text.ToString().TrimEnd());
		});

	// Small models sometimes send the steps as plain strings or as a JSON-encoded string.
	static List<PlanStep> ReadSteps(JsonElement? element)
	{
		if (element is { ValueKind: JsonValueKind.String } s && s.GetString() is { } raw && raw.TrimStart().StartsWith('['))
		{
			try
			{
				using var doc = JsonDocument.Parse(raw);
				return ReadSteps(doc.RootElement.Clone());
			}
			catch (JsonException) { }
		}
		if (element is not { ValueKind: JsonValueKind.Array } array)
			return [];

		var steps = new List<PlanStep>();
		foreach (var item in array.EnumerateArray())
		{
			if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } plain)
			{
				steps.Add(new PlanStep(plain.Trim(), PlanStatus.Pending));
			}
			else if (item.ValueKind == JsonValueKind.Object
				&& item.TryGetProperty("text", out var t) && t.GetString() is { Length: > 0 } text)
			{
				var status = item.TryGetProperty("status", out var st) ? st.GetString() : null;
				steps.Add(new PlanStep(text.Trim(), status?.Trim().ToLowerInvariant() switch
				{
					"done" or "completed" => PlanStatus.Done,
					"in_progress" or "in progress" or "active" => PlanStatus.InProgress,
					_ => PlanStatus.Pending,
				}));
			}
		}
		return steps;
	}

}
