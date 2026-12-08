using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using Microsoft.Extensions.AI;
using System.Text.Json.Nodes;

namespace BeanCode.Sdk;

/// <summary>
/// One item in the stream a query produces, shaped like the messages of the Claude Agent SDK: a <see cref="SystemInitMessage"/>
/// first, then <see cref="AssistantMessage"/>s (text and tool calls) and <see cref="UserMessage"/>s (tool results), and a
/// <see cref="ResultMessage"/> last. With <see cref="AgentClientOptions.IncludePartialMessages"/> the text also arrives in
/// pieces as <see cref="StreamEvent"/>s.
/// </summary>
public abstract record AgentMessage;

// ---- content blocks ----

/// <summary>A part of an <see cref="AssistantMessage"/> or <see cref="UserMessage"/>.</summary>
public abstract record ContentBlock;

/// <summary>Text the assistant wrote.</summary>
public sealed record TextBlock(string Text) : ContentBlock;

/// <summary>What a reasoning model thought before it answered (<c>thinking</c> in the Claude Agent SDK). Comes first in an <see cref="AssistantMessage"/>.</summary>
public sealed record ThinkingBlock(string Thinking) : ContentBlock;

/// <summary>The assistant started a tool.</summary>
/// <param name="Id">Pairs the call with its <see cref="ToolResultBlock"/>.</param>
/// <param name="Name">For example <c>WebSearch</c> or <c>mcp__files__list</c>.</param>
/// <param name="Input">The arguments the model gave.</param>
public sealed record ToolUseBlock(string Id, string Name, JsonObject Input) : ContentBlock
{
	/// <summary>One line saying what the call does, for a step in a UI ("Searching the web: ...").</summary>
	public string Description { get; init; } = Name;
}

/// <summary>What a tool gave back.</summary>
/// <param name="ToolUseId">The <see cref="ToolUseBlock.Id"/> of the call.</param>
/// <param name="Content">The result, or its first 600 characters when it is long (the model received all of it, see <see cref="ResultLength"/>).</param>
/// <param name="IsError">The tool failed or was refused.</param>
public sealed record ToolResultBlock(string ToolUseId, string Content, bool IsError) : ContentBlock
{
	public string ToolName { get; init; } = "";

	public string Description { get; init; } = "";

	/// <summary>Why the tool failed, in a few words; null when it did not.</summary>
	public string? Error { get; init; }

	/// <summary>The user or a permission callback refused to let the tool run.</summary>
	public bool Declined { get; init; }

	/// <summary>Characters the model received.</summary>
	public int ResultLength { get; init; }

	public TimeSpan Duration { get; init; }
}

// ---- messages ----

/// <summary>Something the assistant said or did in one step: text, tool calls, or both.</summary>
/// <param name="Model">The model that wrote it, when the chat client says.</param>
public sealed record AssistantMessage(IReadOnlyList<ContentBlock> Content, string? Model = null) : AgentMessage
{
	/// <summary>All the text blocks joined (the answer, without the thinking).</summary>
	public string Text => string.Concat(Content.OfType<TextBlock>().Select(b => b.Text));

	/// <summary>What the model thought before this step, or an empty string.</summary>
	public string Thinking => string.Concat(Content.OfType<ThinkingBlock>().Select(b => b.Thinking));

	public IEnumerable<ToolUseBlock> ToolUses => Content.OfType<ToolUseBlock>();
}

/// <summary>Results of the tools the assistant started, handed back to the model.</summary>
public sealed record UserMessage(IReadOnlyList<ContentBlock> Content) : AgentMessage
{
	public IEnumerable<ToolResultBlock> ToolResults => Content.OfType<ToolResultBlock>();
}

/// <summary>
/// A piece of the assistant's text as it is written. Only sent when <see cref="AgentClientOptions.IncludePartialMessages"/> is on.
/// <paramref name="IsThinking"/> is true for the model's thinking instead of its answer.
/// </summary>
public sealed record StreamEvent(string Text, bool IsThinking = false) : AgentMessage;

/// <summary>A tool reported what it is doing. <paramref name="WaitingForUser"/> is true while it waits for an answer or an approval.</summary>
public sealed record ToolProgressMessage(string ToolUseId, string ToolName, string Message, bool WaitingForUser, double ElapsedSeconds) : AgentMessage;

/// <summary>Information from the agent itself, not from the model. <see cref="Subtype"/> says which: init, plan, tools, compact_boundary, answer_reset, model_call, model_switched.</summary>
public record SystemMessage(string Subtype) : AgentMessage;

/// <summary>The first message of a query: what this conversation can do.</summary>
/// <param name="Tools">Every tool that may be used (the built-in ones that are on, and MCP tools). With lazy loading the model starts with fewer, see <see cref="ToolsMessage"/>.</param>
/// <param name="SlashCommands">The names of the commands that can be sent as a prompt (without the slash), like <c>slash_commands</c> in the Claude Agent SDK.</param>
public sealed record SystemInitMessage(string SessionId, string Model, PermissionMode PermissionMode, IReadOnlyList<string> Tools, IReadOnlyList<McpServerStatus> McpServers, string Cwd, IReadOnlyList<string>? SlashCommands = null)
	: SystemMessage("init")
{
	/// <summary>The skills the model can start with the Skill tool, like <c>skills</c> in the Claude Agent SDK (the ones only the person may start are not listed).</summary>
	public IReadOnlyList<string> Skills { get; init; } = [];

	/// <summary>The plugins that are on, like <c>plugins</c> in the Claude Agent SDK: each one's name, id (<c>source</c>), folder and version.</summary>
	public IReadOnlyList<PluginInfo> Plugins { get; init; } = [];
}

