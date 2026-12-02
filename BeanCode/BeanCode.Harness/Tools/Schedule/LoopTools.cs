using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using System.Globalization;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Tools;

/// <summary>The tool a self-paced loop (the /loop command without an interval) uses to choose its next run.</summary>
internal static class LoopTools
{
	public const int MinDelaySeconds = 60;
	public const int MaxDelaySeconds = 3600;

	public static AIFunction CreateScheduleWakeup(ToolServices services) => new ToolFunction(
		ToolNames.ScheduleWakeup,
		"Only inside a /loop that has no fixed interval: say when the loop runs again, or stop it. Give delaySeconds (60 to 3600) and a short reason, or stop=true when the task is finished.",
		"""
		{"type":"object","properties":{
		 "delaySeconds":{"type":"integer","description":"Seconds until the loop runs again, from 60 to 3600"},
		 "reason":{"type":"string","description":"One sentence: why this delay, or why the loop stops"},
		 "stop":{"type":"boolean","description":"True to end the loop"}}}
		""",
		(args, _) =>
		{
			if (services.CurrentLoop?.Invoke() is not { } loop)
				return Task.FromResult("Error: ScheduleWakeup only works while a /loop is running. To schedule something outside a loop use cron_create.");
			if (!loop.SelfPaced)
				return Task.FromResult($"Error: this loop repeats every {LoopRun.Describe(loop.Interval!.Value)} on its own. Do the task and finish; do not schedule anything.");

			var reason = args.String("reason")?.Trim();
			if (args.Bool("stop", false))
			{
				services.Cron.Remove(loop.Id);
				loop.Stopped = true;
				loop.Rescheduled = false;
				loop.NextAt = null;
				loop.Reason = reason;
				return Task.FromResult("Loop stopped. It will not run again.");
			}

			if (args.Element("delaySeconds") is null)
				return Task.FromResult("Error: give delaySeconds (60 to 3600), or stop=true to end the loop.");
			var delay = args.Int("delaySeconds", MinDelaySeconds, MinDelaySeconds, MaxDelaySeconds);
			var at = DateTime.Now.AddSeconds(delay);
			if (at >= loop.ExpiresAt)
			{
				services.Cron.Remove(loop.Id);
				loop.Stopped = true;
				loop.Reason = "the loop reached its time limit";
				return Task.FromResult($"The loop expires at {loop.ExpiresAt:yyyy-MM-dd HH:mm}, before that run. It was stopped.");
			}

			// The next run repeats the loop's own prompt. A tool argument is not taken for it: a small model fills it with the delay.
			services.Cron.AddWakeup(loop.Id, loop.Prompt, at, loop.ExpiresAt);
			loop.Rescheduled = true;
			loop.Stopped = false;
			loop.NextAt = at;
			loop.Reason = reason;
			return Task.FromResult(string.Create(CultureInfo.InvariantCulture, $"Next run at {at:HH:mm} (in {LoopRun.Describe(TimeSpan.FromSeconds(delay))}). It runs while the app is open."));
		});
}
