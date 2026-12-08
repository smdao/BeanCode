using System.Globalization;
using System.Text;

namespace BeanCode.Harness.Core.Agent;

/// <summary>
/// The YAML front matter of a markdown file (a skill's <c>SKILL.md</c>): the lines between a first line <c>---</c> and the next <c>---</c>.
/// It reads the part of YAML that front matter uses, the way Claude Code reads a skill: plain, single- and double-quoted strings,
/// block strings (<c>|</c>, <c>&gt;</c> and their <c>-</c>/<c>+</c> forms), lists written <c>[a, b]</c> or as <c>- a</c> lines, and a map
/// one level deep (<c>metadata:</c>). Like Claude Code, a plain value is the whole rest of the line, so <c>description: Use: when # needed</c>
/// keeps its colon and hash. Anything deeper (a list of maps, a map of lists, as in <c>hooks:</c>) is kept as <see cref="FrontmatterBlock"/>:
/// it is there, but not read. Lines the reader cannot make sense of make the whole front matter an error; the body is still returned.
/// </summary>
internal sealed class Frontmatter
{
	Frontmatter(IReadOnlyDictionary<string, object> values, string body, bool present, string? error)
	{
		Values = values;
		Body = body;
		Present = present;
		Error = error;
	}

	/// <summary>The keys and their values: a string, a list of strings, a map of strings, or a <see cref="FrontmatterBlock"/>. Keys are compared as written.</summary>
	public IReadOnlyDictionary<string, object> Values { get; }

	/// <summary>The text after the front matter, without leading and trailing blank lines.</summary>
	public string Body { get; }

	/// <summary>True when the text starts with a front matter block (even one that could not be read).</summary>
	public bool Present { get; }

	/// <summary>Why the front matter could not be read; null when it was read (or there was none). The values are empty then.</summary>
	public string? Error { get; }

	/// <summary>Splits <paramref name="text"/> into front matter and body and reads the front matter.</summary>
	public static Frontmatter Parse(string text)
	{
		var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n').TrimStart('﻿');
		var lines = normalized.Split('\n');
		if (lines.Length == 0 || lines[0].TrimEnd() != "---")
			return new Frontmatter(new Dictionary<string, object>(), normalized.Trim(), false, null);
		var end = -1;
		for (var i = 1; i < lines.Length; i++)
		{
			var trimmed = lines[i].TrimEnd();
			if (trimmed is "---" or "...")
			{
				end = i;
				break;
			}
		}
		if (end < 0)
			return new Frontmatter(new Dictionary<string, object>(), normalized.Trim(), false, null);
		var body = string.Join('\n', lines.Skip(end + 1)).Trim();
		try
		{
			var values = ReadMap(lines[1..end]);
			return new Frontmatter(values, body, true, null);
		}
		catch (FormatException e)
		{
			return new Frontmatter(new Dictionary<string, object>(), body, true, e.Message);
		}
	}

	/// <summary>The value as a string: a string as it is, a list joined with ", ", null for a map, a block or nothing.</summary>
	public string? String(string key) => Values.TryGetValue(key, out var value) ? value switch
	{
		string s => s,
		IReadOnlyList<string> list => string.Join(", ", list),
		_ => null,
	} : null;

	/// <summary>
	/// The value as a list: a YAML list as it is; a string split on <paramref name="separators"/> (", " for <c>allowed-tools: Read, Write</c>,
	/// "|" for BeanCode's own <c>steps: a | b</c>). Empty entries are dropped. Null when the key is missing.
	/// </summary>
	public IReadOnlyList<string>? List(string key, params char[] separators) => Values.TryGetValue(key, out var value) ? value switch
	{
		IReadOnlyList<string> list => [.. list.Select(s => s.Trim()).Where(s => s.Length > 0)],
		string s => separators.Length == 0 ? (s.Trim().Length == 0 ? [] : [s.Trim()]) : [.. s.Split(separators, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)],
		_ => null,
	} : null;

	/// <summary>
	/// The value as true or false, the way Claude Code reads a flag: <c>true</c>, <c>yes</c>, <c>on</c>, <c>1</c> are true; <c>false</c>, <c>no</c>, <c>off</c>, <c>0</c> are
	/// false (any case). Null when the key is missing or holds something else.
	/// </summary>
	public bool? Bool(string key) => String(key)?.Trim().ToLowerInvariant() switch
	{
		"true" or "yes" or "on" or "1" => true,
		"false" or "no" or "off" or "0" => false,
		_ => null,
	};

