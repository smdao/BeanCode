using System.Text.RegularExpressions;

namespace BeanCode.Harness.Skills.Plugins;

/// <summary>The <c>${…}</c> of a plugin's hook commands and MCP servers, filled in as Claude Code fills them.</summary>
internal static class PluginVariables
{
	static readonly Regex Variable = new(@"\$\{([A-Za-z_][A-Za-z0-9_.]*)(?::-([^}]*))?\}", RegexOptions.Compiled);

	/// <summary>
	/// Fills in <c>${CLAUDE_PLUGIN_ROOT}</c>, <c>${CLAUDE_PLUGIN_DATA}</c>, <c>${CLAUDE_PROJECT_DIR}</c> (also spelled <c>${BEANCODE_…}</c>) from
	/// <paramref name="values"/> and environment variables (<c>${NAME}</c>, <c>${NAME:-default}</c>). <c>${user_config.*}</c> is left as written:
	/// BeanCode has no plugin options. An environment variable that is not set, with no default, becomes empty.
	/// </summary>
	public static string Expand(string text, IReadOnlyDictionary<string, string> values) =>
		Variable.Replace(text, m =>
		{
			var name = m.Groups[1].Value;
			if (name.StartsWith("user_config.", StringComparison.Ordinal))
				return m.Value;
			foreach (var prefix in new[] { "CLAUDE_", "BEANCODE_" })
				if (name.StartsWith(prefix, StringComparison.Ordinal) && values.TryGetValue(name[prefix.Length..], out var known))
					return known;
			return Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : m.Groups[2].Success ? m.Groups[2].Value : "";
		});

	/// <summary>The environment a plugin's program gets besides its own: <c>CLAUDE_PLUGIN_ROOT</c> and the rest, in both spellings.</summary>
	public static IEnumerable<KeyValuePair<string, string>> ProgramEnvironment(IReadOnlyDictionary<string, string> values) =>
		values.SelectMany(v => new[] { KeyValuePair.Create("CLAUDE_" + v.Key, v.Value), KeyValuePair.Create("BEANCODE_" + v.Key, v.Value) });
}
