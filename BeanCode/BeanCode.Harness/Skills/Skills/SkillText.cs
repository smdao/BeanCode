using System.Text;
using System.Text.RegularExpressions;

namespace BeanCode.Sdk;

/// <summary>
/// The text work on a skill's instructions before the model gets them, as Claude Code does it: filling in the arguments and variables,
/// finding the shell commands to run first (<c>!`command`</c> and <c>```!</c> blocks), and the marked block that keeps a skill in the conversation.
/// </summary>
internal static class SkillText
{
	/// <summary>The most characters a skill and the arguments filled into it may have (Claude Code's limit).</summary>
	public const int MaxChars = 4_000_000;

	const char EscapedDollar = '￿';
	const char Fence = '￾';

	/// <summary>
	/// Fills in the arguments the way Claude Code does: <c>$name</c> for each of <paramref name="names"/>, then <c>$ARGUMENTS[N]</c>, <c>$N</c> and
	/// <c>$ARGUMENTS</c>; <c>\$</c> stays a dollar sign; a place with no value (<c>$3</c> with two arguments) is left as it is. When nothing was
	/// filled in and there are arguments, they follow on a line <c>ARGUMENTS: …</c>. With <paramref name="arguments"/> null (the model started
	/// the skill without arguments) nothing is changed. A value is never filled in again, and with <paramref name="neutralizeShell"/> a value cannot
	/// start a shell command (<c>!`</c>).
	/// </summary>
	public static string Expand(string text, string? arguments, IReadOnlyList<string>? names = null, bool neutralizeShell = false)
	{
		if (arguments is null)
			return text;
		text = text.Replace(EscapedDollar, '�').Replace(Fence, '�');
		var total = text.Length;
		string Fill(string? value)
		{
			var plain = value ?? "";
			var safe = neutralizeShell ? NeutralizeShell(plain) : plain;
			total += Math.Max(plain.Length, safe.Length);
			if (total > MaxChars)
				throw new ArgumentException($"This skill and the arguments filled into it add up to more than {MaxChars:N0} characters. Use shorter arguments or fewer placeholders such as $ARGUMENTS.");
			// Each value is fenced and its dollars hidden, so a later replacement never reaches into it.
			return Fence + safe.Replace(EscapedDollar, '�').Replace(Fence, '�').Replace('$', EscapedDollar) + Fence;
		}
		List<string>? split = null;
		string? At(int index) => (split ??= SplitArguments(arguments)).ElementAtOrDefault(index);
		var named = (names ?? []).Select((name, i) => (Name: name, Index: i)).Where(n => n.Name.Length is > 0 and <= 64).Take(64).OrderByDescending(n => n.Name.Length).ToList();
		var escapable = string.Join('|', new[] { @"\d", "ARGUMENTS" }.Concat(named.Select(n => Regex.Escape(n.Name) + @"(?![\[\w])")));
		text = Regex.Replace(text, $@"(?<!\\)\\\$(?={escapable})", EscapedDollar.ToString());
		var filled = false;
		foreach (var (name, index) in named)
			text = Regex.Replace(text, $@"\${Regex.Escape(name)}(?![\[\w])", _ =>
			{
				filled = true;
				return Fill(At(index));
			});
		text = Regex.Replace(text, @"\$ARGUMENTS\[(\d+)\]", m =>
		{
			if (!int.TryParse(m.Groups[1].Value, out var n) || At(n) is not { } value)
				return EscapedDollar + m.Value[1..];
			filled = true;
			return Fill(value);
		});
		text = Regex.Replace(text, @"\$(\d+)(?!\w)", m =>
		{
			if (!int.TryParse(m.Groups[1].Value, out var n) || At(n) is not { } value)
				return m.Value;
			filled = true;
			return Fill(value);
		});
		if (text.Contains("$ARGUMENTS", StringComparison.Ordinal))
		{
			filled = true;
			text = text.Replace("$ARGUMENTS", Fill(arguments), StringComparison.Ordinal);
		}
		if (!filled && arguments.Length > 0)
			text += "\nARGUMENTS: " + Fill(arguments);
		return text.Replace(EscapedDollar, '$').Replace(Fence.ToString(), "", StringComparison.Ordinal);
	}

	/// <summary>Fills in <c>${NAME}</c> variables; BeanCode's names and Claude Code's (<c>${CLAUDE_SKILL_DIR}</c>…) are both accepted. Unknown ones stay.</summary>
	public static string Variables(string text, IReadOnlyDictionary<string, string> values)
	{
		foreach (var (name, value) in values)
		{
			text = text.Replace("${BEANCODE_" + name + "}", value, StringComparison.Ordinal);
			text = text.Replace("${CLAUDE_" + name + "}", value, StringComparison.Ordinal);
		}
		return text;
	}

	/// <summary>Claude Code's guard for a value filled into a skill that runs commands: <c>`!</c>, <c>!`</c> and a <c>!</c> at the start of a word lose their meaning.</summary>
	public static string NeutralizeShell(string value) =>
		Regex.Replace(value.Replace("`!", "` !", StringComparison.Ordinal).Replace("!`", "! `", StringComparison.Ordinal), @"(^|\s)!", "$1\\!", RegexOptions.Multiline);