	/// <summary>True when the key is there with something in it: not an empty string, list or map.</summary>
	public bool HasValue(string key) => Values.TryGetValue(key, out var value) && value switch
	{
		string s => s.Trim().Length > 0 && s.Trim() is not ("null" or "~" or "[]" or "{}"),
		IReadOnlyList<string> list => list.Count > 0,
		IReadOnlyDictionary<string, string> map => map.Count > 0,
		FrontmatterBlock block => block.Text.Trim().Length > 0,
		_ => false,
	};

	static Dictionary<string, object> ReadMap(string[] lines)
	{
		var values = new Dictionary<string, object>(StringComparer.Ordinal);
		var i = 0;
		while (i < lines.Length)
		{
			var line = lines[i];
			if (IsBlankOrComment(line))
			{
				i++;
				continue;
			}
			if (char.IsWhiteSpace(line[0]))
				throw new FormatException($"line {i + 2} is indented but belongs to no key");
			var colon = KeyColon(line);
			if (colon <= 0)
				throw new FormatException($"line {i + 2} is not 'key: value'");
			var key = Unquote(line[..colon].Trim());
			var rest = line[(colon + 1)..].Trim();
			i++;
			// The lines that belong to this key: the indented ones (and blank lines between them).
			var start = i;
			while (i < lines.Length && (lines[i].Trim().Length == 0 || char.IsWhiteSpace(lines[i][0]) || (rest.Length == 0 && lines[i].TrimStart().StartsWith("- ", StringComparison.Ordinal) && lines[i].StartsWith('-'))))
				i++;
			var block = lines[start..i];
			values[key] = ReadValue(rest, block, start + 2);
		}
		return values;
	}

	static object ReadValue(string rest, string[] block, int lineNumber)
	{
		if (rest.Length > 0 && (rest[0] == '|' || rest[0] == '>') && rest.Length <= 3 && rest.Skip(1).All(c => c is '-' or '+' or (>= '1' and <= '9')))
			return BlockScalar(rest, block);
		var nonBlank = block.Where(l => !IsBlankOrComment(l)).ToList();
		if (rest.Length == 0 || rest.StartsWith('#'))
		{
			if (nonBlank.Count == 0)
				return "";
			if (nonBlank.All(l => l.TrimStart().StartsWith('-')))
			{
				var items = new List<string>();
				foreach (var item in nonBlank)
				{
					var text = item.TrimStart()[1..].Trim();
					// A list item that is itself a map or a list ("- matcher: x"): the whole value is a structure this reader keeps as a block.
					if (KeyColon(text) > 0 && !IsQuoted(text) || text.StartsWith('-') || text.StartsWith('['))
						return new FrontmatterBlock(string.Join('\n', block));
					items.Add(Scalar(text));
				}
				return items;
			}
			if (nonBlank.All(l => KeyColon(l.Trim()) > 0))
			{
				var indent = Indent(nonBlank[0]);
				var map = new Dictionary<string, string>(StringComparer.Ordinal);
				foreach (var entry in nonBlank)
				{
					if (Indent(entry) != indent)
						return new FrontmatterBlock(string.Join('\n', block));
					var trimmed = entry.Trim();
					var colon = KeyColon(trimmed);
					var value = trimmed[(colon + 1)..].Trim();
					if (value.Length == 0)
						return new FrontmatterBlock(string.Join('\n', block));
					map[Unquote(trimmed[..colon].Trim())] = Scalar(value);
				}
				return map;
			}
			// A plain string written on the following lines.
			return string.Join(' ', nonBlank.Select(l => l.Trim()));
		}
		if (rest.StartsWith('[') && rest.EndsWith(']'))
			return FlowList(rest, lineNumber);
		if (rest.StartsWith('{'))
			return new FrontmatterBlock(rest);
		var first = Scalar(rest, lineNumber);
		// A plain value that goes on in the indented lines below it is one string, the lines joined with spaces.
		return nonBlank.Count == 0 || IsQuoted(rest) ? first : first + " " + string.Join(' ', nonBlank.Select(l => l.Trim()));
	}

	static string BlockScalar(string header, string[] block)
	{
		var literal = header[0] == '|';
		var chomp = header.Contains('-') ? '-' : header.Contains('+') ? '+' : ' ';
		var content = block.ToList();
		var indent = content.Where(l => l.Trim().Length > 0).Select(Indent).DefaultIfEmpty(0).Min();
		var stripped = content.Select(l => l.Trim().Length == 0 ? "" : l[Math.Min(indent, l.Length)..]).ToList();
		string text;
		if (literal)
			text = string.Join('\n', stripped);
		else
		{
			var folded = new StringBuilder();
			for (var i = 0; i < stripped.Count; i++)
			{
				var line = stripped[i];
				if (i > 0)
				{
					var previous = stripped[i - 1];
					folded.Append(line.Length == 0 || previous.Length == 0 || char.IsWhiteSpace(line.FirstOrDefault()) ? "\n" : " ");
				}
				folded.Append(line);
			}
			text = folded.ToString();
		}
		var body = text.TrimEnd('\n');
		return chomp switch
		{
			'-' => body,
			'+' => text,
			_ => body.Length == 0 ? "" : body + "\n",
		};
	}

