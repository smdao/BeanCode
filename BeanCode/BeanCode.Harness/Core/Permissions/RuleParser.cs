using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BeanCode.Harness.Core.Diagnostics;
using BeanCode.Harness.Core.Utils;

namespace BeanCode.Harness.Core.Permissions;

// TODO(port): S-50 MCP rule matching (wildcards, legacy spellings, ambiguity checks), domain rules (WebFetch), buildPermissionRules and persisting "always allow" — skipped because Phase 1 has no MCP/web tools and persists no rules (plan A-11); a rule naming an MCP tool matches that exact name only
// TODO(port): S-92 matchesToolPattern, getRuleDisplayName and buildHumanReadableRuleLabel — skipped because they serve the subagent declaration filter and the "always allow" UI, neither of which exists in Phase 1

/// <summary>
/// Parsing and matching of permission rules (<c>permissions/rule-parser.ts</c>): <c>Tool</c> or <c>Tool(specifier)</c>, tool-name aliases and
/// meta-categories (<c>Read</c> covers grep/glob/list, <c>Edit</c> covers write, <c>Bash</c> covers monitor), shell-command globs with word-boundary
/// semantics, gitignore-style path patterns with canonical (symlink-resolved) matching, and <c>key:value</c> parameter matchers.
/// </summary>
public static class RuleParser
{
    private static readonly DebugLogger Logger = DebugLogger.Create("PERMISSIONS");

    // ---- tool names, aliases and categories ------------------------------------------------------------------------

    /// <summary>The shell tools: they use command-style specifiers (<c>SHELL_TOOL_NAMES</c>).</summary>
    public static IReadOnlySet<string> ShellToolNames { get; } = new HashSet<string>(StringComparer.Ordinal) { "run_shell_command", "monitor" };

    private static readonly HashSet<string> ReadTools = new(StringComparer.Ordinal) { "read_file", "zoom_image", "grep_search", "glob", "list_directory" };

    private static readonly HashSet<string> EditTools = new(StringComparer.Ordinal) { "edit", "write_file", "notebook_edit" };

    private static readonly HashSet<string> WebFetchTools = new(StringComparer.Ordinal) { "web_fetch" };

    // Aliases of the tools Phase 1 has plus the tools whose names the permission flow names (plan A-25; subset of `TOOL_NAME_ALIASES`, 49-327).
    private static readonly (string Canonical, string[] Names)[] AliasGroups =
    [
        ("run_shell_command", ["run_shell_command", "Shell", "ShellTool", "Bash"]),
        ("exec", ["exec", "Exec", "ExecTool"]),
        ("edit", ["edit", "Edit", "EditTool", "replace"]),
        ("notebook_edit", ["notebook_edit", "NotebookEdit", "NotebookEditTool"]),
        ("write_file", ["write_file", "WriteFile", "WriteFileTool", "Write"]),
        ("read_file", ["read_file", "ReadFile", "ReadFileTool", "Read"]),
        ("zoom_image", ["zoom_image", "ZoomImage", "ZoomImageTool"]),
        ("grep_search", ["grep_search", "Grep", "GrepTool", "search_file_content", "SearchFiles"]),
        ("glob", ["glob", "Glob", "GlobTool", "FindFiles"]),
        ("list_directory", ["list_directory", "ListFiles", "ListFilesTool", "ReadFolder"]),
        ("todo_write", ["todo_write", "TodoList", "TodoWrite", "TodoWriteTool"]),
        ("web_fetch", ["web_fetch", "WebFetch", "WebFetchTool"]),
        ("web_search", ["web_search", "WebSearch", "WebSearchTool"]),
        ("agent", ["agent", "Agent", "AgentTool", "task", "Task", "TaskTool"]),
        ("skill", ["skill", "Skill", "SkillTool"]),
        ("exit_plan_mode", ["exit_plan_mode", "ExitPlanMode", "ExitPlanModeTool"]),
        ("enter_plan_mode", ["enter_plan_mode", "EnterPlanMode", "EnterPlanModeTool"]),
        ("ask_user_question", ["ask_user_question", "AskUserQuestion", "AskUserQuestionTool"]),
        ("monitor", ["monitor", "Monitor", "MonitorTool"]),
        ("lsp", ["lsp", "Lsp", "LspTool"]),
        ("save_memory", ["save_memory", "SaveMemory", "SaveMemoryTool"]),
    ];

