using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;

namespace BeanCode.Sdk;

/// <summary>
/// <c>/init-compact</c> (REQ-001, D21, 3.1.2): BEANCODE.md for a model with a small window. BeanCode's code gathers the facts
/// (<see cref="InitFacts"/>); the model reads no file and calls no tool: one call that answers with the file's text. BeanCode then shows it and
/// asks before writing. <c>/init</c> runs it in its place on a small window (INIT-9).
/// </summary>
internal static partial class InitCompactCommand
{
	public const string Name = "init-compact";

	/// <summary>The line <c>/init</c> shows before it runs this command instead (INIT-9).</summary>
	public const string FallbackNotice = "This model has a small context window, so /init runs /init-compact instead.";

	public const string Header = "# BEANCODE.md\n\nThis file provides guidance to BeanCode when working with code in this repository.";

	/// <summary>The system instructions of the one call.</summary>
	internal const string SystemInstructions = "You write BEANCODE.md files: short instructions for a coding assistant about one repository. Answer with the file's text only.";

	// Room kept for the answer: a 40-line file.
	const int AnswerTokens = 700;

	public static SlashCommand Create(AgentClient client) =>
		new(Name, "Write a short BEANCODE.md for small models: BeanCode gathers the facts, the model writes the file", ctx => RunAsync(client, ctx.Cancellation));

	public static async Task<CommandResult> RunAsync(AgentClient client, CancellationToken ct, string? notice = null)
	{
		string Say(string text) => notice is null ? text : notice + "\n\n" + text;
		var workspace = client.Workspace.Root;
		var target = Path.Combine(workspace, InitCommand.FileName);
		var existing = File.Exists(target) ? File.ReadAllText(target).Trim() : null;
		var runtime = client._runtime;

		// INITC-6: keep the facts small enough for the window (the question goes alone, without the system prompt or tools); cut them, then give up.
		string? prompt = null;
		foreach (var facts in new[] { InitFacts.MaxChars, 1_500, 800 })
		{
			var candidate = Prompt(InitFacts.Gather(workspace, facts), existing);
			if (ContextMeter.Estimate(candidate) + AnswerTokens <= runtime.ContextTokens * 0.9)
			{
				prompt = candidate;
				break;
			}
		}
		if (prompt is null)
			return new CommandResult(Say(InitCommand.TooSmall));

		// INITC-3: one call, no tools.
		string answer;
		try
		{
			// Called the way the agent loop calls a model with no tools: system instructions and ToolMode None. Without them the on-device
			// model never answered (tested on Apple Intelligence: the call hung).
			var options = runtime.NewChatOptions();
			options.Instructions = SystemInstructions;
			options.ToolMode = ChatToolMode.None;
			// On a worker thread, as the agent loop runs: the on-device client hangs when it is awaited on the command's own thread.
			var response = await Task.Run(() => client._chat.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, prompt)], options, ct).ToChatResponseAsync(ct), ct).ConfigureAwait(false);
			answer = Clean(response.Text);
		}
		catch (Exception e) when (e is not OperationCanceledException)
		{
			return new CommandResult(Say("/init-compact: the model could not write the file: " + e.GetBaseException().Message));
		}
		if (answer.Length == 0)
			return new CommandResult(Say("/init-compact: the model gave an empty answer; nothing was written."));

		// INITC-5: ask before writing; without anyone to ask, write only when Write is already allowed.
		var replacing = existing is not null;
		bool write;
		if (client.CanAskUser)
		{
			var question = $"Write {InitCommand.FileName}?{(replacing ? " (it replaces the current file)" : "")}\n\n{answer}";
			var reply = await client._host.AskUserAsync(question, ["Yes", "No"], ct).ConfigureAwait(false);
			write = string.Equals(reply?.Trim(), "Yes", StringComparison.OrdinalIgnoreCase);
		}
		else
			write = client.WriteAllowedWithoutAsking;
		if (!write)
			return new CommandResult(Say($"{InitCommand.FileName} was not written. Its content:\n\n{answer}"));
		try
		{
			await File.WriteAllTextAsync(target, answer + "\n", ct).ConfigureAwait(false);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return new CommandResult(Say($"Could not write {InitCommand.FileName}: {e.Message}\n\n{answer}"));
		}
		return new CommandResult(Say($"{(replacing ? "Updated" : "Wrote")} {InitCommand.FileName}:\n\n{answer}"));
	}

	/// <summary>The prompt of appendix C with the facts and, when there is one, the current file.</summary>
	internal static string Prompt(string facts, string? existing) =>
		InstructionPrompts.InitCompact
			.Replace("{{existing}}", existing is null ? "" : InstructionPrompts.InitCompactExisting.Replace("{{content}}", existing, StringComparison.Ordinal), StringComparison.Ordinal)
			.Replace("{{facts}}", facts, StringComparison.Ordinal);

	/// <summary>
	/// Lines that only say a fact is missing ("build: no commands found") and headings with nothing under them go: a small model writes them
	/// although the prompt asks for sections only when the facts support them (seen on Apple Intelligence).
	/// </summary>
	internal static string DropEmpty(string text)
	{
		var kept = text.Split('\n').Where(l => !NothingFound().IsMatch(l)).ToList();
		var result = new List<string>();
		for (var i = 0; i < kept.Count; i++)
		{
			if (kept[i].StartsWith('#'))
			{
				var next = kept.Skip(i + 1).FirstOrDefault(l => l.Trim().Length > 0);
				if (next is null || next.StartsWith('#'))
					continue;
			}
			result.Add(kept[i]);
		}
		return System.Text.RegularExpressions.Regex.Replace(string.Join('\n', result).Trim(), @"\n{3,}", "\n\n");
	}

	[System.Text.RegularExpressions.GeneratedRegex(@"(?i)^\s*[-*]?\s*[\w\s/()-]{0,30}:\s*(no|none|not)\b.{0,30}(found|available|given|known|specified)?\.?\s*$")]
	private static partial System.Text.RegularExpressions.Regex NothingFound();

	/// <summary>INITC-4: no code fence, no runs of blank lines, and the two opening lines in place.</summary>
	internal static string Clean(string? text)
	{
		var t = (text ?? "").Replace("\r\n", "\n").Trim();
		if (t.StartsWith("```", StringComparison.Ordinal))
		{
			var firstBreak = t.IndexOf('\n');
			t = firstBreak < 0 ? "" : t[(firstBreak + 1)..];
			if (t.TrimEnd().EndsWith("```", StringComparison.Ordinal))
				t = t.TrimEnd()[..^3];
		}
		t = System.Text.RegularExpressions.Regex.Replace(t.Trim(), @"\n{3,}", "\n\n");
		if (t.Length == 0)
			return "";
		var lines = t.Split('\n').ToList();
		if (lines[0].Trim() == "# BEANCODE.md")
			lines.RemoveAt(0);
		t = string.Join('\n', lines).Trim();
		if (t.StartsWith("This file provides guidance to BeanCode", StringComparison.Ordinal))
			t = t[(t.IndexOf('\n') is var nl and > 0 ? nl : t.Length)..].Trim();
		t = DropEmpty(t);
		return t.Length == 0 ? "" : Header + "\n\n" + t;
	}
}
