using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;

namespace BeanCode.Sdk;

public sealed class AgentOptions
{
	/// <summary>
	/// How hard a reasoning model thinks before it answers. <see cref="ReasoningEffort.None"/> switches thinking off where the server supports it,
	/// which makes a local reasoning model many times faster. Null leaves it to the server.
	/// </summary>
	public ReasoningEffort? Reasoning { get; init; }

	/// <summary>Options for one plain model call (summaries, checks), carrying the reasoning setting.</summary>
	internal ChatOptions NewChatOptions(int? maxOutputTokens = null) =>
		new() { MaxOutputTokens = maxOutputTokens, Reasoning = Reasoning is { } effort ? new ReasoningOptions { Effort = effort } : null };

	/// <summary>Cap on model round trips for one request. Null means no limit.</summary>
	public int? MaxTurns { get; init; }

	/// <summary>Wall-clock limit for one request.</summary>
	public TimeSpan? MaxDuration { get; init; }

	/// <summary>Model context window, used to decide when to compact old tool results.</summary>
	public int ContextTokens { get; init; } = 32_000;

	/// <summary>Fraction of the context window that triggers compaction.</summary>
	public double CompactAt { get; init; } = 0.7;

	public int MaxToolResultChars { get; init; } = 4_000;

	/// <summary>Pages with at most this much text are returned as-is by WebFetch instead of being summarized.</summary>
	public int FetchDirectChars { get; init; } = 3_000;

	public int FetchMaxChunks { get; init; } = 6;

	public int MaxSearches { get; init; } = 8;

	public int MaxQuestions { get; init; } = 3;

	/// <summary>Text added to the end of the system prompt of the main conversation (a persona, house rules, project facts).</summary>
	public string? ExtraInstructions { get; set; }

	/// <summary>
	/// The instruction files (BEANCODE.md and the rest) as rendered for the prompt. The main conversation has them in <see cref="ExtraInstructions"/>;
	/// helper agents get this text too, unless their definition sets <c>omitBeancodeMd</c>.
	/// </summary>
	public string? InstructionFiles { get; set; }

	public bool BlockPrivateNetworkUrls { get; init; } = true;

	/// <summary>How many helper agents started by one Agent call run at the same time.</summary>
	public int MaxParallelAgents { get; init; } = 3;

	/// <summary>Characters of saved memory notes put into the system prompt. 0 keeps memory out of it.</summary>
	public int MemoryPromptChars { get; init; } = 1_500;

	/// <summary>
	/// Offer only the tools the request seems to need (no file writers unless it asks to save or change a file, no web tools when it names a local file).
	/// On by default, which keeps a small model on track; a coding tool that edits files as a matter of course turns it off.
	/// </summary>
	public bool RouteToolsByRequest { get; init; } = true;

	// Apple's on-device model has a ~4K token window shared by the prompt, tool schemas and
	// every tool result of a request, so results are kept smaller than the spec's defaults.
	public static AgentOptions ForAppleIntelligence() => new()
	{
		ContextTokens = 4_096,
		MaxToolResultChars = 2_500,
		FetchDirectChars = 2_000,
		FetchMaxChunks = 2,
		MaxDuration = TimeSpan.FromMinutes(10),
		MaxParallelAgents = 1,
		MemoryPromptChars = 300,
	};

	/// <summary>Limits for a small on-device model with a <paramref name="contextTokens"/> window (BitNet, small GGUF models). Tool results shrink with the window.</summary>
	public static AgentOptions ForSmallLocalModel(int contextTokens = 4_096)
	{
		var scale = Math.Clamp(contextTokens / 4_096d, 0.25, 4);
		return new()
		{
			ContextTokens = contextTokens,
			MaxToolResultChars = (int)(2_500 * scale),
			FetchDirectChars = (int)(2_000 * scale),
			FetchMaxChunks = 2,
			MaxDuration = TimeSpan.FromMinutes(10),
			MaxParallelAgents = 1,
			MemoryPromptChars = (int)(300 * scale),
		};
	}

	/// <summary>Limits for an OpenAI-compatible server.</summary>
	/// <param name="reasoning">How hard a reasoning model thinks; null leaves it to the server.</param>
	/// <param name="routeToolsByRequest">See <see cref="RouteToolsByRequest"/>. A coding host passes false so every tool is offered.</param>
	public static AgentOptions ForOpenAICompatible(ReasoningEffort? reasoning = null, bool routeToolsByRequest = true) => new()
	{
		MaxTurns = 25,
		MaxDuration = TimeSpan.FromMinutes(15),
		Reasoning = reasoning,
		RouteToolsByRequest = routeToolsByRequest,
	};
}
