using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using Microsoft.Extensions.AI;
using System.Text.RegularExpressions;

namespace BeanCode.Sdk;

/// <summary>
/// One run of a loop (the <c>/loop</c> command): a prompt the agent repeats. With an <see cref="Interval"/> it repeats on its own
/// every so often. Without one the loop is self-paced: after each run the agent calls ScheduleWakeup to say when it should run
/// again, or to stop; a run that calls neither ends the loop.
/// </summary>
/// <remarks>
/// Pass it in <c>QueryOptions</c> for every run. The host keeps the loop alive between runs with <see cref="CronStore"/>
/// (<see cref="CronStore.AddLoop"/> for an interval, ScheduleWakeup for a self-paced loop) and a <see cref="CronScheduler"/>.
/// </remarks>
public sealed class LoopRun(string id, string prompt, TimeSpan? interval, DateTime expiresAt)
{
	/// <summary>The loop's id, the same in every run. <c>/loop stop ID</c> uses it.</summary>
	public string Id { get; } = id;

	/// <summary>What the agent does each run.</summary>
	public string Prompt { get; } = prompt;

	/// <summary>The fixed interval, or null for a self-paced loop.</summary>
	public TimeSpan? Interval { get; } = interval;

	/// <summary>True when the agent decides when the loop runs again.</summary>
	public bool SelfPaced => Interval is null;

	/// <summary>When the loop ends by itself.</summary>
	public DateTime ExpiresAt { get; } = expiresAt;

	/// <summary>Set by ScheduleWakeup: the agent chose a next run.</summary>
	public bool Rescheduled { get; internal set; }

	/// <summary>Set by ScheduleWakeup: the agent ended the loop.</summary>
	public bool Stopped { get; internal set; }

	/// <summary>Set when <c>/loop stop</c> ended the loop during this run.</summary>
	public bool StoppedByUser { get; internal set; }

	/// <summary>When the next run was set (self-paced loops, after ScheduleWakeup).</summary>
	public DateTime? NextAt { get; internal set; }

	/// <summary>The reason the agent gave for the next run or for stopping.</summary>
	public string? Reason { get; internal set; }

	/// <summary>
	/// Text added to the end of the prompt for one run, telling the agent it is inside a loop. The chat does not show it and the
	/// conversation history does not keep it.
	/// </summary>
	public string Instructions()
	{
		return Interval is { } every
			? $"\n\n[Loop instructions, not written by the user] This is one run of a loop that repeats every {Describe(every)} on its own. Do the task above now and report briefly what you found or changed. Do not schedule anything: the loop runs again by itself."
			: $"\n\n[Loop instructions, not written by the user] This is one run of a self-paced loop. Do the task above now. Then, as your last step, you MUST call the ScheduleWakeup tool: delaySeconds between 60 and 3600 (short while things are changing, long when nothing is) and a one-sentence reason; or stop=true if the task is finished or nothing more can change. If you do not call it, the loop ends after this run.";
	}

	/// <summary>"5 minutes", "2 hours", "1 day".</summary>
	public static string Describe(TimeSpan span) => span.TotalMinutes switch
	{
		< 60 => Plural((int)Math.Round(span.TotalMinutes), "minute"),
		< 1440 when span.TotalMinutes % 60 == 0 => Plural((int)span.TotalHours, "hour"),
		< 1440 => $"{(int)span.TotalHours} h {span.Minutes} min",
		_ when span.TotalHours % 24 == 0 => Plural((int)span.TotalDays, "day"),
		_ => $"{(int)span.TotalDays} d {span.Hours} h",
	};

	static string Plural(int n, string unit) => n == 1 ? $"1 {unit}" : $"{n} {unit}s";
}

