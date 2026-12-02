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
	public static AIFunction CreateCronCreate(CronStore cron) => new ToolFunction(
		"cron_create",
		"Schedule a prompt to run later. Give cron (5 fields: minute hour day-of-month month day-of-week, for example \"0 9 * * 1-5\") for a repeating schedule, or at (local date and time like 2026-12-31 18:30) to run once.",
		"""
		{"type":"object","properties":{
		 "prompt":{"type":"string","description":"What to do when the time comes"},
		 "cron":{"type":"string","description":"5-field cron expression for a repeating schedule"},
		 "at":{"type":"string","description":"Local date and time for a one-time run"}},
		 "required":["prompt"]}
		""",
		(args, _) =>
		{
			var prompt = args.Required("prompt");
			var expression = args.String("cron")?.Trim();
			var atText = args.String("at")?.Trim();
			DateTime? at = null;
			if (!string.IsNullOrEmpty(atText))
			{
				if (!DateTime.TryParse(atText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed))
					return Task.FromResult("Error: 'at' must be a local date and time such as 2026-12-31 18:30");
				at = parsed;
			}
			try
			{
				var job = cron.Add(prompt, string.IsNullOrEmpty(expression) ? null : expression, at);
				var next = CronStore.NextRun(job, DateTime.Now);
				return Task.FromResult($"Scheduled job {job.Id}: \"{job.Prompt}\" {(job.Cron is null ? $"once at {job.At:yyyy-MM-dd HH:mm}" : $"on cron \"{job.Cron}\"")}. Next run: {next:yyyy-MM-dd HH:mm}. It runs while the app is open, and a notification reminds you when it is due.");
			}
			catch (ArgumentException ex)
			{
				return Task.FromResult("Error: " + ex.Message);
			}
		});

	public static AIFunction CreateCronList(CronStore cron) => new ToolFunction(
		"cron_list",
		"List the scheduled prompts with their ids and next run time.",
		"""{"type":"object","properties":{}}""",
		(_, _) => Task.FromResult(FormatJobs(cron)));

	public static string FormatJobs(CronStore cron)
	{
		var jobs = cron.All();
		if (jobs.Count == 0)
			return "No scheduled prompts.";
		var text = new StringBuilder($"{jobs.Count} scheduled prompt(s):\n");
		foreach (var job in jobs)
		{
			var next = CronStore.NextRun(job, DateTime.Now);
			var when = job.EverySeconds is { } every ? $"loop every {LoopRun.Describe(TimeSpan.FromSeconds(every))}"
				: job.Dynamic ? "self-paced loop"
				: job.Cron is null ? $"once at {job.At:yyyy-MM-dd HH:mm}" : $"cron \"{job.Cron}\"";
			var ends = job.ExpiresAt is { } end ? $", expires {end:yyyy-MM-dd HH:mm}" : "";
			text.Append($"{job.Id}: \"{job.Prompt}\" — {when}, next run {(next is { } n ? n.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "never")}{ends}\n");
		}
		return text.ToString().TrimEnd();
	}

	public static AIFunction CreateCronDelete(CronStore cron) => new ToolFunction(
		"cron_delete",
		"Delete a scheduled prompt by id (see cron_list).",
		"""
		{"type":"object","properties":{
		 "id":{"type":"string","description":"Job id from cron_list"}},
		 "required":["id"]}
		""",
		(args, _) =>
		{
			var id = args.Required("id");
			return Task.FromResult(cron.Remove(id) ? $"Deleted scheduled job {id}." : $"Error: there is no scheduled job {id}.");
		});

	// ---- background jobs ----

	public static AIFunction CreateJobList(BackgroundJobs jobs) => new ToolFunction(
		"job_list",
		"List background jobs (commands and helper agents started in the background) with their ids and status.",
		"""{"type":"object","properties":{}}""",
		(_, _) => Task.FromResult(FormatJobs(jobs)));

	public static string FormatJobs(BackgroundJobs jobs)
	{
		var all = jobs.List();
		if (all.Count == 0)
			return "No background jobs.";
		return string.Join('\n', all.Select(j =>
			$"{j.Id}: [{j.Kind}] {j.Title} — {j.Status.ToString().ToLowerInvariant()}{(j.ExitCode is { } code && j.Status != BackgroundStatus.Running ? $" (exit {code})" : "")}, {j.PendingChars:N0} unread chars"));
	}

	public static AIFunction CreateJobOutput(BackgroundJobs jobs) => new ToolFunction(
		"job_output",
		"Read the output a background job produced since you last asked. Set wait_seconds to wait for more output or for the job to finish.",
		"""
		{"type":"object","properties":{
		 "id":{"type":"string","description":"Job id, for example b1"},
		 "wait_seconds":{"type":"integer","description":"Seconds to wait for new output, 0 to 60. Default 0"}},
		 "required":["id"]}
		""",
		async (args, ct) =>
		{
			var job = jobs.Get(args.Required("id")) ?? throw new ToolArgumentException("there is no such job; call job_list");
			var wait = args.Int("wait_seconds", 0, 0, 60);
			var deadline = DateTime.UtcNow.AddSeconds(wait);
			while (job.PendingChars == 0 && job.Status == BackgroundStatus.Running && DateTime.UtcNow < deadline)
				await Task.Delay(250, ct);
			return Describe(job, job.ReadNew());
		});

	public static AIFunction CreateJobStop(BackgroundJobs jobs) => new ToolFunction(
		"job_stop",
		"Stop a running background job by id.",
		"""
		{"type":"object","properties":{
		 "id":{"type":"string","description":"Job id, for example b1"}},
		 "required":["id"]}
		""",
		(args, _) =>
		{
			var id = args.Required("id");
			var job = jobs.Get(id);
			if (job is null)
				return Task.FromResult($"Error: there is no job {id}.");
			return Task.FromResult(jobs.Stop(id) ? $"Stopped job {id}." : $"Job {id} is not running (status: {job.Status.ToString().ToLowerInvariant()}).");
		});

	static string Describe(BackgroundJob job, string output)
	{
		var status = $"Job {job.Id} ({job.Title}): {job.Status.ToString().ToLowerInvariant()}{(job.ExitCode is { } code && job.Status != BackgroundStatus.Running ? $", exit code {code}" : "")}.";
		var trimmed = output.Length > 3_000 ? "…" + output[^3_000..] : output;
		return trimmed.Length == 0 ? $"{status} No new output." : $"{status}\n{trimmed}";
	}
}
