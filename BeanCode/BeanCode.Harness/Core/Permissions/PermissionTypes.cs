using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace BeanCode.Harness.Core.Permissions;

// permissions/types.ts. `PermissionDecision` lives in Core.Tools (WP1).
// TODO(port): S-50 domain rules (WebFetch), MCP identities and trust-gated rules in the matching context — skipped because Phase 1 has no web or MCP tools, so the context carries neither a domain nor an MCP identity

/// <summary>The type of a permission rule (<c>RuleType</c>).</summary>
public enum RuleType
{
    [JsonStringEnumMemberName("allow")] Allow,
    [JsonStringEnumMemberName("ask")] Ask,
    [JsonStringEnumMemberName("deny")] Deny,
}

/// <summary>The scope/source of a permission rule (<c>RuleScope</c>).</summary>
public enum RuleScope
{
    [JsonStringEnumMemberName("system")] System,
    [JsonStringEnumMemberName("user")] User,
    [JsonStringEnumMemberName("workspace")] Workspace,
    [JsonStringEnumMemberName("session")] Session,
}

/// <summary>
/// The kind of specifier a rule uses; it decides which matching algorithm applies (<c>SpecifierKind</c>): <c>command</c> (shell glob),
/// <c>path</c> (gitignore-style), <c>domain</c> (<c>domain:</c> prefix, no web tool yet) or <c>literal</c> (plain equality).
/// </summary>
public enum SpecifierKind
{
    [JsonStringEnumMemberName("command")] Command,
    [JsonStringEnumMemberName("path")] Path,
    [JsonStringEnumMemberName("domain")] Domain,
    [JsonStringEnumMemberName("literal")] Literal,
}

/// <summary>A parsed <c>key:value</c> parameter matcher of a rule such as <c>Agent(model:opus)</c>.</summary>
public sealed record ToolParamMatcher(string Key, string ValuePattern);

/// <summary>
/// A parsed permission rule: <c>Tool</c> or <c>Tool(specifier)</c> (<c>PermissionRule</c>). A malformed rule (unbalanced parentheses) has
/// <see cref="Invalid"/> set and never matches anything.
/// </summary>
public sealed record PermissionRule
{
    /// <summary>The original raw rule string, trimmed.</summary>
    public required string Raw { get; init; }

    /// <summary>The canonical tool name (an alias is resolved) or a meta-category such as <c>read_file</c> for <c>Read</c>.</summary>
    public required string ToolName { get; init; }

    /// <summary>The specifier of a fine-grained rule; for tool-parameter rules the plain (non <c>key:value</c>) part.</summary>
    public string? Specifier { get; init; }

    /// <summary>Set whenever a specifier was given (decides the matching algorithm).</summary>
    public SpecifierKind? SpecifierKind { get; init; }

    public IReadOnlyList<ToolParamMatcher>? ToolParamMatchers { get; init; }

    public bool Invalid { get; init; }

    /// <summary>
    /// True when the rule covers every invocation of its tool: no specifier and no parameter matchers, or the documented catch-all
    /// specifier <c>*</c> of a command rule.
    /// </summary>
    public bool IsMatchAll =>
        !Invalid
        && (ToolParamMatchers is not { Count: > 0 })
        && (string.IsNullOrEmpty(Specifier) || (Specifier == "*" && SpecifierKind == Permissions.SpecifierKind.Command));
}

/// <summary>A set of rules by type.</summary>
public sealed record PermissionRuleSet(
    IReadOnlyList<PermissionRule> Allow,
    IReadOnlyList<PermissionRule> Ask,
    IReadOnlyList<PermissionRule> Deny)
{
    public static PermissionRuleSet Empty { get; } = new([], [], []);
}

/// <summary>
/// Context of a permission evaluation (<c>PermissionCheckContext</c>): shell tools provide <see cref="Command"/>, file tools
/// <see cref="FilePath"/>, other tools only the name (and optionally <see cref="Specifier"/> / <see cref="ToolParams"/>).
/// </summary>
public sealed record PermissionCheckContext
{
    /// <summary>The canonical tool name being checked.</summary>
    public required string ToolName { get; init; }

    /// <summary>Historical names that may still appear in persisted rules (carried for the MCP matching of Phase 2; S-50).</summary>
    public IReadOnlyList<string>? ToolAliases { get; init; }

    public string? Command { get; init; }

    /// <summary>The effective working directory of a shell-like tool (relative path patterns resolve against it).</summary>
    public string? Cwd { get; init; }

    /// <summary>The file path being accessed; absolute for matching against path patterns.</summary>
    public string? FilePath { get; init; }

    /// <summary>A generic specifier for literal matching (skill name, subagent type, MCP server name).</summary>
    public string? Specifier { get; init; }

    /// <summary>Raw tool input parameters, used for <c>Tool(param:value)</c> rules.</summary>
    public JsonObject? ToolParams { get; init; }
}

/// <summary>A rule with its type and scope, used for listing.</summary>
public sealed record RuleWithSource(PermissionRule Rule, RuleType Type, RuleScope Scope);

/// <summary>Project root and working directory that relative path patterns resolve against (<c>PathMatchContext</c>).</summary>
public readonly record struct PathMatchContext(string ProjectRoot, string Cwd);

/// <summary>Whether a path rule is also matched against the canonical (symlink-resolved) destination.</summary>
public enum PathMatchMode
{
    /// <summary>The path as given (used for allow rules, so a symlink cannot widen what the user allowed).</summary>
    Lexical,

    /// <summary>Both the lexical path and its realpath-of-the-nearest-existing-ancestor form (deny and ask rules).</summary>
    Canonical,
}
