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
	public static AIFunction CreateAskUser(AgentRun run) => new ToolFunction(
		"AskUserQuestion",
		"Ask the user a question when important information is missing. Offer up to 4 short options when possible. Don't ask about minor details — pick a sensible default instead.",
		"""
		{"type":"object","properties":{
		 "question":{"type":"string","description":"A short, clear question"},
		 "options":{"type":"array","items":{"type":"string"},"description":"Up to 4 short answer choices"}},
		 "required":["question"]}
		""",
		async (args, ct) =>
		{
			var question = args.Required("question").Trim();
			var options = args.StringList("options").Distinct().Take(MaxOptions).ToList();

			if (run.IncrementQuestions() > run.Options.MaxQuestions)
				return $"Question limit reached ({run.Options.MaxQuestions}). Continue with a sensible default.";

			run.ReportProgress($"Waiting for your answer: {question}", waitingForUser: true);
			var answer = await run.Host.AskUserAsync(question, options.Count > 0 ? options : null, ct);
			return string.IsNullOrWhiteSpace(answer)
				? "User declined to answer. Continue with a sensible default or stop."
				: $"User answered: \"{answer.Trim()}\"";
		});

	public static AIFunction CreateGetDateTime() => new ToolFunction(
		"get_datetime",
		"Get the current local date, time and time zone. Use it for anything involving 'today', dates or deadlines. Pass target to count the days until (or since) a date.",
		"""{"type":"object","properties":{"target":{"type":"string","description":"Optional date as yyyy-MM-dd, for example 2026-12-25"}}}""",
		(args, _) =>
		{
			var now = DateTimeOffset.Now;
			var text = FormatNow(now, TimeZoneInfo.Local);
			if (args.String("target") is { Length: > 0 } target && DateTime.TryParse(target, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
			{
				var days = (date.Date - now.Date).Days;
				text += days switch
				{
					0 => $"\n{date:yyyy-MM-dd} is today.",
					> 0 => $"\n{date:yyyy-MM-dd} is in {days} day(s).",
					_ => $"\n{date:yyyy-MM-dd} was {-days} day(s) ago.",
				};
			}
			return Task.FromResult(text);
		});

	public static string FormatNow(DateTimeOffset now, TimeZoneInfo zone)
	{
		var offset = now.Offset;
		var sign = offset < TimeSpan.Zero ? "-" : "+";
		return $"{now.ToString("dddd, yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} (UTC{sign}{offset:hh\\:mm}, {zone.Id})";
	}
}
