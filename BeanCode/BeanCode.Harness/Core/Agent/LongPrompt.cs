using BeanCode.Sdk;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Core.Agent;

/// <summary>
/// A user message too big for the model's window, such as a pasted article. Left as it is, the model reports a full window and the chat ends with an
/// error. Instead the whole text is saved in the workspace, the model reads it in pieces (<see cref="ChunkReader"/>) to take the facts the request needs,
/// and the conversation gets the request, those notes and the name of the file, so the model can still read the exact words with Read.
/// </summary>
internal static partial class LongPrompt
{
	/// <summary>The workspace folder the pasted texts are saved in.</summary>
	public const string Folder = "pastes";

	// A message may take this share of the window: the rest is for the system prompt, the tool list, the history and the answer.
	const double WindowShare = 0.3;
	// An instruction ("Summarize this") is short; a paragraph longer than this is part of the text.
	const int InstructionChars = 300;
	// When the model cannot read the text, it still gets the start and the end of it.
	const int ExcerptChars = 500;
	// Without an instruction the digest shows this much of each end of the text.
	const int EdgeChars = 150;
	// A paste of several screens is a few pieces; more would take minutes on the device.
	const int MaxParts = 8;
	static readonly TimeSpan KeepFor = TimeSpan.FromDays(7);

	/// <summary>How many characters a message may have before it is read in pieces: a share of the window, so a model with a large window is left alone.</summary>
	public static int Threshold(AgentOptions options) => (int)(options.ContextTokens * ContextMeter.CharsPerToken * WindowShare);

	public static bool IsLong(string prompt, AgentOptions options) => prompt.Length > Threshold(options);

	[GeneratedRegex(@"\r?\n[ \t]*\r?\n")]
	private static partial Regex ParagraphBreak();

	// A first sentence that ends with a colon: "Summarize this article: ..." in one block.
	[GeneratedRegex(@"^(?<instruction>[^\r\n]{1,200}?:)\s+(?=\S)")]
	private static partial Regex LeadingInstruction();

	// The start of a request: a verb that asks for work on a text, or a question word. English and Vietnamese, the languages the app is used in.
	[GeneratedRegex(@"^\W*(please\s+|hãy\s+|vui lòng\s+)?(summari[sz]e|translate|explain|rewrite|rephrase|review|fix|find|list|extract|give|tell|write|check|analy[sz]e|compare|describe|answer|proofread|correct|improve|shorten|simplify|convert|help|what|why|how|who|when|where|which|can|could|would|tóm tắt|dịch|giải thích|viết lại|kiểm tra|phân tích|so sánh|liệt kê|trích|cho tôi|làm sao|tại sao)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex RequestStart();

	// A short paragraph is a request, not a headline or the first line of the text, when it asks a question, ends with a colon or starts like a request.
	static bool LooksLikeRequest(string paragraph) =>
		paragraph.Length is > 0 and <= InstructionChars
		&& (paragraph.EndsWith('?') || paragraph.EndsWith('？') || paragraph.EndsWith(':') || RequestStart().IsMatch(paragraph));

	/// <summary>
	/// Separates what the user asks from the text it is about: a first paragraph that reads like a request, else a last one, else a first sentence
	/// that starts like a request and ends with a colon. The instruction is empty when none is found; then all of the prompt is text.
	/// </summary>
	public static (string Instruction, string Text) Split(string prompt)
	{
		var text = prompt.Trim();
		var breaks = ParagraphBreak().Matches(text);
		if (breaks.Count > 0)
		{
			var first = text[..breaks[0].Index].Trim();
			if (LooksLikeRequest(first))
				return (first, text[(breaks[0].Index + breaks[0].Length)..].Trim());
			var last = breaks[^1];
			var tail = text[(last.Index + last.Length)..].Trim();
			if (LooksLikeRequest(tail))
				return (tail, text[..last.Index].Trim());
		}
		// "Chapter 1: ..." and "Note: ..." also have a colon; only a sentence that starts like a request counts.
		if (LeadingInstruction().Match(text) is { Success: true } lead && RequestStart().IsMatch(lead.Groups["instruction"].Value))
			return (lead.Groups["instruction"].Value.Trim(), text[lead.Length..].Trim());
		return ("", text);
	}

	/// <summary>
	/// Saves the whole prompt in the workspace and returns the text that replaces it in the conversation: the instruction, notes taken from the
	/// text, and where the original is. Never throws except when cancelled: if the model fails, the notes are replaced by the start and the end of the text;
	/// if the file cannot be saved, the original is not offered.
	/// </summary>
	/// <param name="progress">Told what is being read, or null.</param>
	public static async Task<string> DigestAsync(string prompt, IChatClient model, AgentOptions options, Workspace workspace, Action<string>? progress, CancellationToken ct)
	{
		var (instruction, text) = Split(prompt);
		var saved = Save(prompt, workspace);

		string notes;
		try
		{
			var question = instruction.Length > 0 ? instruction : "Summarize the main points";
			var found = await ChunkReader.ExtractAsync(model, options, text, question, MaxParts, "pasted", progress, ct).ConfigureAwait(false);
			notes = found.Text is null
				? "Nothing in it seemed to help with the request."
				: found.PartsRead < found.PartsTotal
					? $"Notes from {found.PartsRead} of its {found.PartsTotal} parts:\n{found.Text}"
					: found.Text;
		}
		catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
		{
			notes = text.Length <= ExcerptChars * 2
				? text
				: $"Start: {text[..ExcerptChars]}\n[…]\nEnd: {text[^ExcerptChars..]}";
		}

		// Without a recognized instruction the request may still be at either end of the text, in any language: show both ends.
		var edges = instruction.Length > 0 || text.Length <= ExcerptChars * 2 ? ""
			: $"Start of it: {text[..EdgeChars].ReplaceLineEndings(" ")}\nEnd of it: {text[^EdgeChars..].ReplaceLineEndings(" ")}\n";
		var where = saved is null
			? "It is too long to show here."
			: $"It is too long to show here. The whole text is saved as {saved}: use Read with that path and an offset for the exact words.";
		return (instruction.Length > 0 ? instruction + "\n\n" : "")
			+ $"[The user pasted {text.Length:N0} characters. {where}]\n{edges}{notes}";
	}

	// The workspace-relative path of the saved text, or null when it could not be saved. Texts older than a week are removed on the way.
	static string? Save(string prompt, Workspace workspace)
	{
		try
		{
			var folder = Path.Combine(workspace.Root, Folder);
			Directory.CreateDirectory(folder);
			RemoveOld(folder);
			var name = $"paste-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}.txt";
			File.WriteAllText(Path.Combine(folder, name), prompt);
			return $"{Folder}/{name}";
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return null;
		}
	}

	static void RemoveOld(string folder)
	{
		try
		{
			foreach (var old in Directory.EnumerateFiles(folder, "paste-*.txt").Where(f => DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > KeepFor))
				File.Delete(old);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			// An old text that cannot be removed now is removed next time.
		}
	}
}