/// <summary>The model is being called. Turn 0 is the first call of a query; later turns follow tool results.</summary>
public sealed record ModelCallMessage(int Turn) : SystemMessage("model_call");

/// <summary>The plan or task list changed. An empty list means the plan was closed.</summary>
public sealed record PlanMessage(IReadOnlyList<PlanStep> Steps) : SystemMessage("plan");

/// <summary>The tools sent to the model for the next call. With lazy loading: find_tools plus the ones loaded so far.</summary>
public sealed record ToolsMessage(IReadOnlyList<string> Tools, bool Lazy) : SystemMessage("tools");

/// <summary>The answer written so far is dropped because the model call is repeated with more tools. Clear what you showed.</summary>
public sealed record AnswerResetMessage : SystemMessage
{
	public AnswerResetMessage() : base("answer_reset")
	{
	}
}

/// <summary>
/// The cloud model in use ran out of free quota (or hit a rate limit) before it answered, and the request went to another model of the same
/// kind (<see cref="AgentClientOptions.UseCloudModels"/>). The answer that follows comes from <see cref="To"/>.
/// </summary>
/// <param name="From">The model that failed.</param>
/// <param name="To">The model that answers instead; <see cref="CloudModelRef.OnDevice"/> when no cloud model could.</param>
/// <param name="Kind">Why it failed.</param>
/// <param name="Reason">The provider's reason, as a sentence.</param>
public sealed record ModelSwitchedMessage(CloudModelRef From, CloudModelRef To, QuotaFailureKind Kind, string Reason) : SystemMessage("model_switched");

/// <summary>Older tool results were shortened to fit the model's context window (<c>compact_boundary</c> in the Claude Agent SDK).</summary>
public sealed record ContextCompactedMessage(int TokensBefore, int TokensAfter) : SystemMessage("compact_boundary");

// ---- result ----

/// <summary>Values of <see cref="ResultMessage.Subtype"/>.</summary>
public static class ResultSubtype
{
	public const string Success = "success";
	public const string ErrorMaxTurns = "error_max_turns";
	public const string ErrorDuringExecution = "error_during_execution";
	public const string ErrorMaxDuration = "error_max_duration";

	/// <summary>The caller cancelled the query.</summary>
	public const string Interrupted = "interrupted";

	/// <summary>The agent stopped itself because the model kept making the same call.</summary>
	public const string ErrorRepeatedCall = "error_repeated_call";
}

/// <summary>Tokens a query used, as the model reported them. Null when the model reports none (Apple Intelligence).</summary>
/// <param name="InputTokens">All input tokens of the query.</param>
/// <param name="OutputTokens">All output tokens of the query.</param>
/// <param name="LastCallInputTokens">Input of the last model call: how full the context window was.</param>
public sealed record ResultUsage(int? InputTokens, int? OutputTokens, int? LastCallInputTokens);

/// <summary>Always the last message of a query, like <c>ResultMessage</c> in the Claude Agent SDK.</summary>
/// <param name="Subtype">See <see cref="ResultSubtype"/>.</param>
/// <param name="Result">The whole answer (what was written so far when the query failed or was stopped).</param>
/// <param name="IsError">The query failed; <see cref="Errors"/> says why. A query stopped by a limit is not an error.</param>
/// <param name="SessionId">The conversation, to <c>AgentClientOptions.Resume</c> later.</param>
/// <param name="NumTurns">Model calls made.</param>
/// <param name="TotalCostUsd">Null unless <see cref="AgentClientOptions.Pricing"/> is set and the model reports tokens.</param>
/// <param name="PermissionDenials">Tool calls the user or a callback refused.</param>
public sealed record ResultMessage(
	string Subtype, string Result, bool IsError, string SessionId, int NumTurns, TimeSpan Duration,
	ResultUsage? Usage, double? TotalCostUsd, IReadOnlyList<PermissionDenial> PermissionDenials, IReadOnlyList<string> Errors) : AgentMessage
{
	/// <summary>Set when the query ended early (stopped by the caller, a limit, a repeated call).</summary>
	public string? StopReason { get; init; }

	public int ToolCalls { get; init; }

	/// <summary>Web pages the answer used.</summary>
	public IReadOnlyList<Source> Sources { get; init; } = [];

	/// <summary>The first error, or null.</summary>
	public string? Error => Errors.Count > 0 ? Errors[0] : null;
}

/// <summary>Price of a model, to fill <see cref="ResultMessage.TotalCostUsd"/>.</summary>
public sealed record ModelPricing(double InputUsdPerMillionTokens, double OutputUsdPerMillionTokens);
