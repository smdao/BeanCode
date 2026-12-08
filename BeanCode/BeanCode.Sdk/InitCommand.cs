using BeanCode.Harness.Core.Agent;

namespace BeanCode.Sdk;

/// <summary>
/// <c>/init</c> (REQ-001): like Claude Code's command, it does not write anything itself. It sends the model a fixed prompt as the user's message
/// (appendix A of the requirement), and the model studies the repository and writes BEANCODE.md with its usual tools and approvals. Text typed after
/// the command is ignored, as in Claude Code.
/// </summary>
internal static class InitCommand
{
	/// <summary>The name of the file /init writes.</summary>
	public const string FileName = InstructionLoader.FileName;

	/// <summary>What the person sees while the model works.</summary>
	public const string Output = "/init is analyzing your codebase…";

	/// <summary>The answer when the model's window cannot hold the prompt (INIT-7).</summary>
	public const string TooSmall = "/init needs a model with a larger context window";

	// Input and output share the window: like the agent loop, keep a quarter of it for the answer.
	const double InputShare = 0.75;

	/// <summary>
	/// The smallest window /init runs on. A model with less (Apple Intelligence, about 4K tokens) fits the unattended prompt but cannot do the
	/// multi-step work of surveying a repository and writing the file: tested on the device, it wrote nothing (REQ-001, D17).
	/// </summary>
	public const int MinContextTokens = 16_000;

	public static SlashCommand Create(AgentClient client) =>
		new("init", "Initialize new BEANCODE.md file(s) and optional skills with codebase documentation", ctx => RunAsync(client, ctx.Cancellation));

	static Task<CommandResult> RunAsync(AgentClient client, CancellationToken ct)
	{
		var prompt = Prompt(client.CanAskUser, ConfigFolderForPrompt(client));
		var runtime = client._runtime;
		var needed = ContextMeter.Estimate(prompt) + ContextMeter.Estimate(runtime.ExtraInstructions);
		// D17, INIT-9: a small window cannot run /init; say so and run /init-compact in its place.
		if (runtime.ContextTokens < MinContextTokens || needed > runtime.ContextTokens * InputShare)
			return InitCompactCommand.RunAsync(client, ct, InitCompactCommand.FallbackNotice);
		return Task.FromResult(new CommandResult(Output, prompt));
	}

	/// <summary>The prompt: the interactive one when someone can answer questions, else the one that decides alone (INIT-8).</summary>
	internal static string Prompt(bool canAsk, string configFolder) => canAsk
		? InstructionPrompts.InitInteractive.Replace("{{config_dir}}", configFolder, StringComparison.Ordinal)
		: InstructionPrompts.InitUnattended.Replace("{{include_leave_out}}", InstructionPrompts.IncludeLeaveOut, StringComparison.Ordinal);

	/// <summary>The person's config folder as the prompt shows it: <c>~/.beancode</c> when it is in the home folder.</summary>
	static string ConfigFolderForPrompt(AgentClient client)
	{
		var folder = client.ConfigFolder;
		var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		return home.Length > 0 && folder.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? "~" + folder[home.Length..] : folder;
	}
}