	/// <summary>The arguments split the way a shell would: quotes keep spaces together. Text that does not split cleanly is split on spaces.</summary>
	public static List<string> SplitArguments(string text)
	{
		var items = new List<string>();
		if (string.IsNullOrWhiteSpace(text))
			return items;
		var current = new StringBuilder();
		var any = false;
		char? quote = null;
		for (var i = 0; i < text.Length; i++)
		{
			var c = text[i];
			if (quote is { } q)
			{
				if (c == q)
					quote = null;
				else if (c == '\\' && q == '"' && i + 1 < text.Length && text[i + 1] is '"' or '\\' or '$' or '`')
					current.Append(text[++i]);
				else
					current.Append(c);
				continue;
			}
			if (c is '"' or '\'')
			{
				quote = c;
				any = true;
			}
			else if (c == '\\' && i + 1 < text.Length)
			{
				current.Append(text[++i]);
				any = true;
			}
			else if (char.IsWhiteSpace(c))
			{
				if (any)
					items.Add(current.ToString());
				current.Clear();
				any = false;
			}
			else
			{
				current.Append(c);
				any = true;
			}
		}
		if (quote is not null)
			return [.. text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)];
		if (any)
			items.Add(current.ToString());
		return items;
	}

	/// <summary>A shell command in a skill: the text that is replaced (<paramref name="Raw"/>) and the command to run.</summary>
	public sealed record ShellBlock(string Raw, string Command, int At);

	static readonly Regex FencedShell = new(@"```!\s*\n?([\s\S]*?)\n?```", RegexOptions.Compiled);
	static readonly Regex InlineShell = new(@"(?<=^|\s)!`([^`]+)`", RegexOptions.Multiline | RegexOptions.Compiled);

	/// <summary>The commands a skill runs before the model reads it, as Claude Code finds them: <c>```!</c> blocks and <c>!`command`</c> after a space or at the start of a line.</summary>
	public static IReadOnlyList<ShellBlock> ShellBlocks(string text)
	{
		var blocks = new List<ShellBlock>();
		foreach (Match m in FencedShell.Matches(text))
			if (m.Groups[1].Value.Trim() is { Length: > 0 } command)
				blocks.Add(new ShellBlock(m.Value, command, m.Index));
		if (text.Contains("!`", StringComparison.Ordinal))
		{
			// Other code spans are blanked first, so a `!x` inside `code` is not taken for a command.
			var masked = Regex.Replace(text, "`[^`\n]+`", m => m.Index > 0 && text[m.Index - 1] is '!' or '`' ? m.Value : "`" + new string(' ', m.Length - 2) + "`");
			foreach (Match m in InlineShell.Matches(masked))
				if (text.Substring(m.Groups[1].Index, m.Groups[1].Length).Trim() is { Length: > 0 } command && !blocks.Any(b => m.Index >= b.At && m.Index < b.At + b.Raw.Length))
					blocks.Add(new ShellBlock(text.Substring(m.Index, m.Length), command, m.Index));
		}
		return [.. blocks.OrderBy(b => b.At)];
	}

	// ---- the skill block kept in the conversation ----

	const string BlockOpen = "\n\n[Skill \"";
	const string BlockMark = "\", not written by the user";
	static readonly Regex BlockStart = new("\n\n\\[Skill \"[^\"\n]*\", not written by the user", RegexOptions.Compiled);

	/// <summary>
	/// The block that carries a skill's instructions at the end of the user's message, so the model has them in later messages too. The
	/// conversation shown to people (<c>Transcript</c>), the saved session and <c>/rewind</c> leave it out.
	/// </summary>
	public static string Block(string name, string note, string instructions) =>
		$"{BlockOpen}{name.Replace('"', '\'')}{BlockMark}{note}]\n{instructions.Trim()}";

	/// <summary>The user's own words of a message: the text before the first skill block.</summary>
	public static string UserWords(string text)
	{
		var match = BlockStart.Match(text);
		return match.Success ? text[..match.Index] : text;
	}

	/// <summary>The skill blocks of a message (everything from the first one on), or null when it has none.</summary>
	public static string? Blocks(string text)
	{
		var match = BlockStart.Match(text);
		return match.Success ? text[match.Index..] : null;
	}

	/// <summary>Each skill block of a message, with the skill's name.</summary>
	public static IEnumerable<(string Name, string Text)> EachBlock(string text)
	{
		var matches = BlockStart.Matches(text);
		for (var i = 0; i < matches.Count; i++)
		{
			var start = matches[i].Index;
			var end = i + 1 < matches.Count ? matches[i + 1].Index : text.Length;
			var block = text[start..end];
			var nameStart = BlockOpen.Length;
			var nameEnd = block.IndexOf('"', nameStart);
			yield return (nameEnd > nameStart ? block[nameStart..nameEnd] : "", block);
		}
	}
}
