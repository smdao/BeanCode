using BeanCode.Harness.Core.Diagnostics;
using BeanCode.Harness.Core.Tools;

namespace BeanCode.Harness.Core.Permissions;

/// <summary>What the permission flow needs from a rule evaluator (the surface of upstream's <c>PermissionManager</c> that <c>permission-helpers.ts</c> calls).</summary>
public interface IPermissionManager
{
    /// <summary>True when at least one rule (allow, ask or deny) is relevant to <paramref name="ctx"/>: the gate that decides whether <see cref="EvaluateAsync"/> is consulted.</summary>
    bool HasRelevantRules(PermissionCheckContext ctx);

    /// <summary>The decision of the rules; for a shell command a concrete allow/ask/deny, for other tools <see cref="PermissionDecision.Default"/> when no rule matches.</summary>
    Task<PermissionDecision> EvaluateAsync(PermissionCheckContext ctx);

    /// <summary>True when an explicit <c>ask</c> rule (not the default fallback) matches: "always allow" cannot override it.</summary>
    bool HasMatchingAskRule(PermissionCheckContext ctx);

    /// <summary>The raw text of the first deny rule that matches, for the denial message.</summary>
    string? FindMatchingDenyRule(PermissionCheckContext ctx);

    /// <summary>
    /// Whether a tool is available at all: false iff a whole-tool deny rule matches (the scheduler checks it before it even looks the tool up,
    /// <c>pm.isToolEnabled</c>). The default asks <see cref="EvaluateAsync"/> about the bare tool name, which is exactly what
    /// <see cref="PermissionManager"/> does, so a scripted manager inherits the same rule.
    /// </summary>
    async Task<bool> IsToolEnabledAsync(string toolName, IReadOnlyList<string>? toolAliases = null) =>
        await EvaluateAsync(new PermissionCheckContext { ToolName = RuleParser.ResolveToolName(toolName), ToolAliases = toolAliases }).ConfigureAwait(false) != PermissionDecision.Deny;
}

/// <summary>
/// The configuration of a <see cref="PermissionManager"/> (upstream's <c>PermissionManagerConfig</c>): the rule lists (already merged by the host) and
/// the roots relative path patterns resolve against.
/// </summary>
public interface IPermissionManagerConfig
{
    IReadOnlyList<string>? PermissionsAllow { get; }

    IReadOnlyList<string>? PermissionsAsk { get; }

    IReadOnlyList<string>? PermissionsDeny { get; }

    /// <summary>The project root that <c>/path</c> specifiers resolve against.</summary>
    string? ProjectRoot { get; }

    /// <summary>The default working directory for relative patterns and for classifying shell commands.</summary>
    string? Cwd { get; }

    /// <summary>The workspace used to classify shell commands as read-only. When absent nothing is classified read-only (everything not matched by an allow rule asks).</summary>
    WorkspaceContext? Workspace { get; }

    /// <summary>Tells the operator that a malformed rule was dropped (a deny rule that protects nothing is the dangerous direction). Default: nothing.</summary>
    void WarnMalformedRule(string message)
    {
    }
}

/// <summary>A plain <see cref="IPermissionManagerConfig"/>.</summary>
public sealed class PermissionManagerConfig : IPermissionManagerConfig
{
    public IReadOnlyList<string>? PermissionsAllow { get; init; }

    public IReadOnlyList<string>? PermissionsAsk { get; init; }

    public IReadOnlyList<string>? PermissionsDeny { get; init; }

    public string? ProjectRoot { get; init; }

    public string? Cwd { get; init; }

    public WorkspaceContext? Workspace { get; init; }

    public Action<string>? Warn { get; init; }

    void IPermissionManagerConfig.WarnMalformedRule(string message) => Warn?.Invoke(message);
}

// TODO(port): S-50 AUTO-mode rule stripping, coreTools/eager allow-lists, trust-gated session rules, MCP matching and the general shell virtual-operation analysis — skipped because Phase 1 has no AUTO classifier (plan A-09), no registration tiers and no MCP; only the file operations of redirections and of the read-only allowlist are attributed (DEV-C45)
// TODO(port): S-92 listRules, removePersistentRule, clearSessionAllowRules and the tool registration status beyond "whole-tool deny" — skipped because Phase 1 persists no rules (plan A-11) and has no deferred/eager tool registration
// TODO(port): S-93 normalizeMonitorCommand / normalizePermissionContext for the monitor tool — skipped because the monitor tool is not ported (S-37); only the Bash-rule coverage of monitor is