	static List<string> FlowList(string text, int lineNumber)
	{
		var items = new List<string>();
		var inner = text[1..^1];
		var current = new StringBuilder();
		char? quote = null;
		for (var i = 0; i < inner.Length; i++)
		{
			var c = inner[i];
			if (quote is { } q)
			{
				current.Append(c);
				if (c == '\\' && q == '"' && i + 1 < inner.Length)
					current.Append(inner[++i]);
				else if (c == q)
					quote = null;
				continue;
			}
			if (c is '"' or '\'')
			{
				quote = c;
				current.Append(c);
			}
			else if (c is '[' or '{')
				throw new FormatException($"line {lineNumber}: a nested list or map is not supported");
			else if (c == ',')
			{
				AddItem();
			}
			else
				current.Append(c);
		}
		if (quote is not null)
			throw new FormatException($"line {lineNumber}: a quote is not closed");
		AddItem();
		return items;

		void AddItem()
		{
			var item = current.ToString().Trim();
			current.Clear();
			if (item.Length > 0)
				items.Add(Scalar(item, lineNumber));
		}
	}

	static string Scalar(string text, int lineNumber = 0)
	{
		text = text.Trim();
		if (text.Length >= 2 && text[0] == '"')
		{
			if (text[^1] != '"')
				throw new FormatException($"line {lineNumber}: a double quote is not closed");
			return DoubleQuoted(text[1..^1], lineNumber);
		}
		if (text.Length >= 2 && text[0] == '\'')
		{
			if (text[^1] != '\'')
				throw new FormatException($"line {lineNumber}: a single quote is not closed");
			return text[1..^1].Replace("''", "'");
		}
		if (text is "~" or "null" or "Null" or "NULL")
			return "";
		return text;
	}

	static string DoubleQuoted(string text, int lineNumber)
	{
		var result = new StringBuilder();
		for (var i = 0; i < text.Length; i++)
		{
			var c = text[i];
			if (c != '\\' || i + 1 >= text.Length)
			{
				result.Append(c);
				continue;
			}
			var next = text[++i];
			switch (next)
			{
				case 'n': result.Append('\n'); break;
				case 't': result.Append('\t'); break;
				case 'r': result.Append('\r'); break;
				case '0': result.Append('\0'); break;
				case '"': result.Append('"'); break;
				case '\\': result.Append('\\'); break;
				case '/': result.Append('/'); break;
				case ' ': result.Append(' '); break;
				case 'u' when i + 4 < text.Length && int.TryParse(text.AsSpan(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code):
					result.Append((char)code);
					i += 4;
					break;
				default:
					throw new FormatException($"line {lineNumber}: unknown escape \\{next}");
			}
		}
		return result.ToString();
	}

	static string Unquote(string key) => IsQuoted(key) ? Scalar(key) : key;

	static bool IsQuoted(string text) => text.Length >= 2 && (text[0] == '"' && text[^1] == '"' || text[0] == '\'' && text[^1] == '\'');

	/// <summary>The colon that ends a key (one followed by a space or the end of the line, outside quotes), or -1.</summary>
	static int KeyColon(string line)
	{
		char? quote = null;
		for (var i = 0; i < line.Length; i++)
		{
			var c = line[i];
			if (quote is { } q)
			{
				if (c == q)
					quote = null;
				continue;
			}
			if (i == 0 && c is '"' or '\'')
			{
				quote = c;
				continue;
			}
			if (c == ':' && (i + 1 == line.Length || line[i + 1] is ' ' or '\t'))
				return i;
			if (c == ' ' && i + 1 < line.Length && line[i + 1] == '#')
				return -1;
		}
		return -1;
	}

	static int Indent(string line) => line.Length - line.TrimStart().Length;

	static bool IsBlankOrComment(string line) => line.Trim().Length == 0 || line.TrimStart().StartsWith('#');
}

/// <summary>A front matter value with a structure the reader does not take apart (a list of maps, as under <c>hooks:</c>). <see cref="Text"/> is its lines as written.</summary>
internal sealed record FrontmatterBlock(string Text);
