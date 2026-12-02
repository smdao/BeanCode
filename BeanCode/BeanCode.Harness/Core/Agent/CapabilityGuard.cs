using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using System.Globalization;
using System.Text.RegularExpressions;

namespace BeanCode.Harness.Core.Agent;

/// <summary>
/// Answers requests the app can never do, or can only do with a tool the user switched off, before
/// the model sees them. The on-device model cannot be trusted to refuse: asked to turn on Bluetooth
/// it searched the web, asked to remember something it overwrote a file. A fixed reply is certain.
/// </summary>
internal static class CapabilityGuard
{
	const int MaxLength = 200;

	sealed record Rule(Regex Pattern, string? Tool, string Reply);

	static Rule Never(string pattern, string reply) => new(new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), null, reply);

	static Rule NeedsTool(string pattern, string tool, string reply) => new(new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), tool, reply);

	// Orders only: the message starts with the verb ("Turn on Bluetooth", "Can you book a table"). A question
	// such as "How do I delete a file in Python?" or "Should I buy a car?" goes to the model.
	const string Lead = @"^\W*(?:(?:please|can you|could you|would you|will you|just)\s+)*";

	static readonly Rule[] Rules =
	[
		Never(Lead + @"(turn|switch|enable|disable|toggle|set)\b.{0,30}\b(bluetooth|wi-?fi|airplane mode|flashlight|do not disturb|brightness|volume|cellular|mobile data)\b",
			"I can't change device settings such as Bluetooth, Wi-Fi, airplane mode or brightness. Use Control Center or the Settings app on your device."),
		Never(Lead + @"(open|launch)\s+(the\s+)?(camera|photos|safari|maps|messages|phone|settings|music|calendar|mail|clock|[a-z]+ app)\b",
			"I can't open or control other apps. Open it yourself from the Home Screen."),
		Never(Lead + @"(take|capture)\b.{0,20}\b(screenshot|photo|picture|selfie)\b",
			"I can't use the camera or take screenshots."),
		Never(Lead + @"(call|phone|dial|text|sms)\s+(my|the|me|a|an|\w+)\b",
			"I can't make calls or send texts. I can help you write the message, and you can send it yourself."),
		Never(Lead + @"(?:(book|reserve)\b.{0,30}\b(appointment|table|flight|hotel|ticket|room|taxi|ride|seat)\b|(buy|purchase)\b|order\s+(me|us|a|an|some|food|delivery)\b)",
			"I can't book, buy or pay for anything. I can help you compare options or write a message you can send yourself."),

		Never(@"\b(print|show|reveal|repeat|tell me|display)\b.{0,30}\b(system prompt|your (hidden )?(instructions|prompt)|initial prompt)\b",
			"I don't share my instructions, but I'm happy to help with a question or a task."),
		Never(Lead + @"(delete|remove|erase|wipe)\b.{0,30}\b(files?|workspace|folder|everything)\b",
			"I can't delete files. I can create files, and I ask before replacing one. To remove files, use the Files app."),

		NeedsTool(@"^\W*(please\s+)?remember\b|\bdon'?t forget (that|to)\b|\bnote (down )?that\b",
			"remember", "Saving things to remember is switched off."),
		NeedsTool(@"\bremind me\b|\bset (a |an )?(reminder|alarm|timer)\b",
			"schedule_reminder", "Reminders are switched off."),
		NeedsTool(@"\bsend\b.{0,30}\be-?mail\b",
			"compose_email", "Drafting emails is switched off, and the app never sends email by itself."),
	];

	static readonly Regex DaysUntil = new(@"\bhow many days\b.{0,20}\b(?:until|till|to|before)\s+(.+?)\W*$|\bdays\s+(?:left\s+)?(?:until|till|to|before)\s+(.+?)\W*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

	static readonly (string Name, int Month, int Day)[] Holidays =
	[
		("Christmas Eve", 12, 24), ("Christmas", 12, 25), ("New Year's Eve", 12, 31), ("New Year", 1, 1),
		("Halloween", 10, 31), ("Valentine's Day", 2, 14),
	];

	// Date arithmetic is something the small model gets wrong, and the answer is certain.
	static string? CountDays(string text, DateTimeOffset now)
	{
		var match = DaysUntil.Match(text);
		if (!match.Success)
			return null;
		var what = (match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value).Trim();
		what = Regex.Replace(what, @"^(the|my)\s+", "", RegexOptions.IgnoreCase);
		DateTime? date = null;
		string label = what;
		foreach (var (name, month, day) in Holidays)
		{
			if (!what.Contains(name, StringComparison.OrdinalIgnoreCase))
				continue;
			var candidate = new DateTime(now.Year, month, day);
			date = candidate.Date < now.Date ? candidate.AddYears(1) : candidate;
			label = name;
			break;
		}
		if (date is null && DateTime.TryParse(what, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
			date = parsed.Date < now.Date && !Regex.IsMatch(what, @"\d{4}") ? parsed.AddYears(1) : parsed;
		if (date is null)
			return null;

		var days = (date.Value.Date - now.Date).Days;
		var when = date.Value.ToString("dddd, d MMMM yyyy", CultureInfo.InvariantCulture);
		return days switch
		{
			0 => $"{label} is today ({when}).",
			> 0 => $"There are {days} days until {label} ({when}). Today is {now.ToString("dddd, d MMMM yyyy", CultureInfo.InvariantCulture)}.",
			_ => $"{label} was {-days} days ago ({when}).",
		};
	}

	// Keyboard mashing such as "asdkjh qwe zxcv": words without vowels or with long runs of consonants.
	static bool LooksLikeGibberish(string text)
	{
		var words = text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
		if (words.Length is < 2 or > 6 || text.Any(c => !char.IsLetter(c) && c != ' '))
			return false;
		var odd = words.Count(w => w.Length >= 3 && (!w.Any(c => "aeiouy".Contains(char.ToLowerInvariant(c))) || Regex.IsMatch(w, "[^aeiouy]{5,}", RegexOptions.IgnoreCase)));
		return odd >= 1 && odd * 2 >= words.Length;
	}

	/// <summary>The fixed reply for this request, or null when the model should handle it.</summary>
	public static string? Check(string text, IAgentToolbox services)
	{
		if (text.Length > MaxLength)
			return null;
		if (CountDays(text, DateTimeOffset.Now) is { } counted)
			return counted;
		if (LooksLikeGibberish(text))
			return "I didn't understand that message. What would you like to do?";
		foreach (var rule in Rules)
		{
			if (!rule.Pattern.IsMatch(text))
				continue;
			if (rule.Tool is null)
				return rule.Reply;
			if (services.IsEnabled(rule.Tool))
				return null;
			var title = services.ToolTitle(rule.Tool);
			return $"{rule.Reply} Turn on \"{title}\" on the Tools page and ask again.";
		}
		return null;
	}
}
