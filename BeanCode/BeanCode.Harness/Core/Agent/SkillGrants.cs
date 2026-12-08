using BeanCode.Harness.Core.Permissions;
using BeanCode.Sdk;
using System.Text.Json.Nodes;

namespace BeanCode.Harness.Core.Agent;

/// <summary>
/// What a running skill changed about the tools for the rest of the run (one query), like Claude Code's <c>allowed-tools</c> and <c>disallowed-tools</c>:
/// the calls its rules allow run without asking, and the tools it takes away cannot be called. Rules are Claude Code's: <c>Write</c>,
/// <c>Bash(git status:*)</c>, <c>Read(./docs/**)</c>, <c>WebFetch(domain:example.com)</c>, <c>mcp__server__tool</c>. They are read with the ported
/// <see cref="RuleParser"/>; a shell rule allows a command only when <see cref="ShellLite"/> can split it and every part matches a rule, so
/// <c>git status &amp;&amp; rm -rf x</c> or <c>git status $(rm x)</c> still asks.
/// </summary>
internal sealed class SkillGrants
{
	readonly object _gate = new();
	readonly List<PermissionRule> _allow = [];
	readonly HashSet<string> _blocked = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>Adds the rules of a skill that started. Returns the entries that could not be read as rules.</summary>
	public IReadOnlyList<string> Allow(IEnumerable<string> rules)
	{
		var bad = new List<string>();
		lock (_gate)
			foreach (var raw in rules)
			{
				var rule = RuleParser.ParseRule(raw.Trim());
				if (rule.Invalid)
					bad.Add(raw);
				else
					_allow.Add(rule);
			}
		return bad;
	}

	/// <summary>Takes tools away for the rest of the run.</summary>
	public void Block(IEnumerable<string> tools)
	{
		lock (_gate)
			foreach (var tool in tools)
				if (tool.Trim() is { Length: > 0 } name)
					_blocked.Add(name);
	}

	/// <summary>True when a skill took this tool away.</summary>
	public bool Blocks(string toolName)
	{
		lock (_gate)
			return _blocked.Count > 0 && _blocked.Any(entry => ToolNames.Matches(entry, toolName) || RuleParser.ResolveToolName(entry) == RuleParser.ResolveToolName(ToolNames.LegacyName(toolName) ?? toolName));
	}

	/// <summary>True when a rule of a running skill allows this call, so it runs without asking.</summary>
	/// <param name="toolName">The tool's name, as the product names it (<c>Read</c>, <c>run_shell_command</c>).</param>
	/// <param name="input">The call's arguments.</param>
	/// <param name="cwd">The folder relative paths and rules are read from (the workspace).</param>
	public bool Allows(string toolName, JsonObject input, string cwd)
	{
		PermissionRule[] rules;
		lock (_gate)
			rules = [.. _allow];
		if (rules.Length == 0)
			return false;
		// RuleParser knows the ported names (read_file, run_shell_command) and their other spellings (Read, Bash).
		var name = ToolNames.LegacyName(toolName) ?? toolName;
		if (RuleParser.ShellToolNames.Contains(RuleParser.ResolveToolName(name)))
			return AllowsCommand(rules, name, String(input, "command"));
		var path = String(input, "file_path") ?? String(input, "path");
		var context = new PathMatchContext(cwd, cwd);
		foreach (var rule in rules)
		{
			if (rule.SpecifierKind == SpecifierKind.Domain || (rule.Specifier?.StartsWith("domain:", StringComparison.OrdinalIgnoreCase) ?? false))
			{
				if (RuleParser.ToolMatchesRuleToolName(rule.ToolName, RuleParser.ResolveToolName(name)) && DomainMatches(rule.Specifier!, String(input, "url")))
					return true;
				continue;
			}
			if (RuleParser.MatchesRule(rule, name, filePath: path is null ? null : Absolute(path, cwd), pathContext: context, toolParams: input))
				return true;
			// The product's names that the ported rules do not know (Write is write_file there, so a few spellings are tried).
			if (string.IsNullOrEmpty(rule.Specifier) && ToolNames.Matches(rule.Raw, toolName))
				return true;
		}
		return false;
	}

	static bool AllowsCommand(PermissionRule[] rules, string toolName, string? command)
	{
		var shellRules = rules.Where(r => RuleParser.ToolMatchesRuleToolName(r.ToolName, RuleParser.ResolveToolName(toolName))).ToList();
		if (shellRules.Count == 0)
			return false;
		if (shellRules.Any(r => r.IsMatchAll))
			return true;
		if (string.IsNullOrWhiteSpace(command))
			return false;
		var parsed = ShellLite.Parse(command);
		if (!parsed.Parsed || parsed.SawSubstitution || parsed.Segments.Count == 0)
			return false;
		return parsed.Segments.All(segment => shellRules.Any(rule => RuleParser.MatchesRule(rule, toolName, command: segment.Text.Trim())));
	}

	static bool DomainMatches(string specifier, string? url)
	{
		var domain = specifier["domain:".Length..].Trim().ToLowerInvariant();
		if (domain.Length == 0 || url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
			return false;
		var host = uri.Host.ToLowerInvariant();
		if (domain.StartsWith("*.", StringComparison.Ordinal))
			return host.EndsWith(domain[1..], StringComparison.Ordinal);
		return host == domain || host.EndsWith("." + domain, StringComparison.Ordinal);
	}

	static string Absolute(string path, string cwd)
	{
		try
		{
			var expanded = path.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]) : path;
			return Path.GetFullPath(Path.IsPathRooted(expanded) ? expanded : Path.Combine(cwd, expanded));
		}
		catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
		{
			return path;
		}
	}

	static string? String(JsonObject input, string key) =>
		input[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
