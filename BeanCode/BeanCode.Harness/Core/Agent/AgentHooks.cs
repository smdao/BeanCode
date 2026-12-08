using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
using System.Text.Json.Nodes;

namespace BeanCode.Sdk;

/// <summary>What a hook callback receives. <see cref="HookEventName"/> says which event it is for.</summary>
/// <param name="SessionId">The conversation, see <see cref="AgentClient.SessionId"/>.</param>
/// <param name="Cwd">The folder the file tools work in.</param>
public abstract record HookInput(string SessionId, string Cwd)
{
	public abstract string HookEventName { get; }
}

/// <summary>A tool is about to run (after the model asked for it, before the permission check).</summary>
/// <param name="ToolName">For example <c>Write</c> or <c>mcp__files__list</c>.</param>
/// <param name="ToolInput">The arguments the model gave, as a JSON object. Return <see cref="HookOutput.UpdatedInput"/> to change them.</param>
public sealed record PreToolUseInput(string SessionId, string Cwd, string ToolName, JsonObject ToolInput) : HookInput(SessionId, Cwd)
{
	public override string HookEventName => "PreToolUse";
}

/// <summary>A tool finished without an error.</summary>
/// <param name="ToolResponse">What the tool returned to the model.</param>
public sealed record PostToolUseInput(string SessionId, string Cwd, string ToolName, JsonObject ToolInput, string ToolResponse) : HookInput(SessionId, Cwd)
{
	public override string HookEventName => "PostToolUse";
}

/// <summary>A tool failed, or the user or a hook refused it.</summary>
public sealed record PostToolUseFailureInput(string SessionId, string Cwd, string ToolName, JsonObject ToolInput, string Error) : HookInput(SessionId, Cwd)
{
	public override string HookEventName => "PostToolUseFailure";
}

/// <summary>A prompt was sent, before the model sees it.</summary>
public sealed record UserPromptSubmitInput(string SessionId, string Cwd, string Prompt) : HookInput(SessionId, Cwd)
{
	public override string HookEventName => "UserPromptSubmit";
}

/// <summary>A helper agent started with Agent begins its work.</summary>
/// <param name="AgentId">The helper's id, for example <c>agent-1</c>.</param>
/// <param name="AgentType">The subagent type, for example <c>Explore</c>.</param>
public sealed record SubagentStartInput(string SessionId, string Cwd, string AgentId, string AgentType) : HookInput(SessionId, Cwd)
{
	public override string HookEventName => "SubagentStart";
}

/// <summary>A helper agent finished and has its final summary.</summary>
/// <param name="Summary">The summary the helper returns to the main conversation.</param>
public sealed record SubagentStopInput(string SessionId, string Cwd, string AgentId, string AgentType, string Summary) : HookInput(SessionId, Cwd)
{
	public override string HookEventName => "SubagentStop";
}

/// <summary>A conversation starts: before its first prompt is sent to the model. Text the hook adds goes to the model with that prompt.</summary>
/// <param name="Source">Why: <c>startup</c> (a new client), <c>resume</c> (a saved conversation), <c>clear</c> (after <see cref="AgentClient.Reset"/>) or <c>compact</c> (after a compaction). Matchers select it.</param>
public sealed record SessionStartInput(string SessionId, string Cwd, string Source) : HookInput(SessionId, Cwd)
{
	public override string HookEventName => "SessionStart";
}

/// <summary>The model finished its answer. A hook that denies (with a reason) makes it go on: the reason is sent to it as the next message.</summary>
/// <param name="StopHookActive">True when the model is already going on because of a Stop hook, so a hook can avoid making it go on for ever.</param>
public sealed record StopInput(string SessionId, string Cwd, bool StopHookActive) : HookInput(SessionId, Cwd)
{
	public override string HookEventName => "Stop";
}

/// <summary>What a hook decides about a tool call.</summary>
public enum HookPermission
{
	/// <summary>Run the tool without asking the user.</summary>
	Allow,