    private static readonly Dictionary<string, string> ToolNameAliases = BuildAliasMap();

    private static Dictionary<string, string> BuildAliasMap()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (canonical, names) in AliasGroups)
        {
            foreach (var name in names)
            {
                map[name] = canonical;
            }
        }

        return map;
    }

    /// <summary>Resolves a raw tool name or alias to its canonical name; unknown names (MCP tools) come back unchanged (<c>resolveToolName</c>).</summary>
    public static string ResolveToolName(string rawName) => ToolNameAliases.TryGetValue(rawName, out var canonical) ? canonical : rawName;

    /// <summary>Every name that <see cref="ResolveToolName"/> resolves to <paramref name="canonicalName"/>, meta-categories not expanded.</summary>
    public static IReadOnlyList<string> GetToolNameAliases(string canonicalName) =>
        [.. ToolNameAliases.Where(p => p.Value == canonicalName).Select(static p => p.Key)];

    /// <summary>The specifier kind of a canonical tool name (<c>getSpecifierKind</c>).</summary>
    public static SpecifierKind GetSpecifierKind(string canonicalToolName)
    {
        if (ShellToolNames.Contains(canonicalToolName))
        {
            return SpecifierKind.Command;
        }

        if (ReadTools.Contains(canonicalToolName) || EditTools.Contains(canonicalToolName))
        {
            return SpecifierKind.Path;
        }

        return WebFetchTools.Contains(canonicalToolName) ? SpecifierKind.Domain : SpecifierKind.Literal;
    }

    /// <summary>
    /// Whether a tool is covered by a rule's tool name, meta-categories included: <c>Read</c> covers zoom/grep/glob/list, <c>Edit</c> covers
    /// write/notebook, <c>Bash</c> covers <c>monitor</c> (so a shell rule is not bypassed by switching tool); a <c>Monitor</c> rule does not cover shell.
    /// </summary>
    public static bool ToolMatchesRuleToolName(string ruleToolName, string contextToolName)
    {
        if (ruleToolName == contextToolName)
        {
            return true;
        }

        return (ruleToolName == "read_file" && ReadTools.Contains(contextToolName))
            || (ruleToolName == "edit" && EditTools.Contains(contextToolName))
            || (ruleToolName == "run_shell_command" && contextToolName == "monitor");
    }

    // ---- parsing ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Parses <c>ToolName</c> or <c>ToolName(specifier)</c>. A rule with unbalanced parentheses comes back with <see cref="PermissionRule.Invalid"/> set
    /// and never matches. The legacy <c>:*</c> suffix of a command specifier means <c> *</c>; <c>key:value</c> parameter matchers are extracted only
    /// for literal-specifier tools (not MCP tools).
    /// </summary>
    public static PermissionRule ParseRule(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var trimmed = JsCompat.Trim(raw);
        var openParen = trimmed.IndexOf('(', StringComparison.Ordinal);
        if (openParen < 0)
        {
            return new PermissionRule { Raw = trimmed, ToolName = ResolveToolName(trimmed) };
        }

        var toolPart = JsCompat.Trim(trimmed[..openParen]);
        if (!trimmed.EndsWith(')'))
        {
            // malformed: unbalanced parentheses — invalid, so it never matches
            return new PermissionRule { Raw = trimmed, ToolName = ResolveToolName(toolPart), Invalid = true };
        }

        var rawSpecifier = trimmed[(openParen + 1)..^1];
        var canonicalName = ResolveToolName(toolPart);
        SpecifierKind? kind = rawSpecifier.Length > 0 ? GetSpecifierKind(canonicalName) : null;
        if (kind == SpecifierKind.Command)
        {
            // legacy `:*` suffix (deprecated, equivalent to ` *`)
            rawSpecifier = rawSpecifier.Replace(":*", " *", StringComparison.Ordinal);
        }

        string? specifier = rawSpecifier;
        List<ToolParamMatcher>? matchers = null;
        if (kind == SpecifierKind.Literal && !canonicalName.StartsWith("mcp__", StringComparison.Ordinal) && rawSpecifier.Contains(':', StringComparison.Ordinal))
        {
            // `Agent(coder,model:opus,type:*)` → specifier "coder", matchers model:opus and type:*
            var plainParts = new List<string>();
            var found = new List<ToolParamMatcher>();
            foreach (var rawPart in rawSpecifier.Split(','))
            {
                var part = JsCompat.Trim(rawPart);
                var colon = part.IndexOf(':', StringComparison.Ordinal);
                if (colon > 0)
                {
                    var key = JsCompat.Trim(part[..colon]);
                    var valuePattern = JsCompat.Trim(part[(colon + 1)..]);
                    if (key.Length > 0 && IsParamKey(key))
                    {
                        if (valuePattern.Length == 0)
                        {
                            Logger.Warn($"Empty valuePattern in rule \"{trimmed}\": key=\"{key}\" will only match empty strings. Use \"*\" to match any value.");
                        }

                        found.Add(new ToolParamMatcher(key, valuePattern));
                        continue;
                    }

                    if (key.Length > 0)
                    {
                        Logger.Warn($"Invalid key \"{key}\" in rule \"{trimmed}\": keys must match /^[a-zA-Z_][a-zA-Z0-9_]*$/. Hyphens and dots are not supported.");
                    }
                }

                plainParts.Add(part);
            }

            if (found.Count > 0)
            {
                matchers = found;
                var plain = JsCompat.Trim(string.Join(',', plainParts));
                specifier = plain.Length > 0 ? plain : null;
            }
        }
        else if (kind != SpecifierKind.Literal && kind is not null && rawSpecifier.Contains(':', StringComparison.Ordinal) && !rawSpecifier.StartsWith("domain:", StringComparison.Ordinal))
        {
            Logger.Warn($"key:value syntax is only supported for literal-specifier tools (got {kind} for \"{canonicalName}\")");
        }

        return new PermissionRule
        {
            Raw = trimmed,
            ToolName = canonicalName,
            Specifier = specifier,
            SpecifierKind = kind,
            ToolParamMatchers = matchers,
        };
    }

    private static bool IsParamKey(string key)
    {
        if (!(char.IsAsciiLetter(key[0]) || key[0] == '_'))
        {
            return false;
        }

        foreach (var c in key)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Parses rule strings, skipping empty entries; malformed rules are kept (<see cref="PermissionRule.Invalid"/>) so the caller can report them.</summary>
    public static IReadOnlyList<PermissionRule> ParseRules(IEnumerable<string> raws)
    {
        var rules = new List<PermissionRule>();
        foreach (var raw in raws)
        {
            if (string.IsNullOrWhiteSpace(raw) || JsCompat.Trim(raw).Length == 0)
            {
                continue;
            }

            var rule = ParseRule(raw);
            if (rule.Invalid)
            {
                Logger.Warn($"Ignoring malformed rule (unbalanced parentheses): {rule.Raw}");
            }

            rules.Add(rule);
        }

        return rules;
    }

    // ---- shell command matching ------------------------------------------------------------------------------------

    private static readonly ConcurrentDictionary<string, Regex> CommandRegexCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Matches one simple command against a shell glob (<c>matchesCommandPattern</c>): <c>*</c> may stand anywhere; a space before <c>*</c> enforces a word
    /// boundary (<c>ls *</c> matches <c>ls -la</c> but not <c>lsof</c>, <c>ls*</c> matches both); without <c>*</c> the pattern is a prefix on the first
    /// simple command (<c>git commit</c> matches <c>git commit -m x</c>, not <c>gitcommit</c>); a lone <c>*</c> matches everything; leading
    /// <c>VAR=value</c> assignments are ignored. Compound commands must be split by the caller.
    /// </summary>
    public static bool MatchesCommandPattern(string pattern, string command)
    {
        var normalized = ShellLite.StripLeadingVariableAssignments(command);
        if (pattern == "*")
        {
            return true;
        }

        if (!pattern.Contains('*', StringComparison.Ordinal))
        {
            return normalized == pattern || normalized.StartsWith(pattern + " ", StringComparison.Ordinal);
        }

        return CommandRegexCache.GetOrAdd(pattern, BuildCommandRegex).IsMatch(normalized);
    }

    private static Regex BuildCommandRegex(string pattern)
    {
        // `^` / `$` become \A / \z: .NET `$` also matches before a final \n (T-05). The `s` flag is Singleline. NonBacktracking keeps
        // multi-wildcard patterns linear on a model-controlled command (no ReDoS).
        var regex = new StringBuilder(@"\A");
        var pos = 0;
        while (pos < pattern.Length)
        {
            var starIdx = pattern.IndexOf('*', pos);
            if (starIdx < 0)
            {
                regex.Append(Regex.Escape(pattern[pos..]));
                break;
            }

            var literalBefore = pattern[pos..starIdx];
            if (starIdx > 0 && pattern[starIdx - 1] == ' ')
            {
                // word-boundary wildcard `ls *`: the literal without its trailing space, then (space + anything) or nothing
                regex.Append(Regex.Escape(literalBefore[..^1]));
                regex.Append("(?: .*)?");
            }
            else
            {
                regex.Append(Regex.Escape(literalBefore));
                regex.Append(".*");
            }

            pos = starIdx + 1;
        }

        regex.Append(@"\z");
        return new Regex(regex.ToString(), RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(2));
    }

    // ---- tool parameter matching -----------------------------------------------------------------------------------

    /// <summary>Linear-time greedy glob match, case-insensitive, <c>*</c> matches any substring (<c>matchesParamValuePattern</c>).</summary>
    private static bool MatchesParamValuePattern(string pattern, string value)
    {
        var normalizedPattern = pattern.ToLowerInvariant();
        var normalizedValue = value.ToLowerInvariant();
        if (normalizedPattern == "*")
        {
            return true;
        }

        if (!normalizedPattern.Contains('*', StringComparison.Ordinal))
        {
            return normalizedValue == normalizedPattern;
        }

        var segments = normalizedPattern.Split('*');
        var pos = 0;
        if (segments[0].Length > 0)
        {
            if (!normalizedValue.StartsWith(segments[0], StringComparison.Ordinal))
            {
                return false;
            }

            pos = segments[0].Length;
        }

        for (var i = 1; i < segments.Length - 1; i++)
        {
            var seg = segments[i];
            if (seg.Length == 0)
            {
                continue;
            }

            var idx = normalizedValue.IndexOf(seg, pos, StringComparison.Ordinal);
            if (idx < 0)
            {
                return false;
            }

            pos = idx + seg.Length;
        }

        var last = segments[^1];
        if (last.Length > 0)
        {
            return normalizedValue.Length - pos >= last.Length && normalizedValue.EndsWith(last, StringComparison.Ordinal);
        }

        return true;
    }

    private static bool EvaluateParamMatchers(IReadOnlyList<ToolParamMatcher> matchers, JsonObject? toolParams, string ruleRaw)
    {
        if (toolParams is null)
        {
            Logger.Debug($"Param matcher rule \"{ruleRaw}\" skipped: no toolParams");
            return false;
        }

        foreach (var matcher in matchers)
        {
            if (!toolParams.TryGetPropertyValue(matcher.Key, out var node) || node is null)
            {
                return false;
            }

            // only strings and numbers are matched; booleans, objects and arrays never match
            string actual;
            if (node is JsonValue value && value.TryGetValue<string>(out var text))
            {
                actual = text;
            }
            else if (node is JsonValue number && number.GetValueKind() == System.Text.Json.JsonValueKind.Number)
            {
                actual = number.ToJsonString();
            }
            else
            {
                return false;
            }

            if (!MatchesParamValuePattern(matcher.ValuePattern, actual))
            {
                return false;
            }
        }

        return true;
    }

    // ---- file path matching ----------------------------------------------------------------------------------------

    private static string ToPosixPath(string path) =>
        Path.DirectorySeparatorChar == '\\' ? path.Replace('\\', '/') : path; // A-26: Windows is not supported; on POSIX a backslash is an ordinary character

    /// <summary><c>path.join</c> for POSIX paths: resolves <c>.</c> and <c>..</c>, collapses <c>//</c>, keeps a trailing <c>/</c>.</summary>
    internal static string PosixJoin(string first, string second)
    {
        var joined = second.Length == 0 ? first : first + "/" + second;
        if (joined.Length == 0)
        {
            return ".";
        }

        var absolute = joined[0] == '/';
        var trailing = joined[^1] == '/';
        var stack = new List<string>();
        foreach (var part in joined.Split('/'))
        {
            if (part.Length == 0 || part == ".")
            {
                continue;
            }

            if (part == ".." && stack.Count > 0 && stack[^1] != "..")
            {
                stack.RemoveAt(stack.Count - 1);
            }
            else if (part == ".." && absolute)
            {
                // `/..` is `/`
            }
            else
            {
                stack.Add(part);
            }
        }

        var body = string.Join('/', stack);
        var result = absolute ? "/" + body : body;
        if (result.Length == 0)
        {
            result = ".";
        }

        return trailing && !result.EndsWith('/') ? result + "/" : result;
    }

    /// <summary>
    /// Resolves a path specifier to an absolute glob (<c>resolvePathPattern</c>): <c>//path</c> is absolute, <c>~/path</c> home-relative, <c>/path</c>
    /// relative to the PROJECT ROOT (not absolute!), <c>./path</c> and <c>path</c> relative to the cwd.
    /// </summary>
    public static string ResolvePathPattern(string specifier, string projectRoot, string cwd)
    {
        if (specifier.StartsWith("//", StringComparison.Ordinal))
        {
            return specifier[1..];
        }

        if (specifier.StartsWith("~/", StringComparison.Ordinal))
        {
            return ToPosixPath(PosixJoin(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), specifier[2..]));
        }

        if (specifier.StartsWith('/'))
        {
            return ToPosixPath(PosixJoin(projectRoot, specifier[1..]));
        }

        if (specifier.StartsWith("./", StringComparison.Ordinal))
        {
            return ToPosixPath(PosixJoin(cwd, specifier[2..]));
        }

        return ToPosixPath(PosixJoin(cwd, specifier));
    }

    /// <summary>
    /// Matches a file path against a gitignore-style pattern (<c>matchesPathPattern</c>). In <see cref="PathMatchMode.Canonical"/> both the lexical
    /// path and its canonical destination (realpath of the nearest existing ancestor, so symlinks and <c>..</c> after a link are resolved, and a new
    /// file is judged by where it would land) are tested against both the pattern and its canonical form. In <see cref="PathMatchMode.Lexical"/> a
    /// path with a <c>..</c> segment never matches: an allow rule must not be satisfiable by a path it cannot prove stays inside.
    /// </summary>
    public static bool MatchesPathPattern(string specifier, string filePath, string projectRoot, string cwd, PathMatchMode matchMode = PathMatchMode.Lexical)
    {
        var resolvedPattern = ResolvePathPattern(specifier, projectRoot, cwd);
        IReadOnlyList<string> patterns = matchMode == PathMatchMode.Canonical ? GetCanonicalPatternCandidates(resolvedPattern) : [resolvedPattern];
        IReadOnlyList<string> paths = matchMode == PathMatchMode.Canonical
            ? GetCanonicalPathMatchCandidates(filePath, cwd)
            : (HasParentSegment(filePath) ? [] : [ToPosixPath(filePath)]);

        // A restrictive rule must also fire on `.ENV` when the file system folds case (macOS and Windows by default: `cat .ENV` opens `.env`), and on a
        // differently normalised spelling of a non-ASCII name; an allow rule (lexical) stays exact, so it can only ever be narrower than the file system.
        var foldCase = matchMode == PathMatchMode.Canonical && CaseInsensitiveFileSystem;
        foreach (var candidate in paths)
        {
            foreach (var pattern in patterns)
            {
                if (foldCase
                    ? FoldedMatch(pattern, candidate, NormalizationAvailable)
                    : GlobMatcher.IsMatch(pattern, candidate))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Whether the platform's default file system folds case (macOS, Windows). A case-sensitive volume on such a platform is over-matched, the safe direction.</summary>
    internal static bool CaseInsensitiveFileSystem { get; set; } = OperatingSystem.IsMacOS() || OperatingSystem.IsWindows();

    /// <summary>
    /// Whether this process can normalise Unicode text. It cannot with <c>DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1</c> (or no ICU): <c>Normalize</c> then
    /// returns its input unchanged and <c>IsNormalized</c> says yes to everything, silently, so the probe asks for a real composition (DEV-C86, tester
    /// finding V-05).
    /// </summary>
    internal static bool NormalizationAvailable { get; } = ProbeNormalization();

    private static bool ProbeNormalization()
    {
        try
        {
            return ("e" + (char)0x0301).Normalize(NormalizationForm.FormC) == ((char)0x00E9).ToString();
        }
        catch (Exception e) when (e is ArgumentException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Glob match of a restrictive rule on a file system that folds case (and, on macOS, treats NFC and NFD spellings of a name as the same file): both
    /// sides are put in NFC and compared case-insensitively. When normalisation is not available (<paramref name="normalizationAvailable"/> false), or a
    /// side is not valid Unicode (a lone surrogate), the match FAILS CLOSED: every run of non-ASCII text on both sides is reduced to one placeholder
    /// (<see cref="RelaxNonAscii"/>), so a differently normalised spelling still hits the rule. That over-matches (two different non-ASCII names with the
    /// same ASCII skeleton are alike), which is the safe direction for a deny or ask rule; ASCII-only paths are compared exactly as before.
    /// </summary>
    internal static bool FoldedMatch(string pattern, string candidate, bool normalizationAvailable)
    {
        if (!Ascii.IsValid(pattern) || !Ascii.IsValid(candidate))
        {
            if (normalizationAvailable)
            {
                try
                {
                    return GlobMatcher.IsMatch(NormalizeForFolding(pattern), NormalizeForFolding(candidate), ignoreCase: true);
                }
                catch (ArgumentException)
                {
                    // not valid Unicode (a lone surrogate cannot be normalised): fall through to the conservative comparison
                }
            }

            return GlobMatcher.IsMatch(RelaxNonAscii(pattern), RelaxNonAscii(candidate), ignoreCase: true);
        }

        return GlobMatcher.IsMatch(pattern, candidate, ignoreCase: true);
    }

    private static string NormalizeForFolding(string value) => value.IsNormalized(NormalizationForm.FormC) ? value : value.Normalize(NormalizationForm.FormC);

    /// <summary>
    /// Normalisation-free skeleton of a name: every maximal run of non-ASCII characters becomes one private-use placeholder, and an ASCII letter (or
    /// <c>=</c>, <c>&lt;</c>, <c>&gt;</c>, the bases that compose with a combining mark) directly followed by a combining mark is absorbed into the run, so
    /// <c>e</c> + U+0301 (NFD) and U+00E9 (NFC) give the same skeleton. ASCII-only text is returned as is.
    /// </summary>
    internal static string RelaxNonAscii(string value)
    {
        if (Ascii.IsValid(value))
        {
            return value;
        }

        const char placeholder = (char)0xE000;
        var result = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c < 0x80)
            {
                result.Append(c);
                continue;
            }

            var isMark = char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.NonSpacingMark
                or System.Globalization.UnicodeCategory.SpacingCombiningMark
                or System.Globalization.UnicodeCategory.EnclosingMark;
            if (isMark && result.Length > 0 && result[^1] is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '=' or '<' or '>')
            {
                result.Length--; // the base character of this combining mark belongs to the same run
            }

            if (result.Length == 0 || result[^1] != placeholder)
            {
                result.Append(placeholder);
            }
        }

        return result.ToString();
    }

    private static bool HasParentSegment(string path) => path.Split('/', '\\').Contains("..");

    private static List<string> GetCanonicalPatternCandidates(string resolvedPattern)
    {
        var candidates = new List<string> { resolvedPattern };
        var scanBase = GlobMatcher.ScanBase(resolvedPattern);
        if (scanBase.Length > 0 && TryRealpath(scanBase) is { } canonicalBase)
        {
            var candidate = ToPosixPath(canonicalBase) + resolvedPattern[scanBase.Length..];
            if (candidate != resolvedPattern)
            {
                candidates.Add(candidate);
            }
        }

        return candidates;
    }

    private static List<string> GetCanonicalPathMatchCandidates(string filePath, string cwd)
    {
        var candidates = new List<string> { ToPosixPath(filePath) };
        // `..` is preserved until the realpath walk resolves symlinks on disk (POSIX follows the link first)
        var absolute = Path.IsPathRooted(filePath) ? filePath : cwd + (cwd.EndsWith('/') ? string.Empty : "/") + filePath;
        if (TryRealpath(absolute) is { } canonical)
        {
            var posix = ToPosixPath(canonical);
            if (posix != candidates[0])
            {
                candidates.Add(posix);
            }
        }

        return candidates;
    }

    private static string? TryRealpath(string path)
    {
        try
        {
            return PathUtils.RealpathNearestExisting(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null; // not resolvable: fall back to the lexical form only
        }
    }

    // ---- the unified matcher ---------------------------------------------------------------------------------------

    /// <summary>
    /// Whether <paramref name="rule"/> matches one invocation (<c>matchesRule</c>): an invalid rule never matches; the tool name must match (with
    /// meta-categories); without a specifier and parameter matchers every invocation matches; otherwise the specifier is matched by kind
    /// (<c>command</c> glob, <c>path</c> pattern, <c>literal</c> equality) and all <c>key:value</c> matchers must hold. A specifier of a kind whose input
    /// is absent (a command rule without a command, a path rule without a path) does not match.
    /// </summary>
    public static bool MatchesRule(
        PermissionRule rule,
        string toolName,
        string? command = null,
        string? filePath = null,
        PathMatchContext? pathContext = null,
        string? specifier = null,
        JsonObject? toolParams = null,
        IReadOnlyList<string>? toolAliases = null,
        PathMatchMode pathMatchMode = PathMatchMode.Lexical)
    {
        _ = toolAliases; // TODO(port): S-50 MCP rule matching by tool aliases — skipped because Phase 1 has no MCP tools
        var canonicalCtxToolName = ResolveToolName(toolName);
        if (rule.Invalid)
        {
            return false;
        }

        if (rule.ToolName.StartsWith("mcp__", StringComparison.Ordinal) || canonicalCtxToolName.StartsWith("mcp__", StringComparison.Ordinal))
        {
            // MCP names encode server + tool: exact name only (wildcards and legacy spellings are S-50); a specifier is not supported
            if (rule.ToolName != canonicalCtxToolName || !string.IsNullOrEmpty(rule.Specifier))
            {
                return false;
            }

            return rule.ToolParamMatchers is not { Count: > 0 } || EvaluateParamMatchers(rule.ToolParamMatchers, toolParams, rule.Raw);
        }

        if (!ToolMatchesRuleToolName(rule.ToolName, canonicalCtxToolName))
        {
            return false;
        }

        var hasMatchers = rule.ToolParamMatchers is { Count: > 0 };
        if (string.IsNullOrEmpty(rule.Specifier) && !hasMatchers)
        {
            return true;
        }

        if (!string.IsNullOrEmpty(rule.Specifier))
        {
            var kind = rule.SpecifierKind ?? GetSpecifierKind(rule.ToolName);
            bool specifierMatched;
            switch (kind)
            {
                case SpecifierKind.Command:
                    if (command is null)
                    {
                        return false;
                    }

                    specifierMatched = MatchesCommandPattern(rule.Specifier, command);
                    break;
                case SpecifierKind.Path:
                    if (filePath is null)
                    {
                        return false;
                    }

                    var context = pathContext ?? new PathMatchContext(Directory.GetCurrentDirectory(), Directory.GetCurrentDirectory());
                    specifierMatched = MatchesPathPattern(rule.Specifier, filePath, context.ProjectRoot, context.Cwd, pathMatchMode);
                    break;
                case SpecifierKind.Domain:
                    // TODO(port): S-50 domain rules (WebFetch) — skipped because there is no web tool and no domain in the context
                    return false;
                default:
                    var value = command ?? specifier;
                    specifierMatched = value is not null && value == rule.Specifier;
                    break;
            }

            if (!specifierMatched)
            {
                return false;
            }
        }

        return !hasMatchers || EvaluateParamMatchers(rule.ToolParamMatchers!, toolParams, rule.Raw);
    }
}
