using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using Microsoft.Extensions.AI;

namespace BeanCode.Sdk;

/// <summary>
/// A command the user types in the prompt, such as <c>/compact</c>. Like in the Claude Agent SDK, send it as the prompt of
/// <see cref="AgentClient.QueryAsync"/>: the client recognises it, runs it and ends the stream with a <see cref="ResultMessage"/>
/// that has no model call. The SDK has its own commands (<see cref="AgentClient.Commands"/>); a host adds the ones that need its
/// own screens or settings with <see cref="AgentClientOptions.Commands"/>.
/// </summary>
/// <param name="Name">The name without the slash, in lower case.</param>
/// <param name="Description">One line for /help.</param>
/// <param name="Usage">How to type it, for /help, for example <c>/model PROVIDER [MODEL]</c>.</param>
public sealed record SlashCommand(string Name, string Description, Func<CommandContext, Task<CommandResult>> Run, string Usage = "", IReadOnlyList<string>? Aliases = null)
{
	/// <summary>A command that answers with text and does nothing else.</summary>
	public static SlashCommand Text(string name, string description, Func<CommandContext, string> run, string usage = "", IReadOnlyList<string>? aliases = null) =>
		new(name, description, ctx => Task.FromResult(new CommandResult(run(ctx))), usage, aliases);

	/// <summary>A command that answers with text after some asynchronous work.</summary>
	public static SlashCommand TextAsync(string name, string description, Func<CommandContext, Task<string>> run, string usage = "", IReadOnlyList<string>? aliases = null) =>
		new(name, description, async ctx => new CommandResult(await run(ctx).ConfigureAwait(false)), usage, aliases);
}

/// <summary>What a command is given: the client it runs in and what the user typed after the name.</summary>
public sealed class CommandContext(AgentClient client, string args, CancellationToken cancellation)
{
	public AgentClient Client { get; } = client;

	/// <summary>The text after the command name, trimmed. Empty when there is none.</summary>
	public string Args { get; } = args;

	public CancellationToken Cancellation { get; } = cancellation;
}

/// <summary>
/// What a command did. <paramref name="Output"/> is shown to the user. With <paramref name="Prompt"/> the client goes on with a
/// normal query using that prompt (a loop's first run, for example), in the same stream.
/// </summary>
/// <param name="Loop">The loop the follow-up prompt belongs to.</param>
/// <param name="Skill">A skill to run on the follow-up prompt.</param>
public sealed record CommandResult(string Output = "", string? Prompt = null, LoopRun? Loop = null, string? Skill = null);

/// <summary>A command ran. <see cref="Output"/> is for the user to read; <see cref="Loop"/> is set when the command started a loop run.</summary>
public sealed record CommandMessage(string Name, string Output, LoopRun? Loop = null) : SystemMessage("command");

/// <summary>Words for a permission mode.</summary>
public static class PermissionModeText
{
	public static string Describe(PermissionMode mode) => mode switch
	{
		PermissionMode.AcceptEdits => "file changes run without asking; other changes ask",
		PermissionMode.Plan => "read only: the assistant researches and shows a plan, and nothing changes until you approve it",
		PermissionMode.BypassPermissions => "never ask",
		_ => "ask for tools that change things, and for any change that follows content read from the web or a file",
	};
}