	/// <summary>Do not run the tool; the model is told the reason.</summary>
	Deny,

	/// <summary>Ask the user, even if the permission mode would let the tool run.</summary>
	Ask,
}

/// <summary>
/// What a hook returns, like the <c>hookSpecificOutput</c> of a hook in the Claude Agent SDK. The default value changes
/// nothing. Use <see cref="Allow"/>, <see cref="Deny"/> or <see cref="Ask"/> to decide a tool call.
/// </summary>
public sealed record HookOutput
{
	/// <summary>Nothing to change.</summary>
	public static HookOutput Proceed { get; } = new();

	public static HookOutput Allow(string? reason = null) => new() { PermissionDecision = HookPermission.Allow, PermissionDecisionReason = reason };

	public static HookOutput Deny(string reason) => new() { PermissionDecision = HookPermission.Deny, PermissionDecisionReason = reason };

	public static HookOutput Ask(string? reason = null) => new() { PermissionDecision = HookPermission.Ask, PermissionDecisionReason = reason };

	/// <summary>Run the tool with different arguments (PreToolUse only).</summary>
	public static HookOutput WithInput(JsonObject updatedInput) => new() { UpdatedInput = updatedInput };

	/// <summary>PreToolUse: decide the call. UserPromptSubmit: <see cref="HookPermission.Deny"/> refuses the prompt.</summary>
	public HookPermission? PermissionDecision { get; init; }

	/// <summary>Shown to the model when the call is denied, and to the user's dialog when it is asked.</summary>
	public string? PermissionDecisionReason { get; init; }

	/// <summary>PreToolUse: the arguments to run the tool with instead of the model's.</summary>
	public JsonObject? UpdatedInput { get; init; }

	/// <summary>Text added to what the model sees: after the tool result (PostToolUse) or after the prompt (UserPromptSubmit).</summary>
	public string? AdditionalContext { get; init; }

	/// <summary>False stops the whole query.</summary>
	public bool Continue { get; init; } = true;

	/// <summary>Why the query was stopped when <see cref="Continue"/> is false.</summary>
	public string? StopReason { get; init; }
}

/// <summary>A hook callback. <paramref name="toolUseId"/> is the tool call (null for UserPromptSubmit).</summary>
public delegate Task<HookOutput> HookCallback<in TInput>(TInput input, string? toolUseId, CancellationToken cancellationToken) where TInput : HookInput;

/// <summary>
/// Callbacks for one event, for the tools a <paramref name="Matcher"/> selects, like <c>HookMatcher</c> in the Claude Agent SDK.
/// The matcher is a regular expression over the whole tool name (<c>Write|Edit</c>, <c>mcp__files__.*</c>); null selects every tool.
/// Callbacks run in order: a deny ends the chain, changed input is passed on to the next.
/// </summary>
public sealed record HookMatcher<TInput>(string? Matcher, IReadOnlyList<HookCallback<TInput>> Hooks, TimeSpan? Timeout = null) where TInput : HookInput
{
	public HookMatcher(string? matcher, HookCallback<TInput> hook) : this(matcher, [hook])
	{
	}

	public HookMatcher(HookCallback<TInput> hook) : this(null, [hook])
	{
	}
}

/// <summary>
/// Code that runs at fixed points of a query, like <c>hooks</c> in the Claude Agent SDK. Use them to log, to check, to change
/// or to block what the agent does without changing the agent itself.
/// </summary>
/// <example>
/// <code>
/// Hooks = new AgentHooks
/// {
///     PreToolUse = [new HookMatcher&lt;PreToolUseInput&gt;("Write|Edit", (input, id, ct) =>
///         Task.FromResult(input.ToolInput["file_path"]?.ToString()?.EndsWith(".env") == true ? HookOutput.Deny("No secrets.") : HookOutput.Proceed))],
/// }
/// </code>
/// </example>
public sealed class AgentHooks
{
	/// <summary>Before each tool runs, built-in and your own.</summary>
	public IReadOnlyList<HookMatcher<PreToolUseInput>>? PreToolUse { get; init; }