/// <summary>
/// Evaluates tool invocations against allow / ask / deny rules (<c>permissions/permission-manager.ts</c>). Priority: <b>deny (3) &gt; ask (2) &gt; default (1) &gt;
/// allow (0)</b>; within a type session rules come before persistent ones. A deny or ask rule is matched in <see cref="PathMatchMode.Canonical"/> mode (a
/// symlink cannot escape it), an allow rule lexically (a symlink cannot widen it). Thread-safe: the session rules are guarded by a lock and evaluation works
/// on a snapshot (trap T-03).
/// </summary>
/// <remarks>
/// Shell commands (plan A-08): deny and ask rules are tested against every candidate of <see cref="ShellLite.GetRuleMatchCandidates(string)"/>; allow rules only
/// count for a fully parsed command, need EVERY segment to match (or to be on the read-only allowlist), never match a segment with a leading
/// <c>VAR=value</c> assignment or a redirection that is not contained in the workspace, and are bypassed only by a tool-wide allow rule (<c>Bash</c>,
/// <c>Bash(*)</c>) — the user's explicit "everything" for commands that were understood. A command that could not be fully inspected (unparseable, substitution,
/// capped rule views) is never allowed by anything. The hard L3 deny of the shell tool
/// (substitution, redirections outside the workspace) is applied BEFORE this class by the permission flow (<see cref="PermissionFlow"/>) and cannot be lifted
/// by a rule. The constructor parses the rules (upstream's separate <c>initialize()</c> could be forgotten, which would silently drop every deny rule).
/// </remarks>
public sealed class PermissionManager : IPermissionManager
{
    private static readonly DebugLogger Logger = DebugLogger.Create("PERMISSIONS");

    private readonly IPermissionManagerConfig _config;
    private readonly PermissionRule[] _persistentAllow;
    private readonly PermissionRule[] _persistentAsk;
    private readonly PermissionRule[] _persistentDeny;
    private readonly Lock _gate = new();
    private readonly List<PermissionRule> _sessionAllow = [];
    private readonly List<PermissionRule> _sessionAsk = [];
    private readonly List<PermissionRule> _sessionDeny = [];
    private readonly Lazy<WorkspaceContext> _fallbackWorkspace;

    public PermissionManager(IPermissionManagerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;
        _persistentAllow = ParseConfigured(config.PermissionsAllow, "allow");
        _persistentAsk = ParseConfigured(config.PermissionsAsk, "ask");
        _persistentDeny = ParseConfigured(config.PermissionsDeny, "deny");
        _fallbackWorkspace = new Lazy<WorkspaceContext>(() => new WorkspaceContext(config.ProjectRoot ?? config.Cwd ?? Directory.GetCurrentDirectory()));
    }

    // ---- rule management --------------------------------------------------------------------------------------------

    private PermissionRule[] ParseConfigured(IReadOnlyList<string>? raws, string kind)
    {
        var rules = new List<PermissionRule>();
        foreach (var rule in RuleParser.ParseRules(raws ?? []))
        {
            if (rule.Invalid)
            {
                WarnDropped(rule.Raw, kind);
            }
            else
            {
                rules.Add(rule);
            }
        }

        return [.. rules];
    }

    private void WarnDropped(string raw, string kind) => _config.WarnMalformedRule(
        $"[permissions] ignoring malformed {kind} rule (unbalanced parentheses): {raw} — it matches nothing, so it protects nothing. Balance the parentheses to make it take effect.");

    /// <summary>Adds an in-memory allow rule (deduplicated on the raw string); a malformed rule is ignored.</summary>
    public void AddSessionAllowRule(string raw) => AddSessionRule(raw, "allow", _sessionAllow, deduplicate: true);

    /// <summary>Adds an in-memory deny rule; a malformed rule is ignored (and reported).</summary>
    public void AddSessionDenyRule(string raw) => AddSessionRule(raw, "deny", _sessionDeny, deduplicate: false);

    /// <summary>Adds an in-memory ask rule; a malformed rule is ignored (and reported).</summary>
    public void AddSessionAskRule(string raw) => AddSessionRule(raw, "ask", _sessionAsk, deduplicate: false);

    private void AddSessionRule(string raw, string kind, List<PermissionRule> target, bool deduplicate)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        var rule = RuleParser.ParseRule(raw);
        if (rule.Invalid)
        {
            Logger.Warn($"Ignoring malformed {kind} rule (unbalanced parentheses): {rule.Raw}");
            WarnDropped(rule.Raw, kind);
            return;
        }

        lock (_gate)
        {
            if (deduplicate && target.Any(r => r.Raw == rule.Raw))
            {
                return;
            }

            target.Add(rule);
        }
    }

    private sealed record Rules(PermissionRule[] Allow, PermissionRule[] Ask, PermissionRule[] Deny);

    /// <summary>The rules in force right now: session rules first, then persistent ones, per type.</summary>
    private Rules Snapshot()
    {
        lock (_gate)
        {
            return new Rules(
                [.. _sessionAllow, .. _persistentAllow],
                [.. _sessionAsk, .. _persistentAsk],
                [.. _sessionDeny, .. _persistentDeny]);
        }
    }

    // ---- evaluation -------------------------------------------------------------------------------------------------

    /// <inheritdoc />
    public Task<PermissionDecision> EvaluateAsync(PermissionCheckContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        return Task.FromResult(Evaluate(ctx));
    }

    private PermissionDecision Evaluate(PermissionCheckContext ctx)
    {
        var rules = Snapshot();
        return IsShell(ctx) ? EvaluateShell(ctx, rules) : EvaluateSingle(ctx, rules);
    }

    private static bool IsShell(PermissionCheckContext ctx) => ctx.Command is not null && RuleParser.ShellToolNames.Contains(RuleParser.ResolveToolName(ctx.ToolName));

    private PathMatchContext? PathContext(PermissionCheckContext ctx) =>
        _config.ProjectRoot is { } root && (ctx.Cwd ?? _config.Cwd) is { } cwd ? new PathMatchContext(root, cwd) : null;

    private string ResolveCwd(PermissionCheckContext ctx) => Path.GetFullPath(ctx.Cwd ?? _config.Cwd ?? _config.ProjectRoot ?? Directory.GetCurrentDirectory());

    private WorkspaceContext Workspace => _config.Workspace ?? _fallbackWorkspace.Value;

    private bool Matches(PermissionRule rule, PermissionCheckContext ctx, string? command, PathMatchMode mode) =>
        RuleParser.MatchesRule(rule, ctx.ToolName, command, ctx.FilePath, PathContext(ctx), ctx.Specifier, ctx.ToolParams, ctx.ToolAliases, mode);

    /// <summary>The cascade deny → ask → allow → default for one context (<c>evaluateSingle</c>, without the virtual shell operations).</summary>
    private PermissionDecision EvaluateSingle(PermissionCheckContext ctx, Rules rules)
    {
        // Restrictive rules follow canonical destinations; allow rules stay lexical so a symlink cannot widen what the user explicitly allowed.
        if (rules.Deny.Any(rule => Matches(rule, ctx, ctx.Command, PathMatchMode.Canonical)))
        {
            return PermissionDecision.Deny;
        }

        if (rules.Ask.Any(rule => Matches(rule, ctx, ctx.Command, PathMatchMode.Canonical)))
        {
            return PermissionDecision.Ask;
        }

        return rules.Allow.Any(rule => Matches(rule, ctx, ctx.Command, PathMatchMode.Lexical)) ? PermissionDecision.Allow : PermissionDecision.Default;
    }

    // ---- shell commands ---------------------------------------------------------------------------------------------

    /// <summary>Decision of the rules of the file tools for one virtual operation of a shell command; <c>deny</c> and <c>ask</c> only, the rest is <c>default</c>.</summary>
    private PermissionDecision EvaluateVirtualOperation(ShellFileOperation operation, string cwd, Rules rules)
    {
        var ctx = new PermissionCheckContext { ToolName = operation.VirtualTool, FilePath = operation.FilePath, Cwd = cwd };
        var decision = EvaluateSingle(ctx, rules);
        return decision is PermissionDecision.Deny or PermissionDecision.Ask ? decision : PermissionDecision.Default;
    }

    private PermissionDecision EvaluateShell(PermissionCheckContext ctx, Rules rules)
    {
        var command = ctx.Command!;
        var cwd = ResolveCwd(ctx);
        var candidates = ShellLite.GetRuleMatchCandidates(command, out var complete);
        var parse = ShellLite.Parse(command);

        // 1. deny wins over everything (a tool-wide deny rule matches every candidate)
        foreach (var rule in rules.Deny)
        {
            if (RuleMatchesAnyCandidate(rule, ctx, candidates, command, PathMatchMode.Canonical))
            {
                return PermissionDecision.Deny;
            }
        }

        var operations = ShellLite.GetFileOperations(command, cwd);
        var askFromOperations = false;
        foreach (var operation in operations)
        {
            switch (EvaluateVirtualOperation(operation, cwd, rules))
            {
                case PermissionDecision.Deny:
                    return PermissionDecision.Deny;
                case PermissionDecision.Ask:
                    askFromOperations = true;
                    break;
            }
        }

        // 2. ask rules (and a command that could not be inspected completely, and a Read/Edit ask rule on a file it touches)
        if (askFromOperations || !complete || rules.Ask.Any(rule => RuleMatchesAnyCandidate(rule, ctx, candidates, command, PathMatchMode.Canonical)))
        {
            return PermissionDecision.Ask;
        }

        var matchAllAllow = rules.Allow.Any(rule => rule.IsMatchAll && Matches(rule, ctx, command, PathMatchMode.Lexical));

        // 3. a command with substitution, or one the tokenizer did not read with certainty, is never allowed — not by a rule, not even by a tool-wide grant: the
        //    Read/Edit deny rules can only be attributed to a command that was understood (the shell tool's L3 policy already denies substitution outright)
        if (!parse.Parsed || parse.SawSubstitution)
        {
            return PermissionDecision.Ask;
        }

        // The same for a substitution marker the tokenizer reads as inert text (inside single quotes): an allow rule never covers it (fix round 4, DEV-C100): some shells
        // expand a quoted word a second time (`>&'$(cmd)'` on macOS bash 3.2), so `Bash(echo *)` must not run `echo hi >& '$(touch x)'` unasked. It asks; YOLO runs it.
        if (ShellLite.ContainsSubstitutionMarker(command))
        {
            return PermissionDecision.Ask;
        }

        if (parse.Segments.Count == 0)
        {
            return PermissionDecision.Ask; // an empty command runs nothing; it is not something to wave through
        }

        // 4. every segment needs an allow rule or the read-only allowlist; the most restrictive segment wins
        var changesDirectory = parse.Segments.Any(static s => s.CommandWord?.Value is "cd" or "pushd");
        foreach (var segment in parse.Segments)
        {
            if (matchAllAllow)
            {
                continue;
            }

            if (SegmentAllowedByRule(segment, ctx, rules, cwd))
            {
                continue;
            }

            // a directory change moves what the later read-only commands read: judge the whole command
            var classified = changesDirectory ? command : segment.Text;
            if (segment.Terminator == "&" || ShellLite.ClassifyReadOnly(classified, cwd, Workspace) != ShellReadOnlyVerdict.ReadOnly)
            {
                return PermissionDecision.Ask;
            }
        }

        return PermissionDecision.Allow;
    }

    private bool RuleMatchesAnyCandidate(PermissionRule rule, PermissionCheckContext ctx, IReadOnlyList<string> candidates, string command, PathMatchMode mode)
    {
        if (candidates.Count == 0)
        {
            return Matches(rule, ctx, command, mode);
        }

        foreach (var candidate in candidates)
        {
            if (Matches(rule, ctx, candidate, mode))
            {
                return true;
            }
        }

        return false;
    }

    private bool SegmentAllowedByRule(ShellSegment segment, PermissionCheckContext ctx, Rules rules, string cwd)
    {
        if (segment.HasLeadingAssignment || segment.Words.Count == 0 || !RedirectionsContained(segment, cwd))
        {
            return false;
        }

        // the arguments of a wrapper (`bash -c $CMD`, `env $X`, `xargs $Y`) are a command that cannot be inspected: no wildcard rule covers it
        if (segment.Words.Any(static w => !w.Literal) && ShellLite.IsWrapperCommand(segment.Words[0].Value))
        {
            return false;
        }

        return rules.Allow.Any(rule => !rule.IsMatchAll && Matches(rule, ctx, segment.Text, PathMatchMode.Lexical));
    }

    /// <summary>An allow rule covers a redirection only when it is harmless or writes/reads a literal path that stays inside the workspace.</summary>
    private bool RedirectionsContained(ShellSegment segment, string cwd)
    {
        foreach (var redirection in segment.Redirections)
        {
            if (redirection.IsHarmless)
            {
                continue;
            }

            if (!redirection.TargetIsFilePath || redirection.Target is not { Literal: true } target)
            {
                return false;
            }

            var resolved = Path.IsPathRooted(target.Value) ? target.Value : Path.Combine(cwd, target.Value);
            if (!Workspace.IsPathWithinWorkspace(resolved))
            {
                return false;
            }
        }

        return true;
    }

    // ---- relevance, ask rules, deny citation -------------------------------------------------------------------------

    /// <inheritdoc />
    public bool HasRelevantRules(PermissionCheckContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var rules = Snapshot();
        if (!IsShell(ctx))
        {
            return rules.Ask.Any(r => Matches(r, ctx, ctx.Command, PathMatchMode.Canonical))
                || rules.Deny.Any(r => Matches(r, ctx, ctx.Command, PathMatchMode.Canonical))
                || rules.Allow.Any(r => Matches(r, ctx, ctx.Command, PathMatchMode.Lexical));
        }

        var command = ctx.Command!;
        var candidates = ShellLite.GetRuleMatchCandidates(command, out var complete);
        if (!complete)
        {
            // part of the command could not be inspected: let EvaluateAsync decide (it never allows such a command)
            return true;
        }

        if (rules.Deny.Any(r => RuleMatchesAnyCandidate(r, ctx, candidates, command, PathMatchMode.Canonical))
            || rules.Ask.Any(r => RuleMatchesAnyCandidate(r, ctx, candidates, command, PathMatchMode.Canonical))
            || rules.Allow.Any(r => RuleMatchesAnyCandidate(r, ctx, candidates, command, PathMatchMode.Lexical)))
        {
            return true;
        }

        var cwd = ResolveCwd(ctx);
        return ShellLite.GetFileOperations(command, cwd).Any(op => EvaluateVirtualOperation(op, cwd, rules) != PermissionDecision.Default);
    }

    /// <inheritdoc />
    public bool HasMatchingAskRule(PermissionCheckContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var rules = Snapshot();
        if (!IsShell(ctx))
        {
            return rules.Ask.Any(r => Matches(r, ctx, ctx.Command, PathMatchMode.Canonical));
        }

        var command = ctx.Command!;
        var candidates = ShellLite.GetRuleMatchCandidates(command, out _);
        if (rules.Ask.Any(r => RuleMatchesAnyCandidate(r, ctx, candidates, command, PathMatchMode.Canonical)))
        {
            return true;
        }

        var cwd = ResolveCwd(ctx);
        return ShellLite.GetFileOperations(command, cwd).Any(op => EvaluateVirtualOperation(op, cwd, rules) == PermissionDecision.Ask);
    }

    /// <inheritdoc />
    public string? FindMatchingDenyRule(PermissionCheckContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var rules = Snapshot();
        if (!IsShell(ctx))
        {
            return rules.Deny.FirstOrDefault(r => Matches(r, ctx, ctx.Command, PathMatchMode.Canonical))?.Raw;
        }

        var command = ctx.Command!;
        var candidates = ShellLite.GetRuleMatchCandidates(command, out _);
        var cwd = ResolveCwd(ctx);
        var operations = ShellLite.GetFileOperations(command, cwd);
        foreach (var rule in rules.Deny)
        {
            if (RuleMatchesAnyCandidate(rule, ctx, candidates, command, PathMatchMode.Canonical))
            {
                return rule.Raw;
            }

            foreach (var operation in operations)
            {
                var operationCtx = new PermissionCheckContext { ToolName = operation.VirtualTool, FilePath = operation.FilePath, Cwd = cwd };
                if (Matches(rule, operationCtx, null, PathMatchMode.Canonical))
                {
                    return rule.Raw;
                }
            }
        }

        return null;
    }

    // ---- helpers for hosts ------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether a tool is available: false iff a whole-tool deny rule matches (<c>Evaluate({toolName})</c> without command or path only matches rules that have
    /// no specifier). Upstream's registration status (<c>deferred</c>, <c>coreTools</c>) is S-50.
    /// </summary>
    public async Task<bool> IsToolEnabledAsync(string toolName, IReadOnlyList<string>? toolAliases = null) =>
        await EvaluateAsync(new PermissionCheckContext { ToolName = RuleParser.ResolveToolName(toolName), ToolAliases = toolAliases }).ConfigureAwait(false) != PermissionDecision.Deny;

    /// <summary>The decision for a shell command string (<c>isCommandAllowed</c>): a concrete allow, ask or deny.</summary>
    public Task<PermissionDecision> IsCommandAllowedAsync(string command, string? cwd = null) =>
        EvaluateAsync(new PermissionCheckContext { ToolName = "run_shell_command", Command = command, Cwd = cwd });
}