	/// <summary>After a tool ran without an error.</summary>
	public IReadOnlyList<HookMatcher<PostToolUseInput>>? PostToolUse { get; init; }

	/// <summary>After a tool failed or was refused.</summary>
	public IReadOnlyList<HookMatcher<PostToolUseFailureInput>>? PostToolUseFailure { get; init; }

	/// <summary>When a prompt is sent, before the model sees it. Matchers are ignored.</summary>
	public IReadOnlyList<HookMatcher<UserPromptSubmitInput>>? UserPromptSubmit { get; init; }

	/// <summary>When a helper agent starts. Matchers are ignored.</summary>
	public IReadOnlyList<HookMatcher<SubagentStartInput>>? SubagentStart { get; init; }

	/// <summary>When a helper agent finished, with its summary. Matchers are ignored.</summary>
	public IReadOnlyList<HookMatcher<SubagentStopInput>>? SubagentStop { get; init; }

	/// <summary>Before the first prompt of a conversation. Matchers select the source (<c>startup</c>, <c>resume</c>, <c>clear</c>, <c>compact</c>).</summary>
	public IReadOnlyList<HookMatcher<SessionStartInput>>? SessionStart { get; init; }

	/// <summary>When the model finished its answer; a deny with a reason makes it go on. Matchers are ignored.</summary>
	public IReadOnlyList<HookMatcher<StopInput>>? Stop { get; init; }

	/// <summary>The hooks of both, <paramref name="first"/>'s first in each event; null when both are null.</summary>
	internal static AgentHooks? Merge(AgentHooks? first, AgentHooks? second)
	{
		if (first is null || second is null)
			return first ?? second;
		static IReadOnlyList<T>? Join<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b) => a is null ? b : b is null ? a : [.. a, .. b];
		return new AgentHooks
		{
			PreToolUse = Join(first.PreToolUse, second.PreToolUse),
			PostToolUse = Join(first.PostToolUse, second.PostToolUse),
			PostToolUseFailure = Join(first.PostToolUseFailure, second.PostToolUseFailure),
			UserPromptSubmit = Join(first.UserPromptSubmit, second.UserPromptSubmit),
			SubagentStart = Join(first.SubagentStart, second.SubagentStart),
			SubagentStop = Join(first.SubagentStop, second.SubagentStop),
			SessionStart = Join(first.SessionStart, second.SessionStart),
			Stop = Join(first.Stop, second.Stop),
		};
	}
}

/// <summary>
/// A helper agent you define, like a subagent definition in the Claude Agent SDK. The model starts it by name with
/// Agent; it works in a context of its own and returns a short summary.
/// </summary>
/// <param name="Description">When to use this helper. The model reads it to choose.</param>
/// <param name="Prompt">The helper's instructions.</param>
/// <param name="Tools">The built-in tools it may use. Null or empty: every tool the session has switched on except the ones a helper must not have: Agent, SendMessage, TodoWrite, AskUserQuestion, the main conversation's task, plan-mode and loop tools, and create_agent, create_skill, cron_create and remember (the shell only when the host turned it on).</param>
/// <param name="Model">The model it runs on, as <see cref="AgentClientOptions.ModelResolver"/> understands it; null: the session's model.</param>
/// <param name="OmitBeancodeMd">True: the helper runs without the session's instruction files (BEANCODE.md, BEANCODE.local.md, the person's own file and MEMORY.md), like <c>omitClaudeMd</c> in Claude Code, for a helper that takes all it needs from its task.</param>
public sealed record AgentDefinition(string Description, string Prompt, IReadOnlyList<string>? Tools = null, string? Model = null, bool OmitBeancodeMd = false);

/// <summary>What a tools page and /tools need to know about a built-in tool.</summary>
public sealed record ToolInfo(
	string Name,
	string Title,
	string Purpose,
	IReadOnlyList<Dependency> Dependencies,
	bool ReadOnly,
	bool RequiresApproval,
	bool Internal,
	bool WritesFiles);
