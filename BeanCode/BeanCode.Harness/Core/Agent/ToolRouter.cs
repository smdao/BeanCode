using BeanCode.Sdk;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Core.Agent;

/// <summary>
/// Chooses which tools the model sees for one request. The on-device model reaches for a tool whenever
/// one exists: asked to "write a poem" it called Write, asked to "rewrite this politely" it searched
/// the web. Requests that only need words or arithmetic get no tools; file-writing tools appear only when
/// the user talks about files. Fewer tools also leave more of the 4K context for the answer.
/// </summary>
/// <remarks>
/// The router works on the request text alone, with regular expressions and word lists; it never calls a model. It is used only for the
/// main conversation (see <c>AgentRunner.RunAsync</c>): helper agents and skills are given their tools directly. The three entry points are:
/// <list type="bullet">
/// <item><see cref="WantsNoTools"/>: this request needs words, not tools.</item>
/// <item><see cref="AnswersFromNotes"/>: a saved memory note already answers this question.</item>
/// <item><see cref="Select"/>: filter the full tool list down to what this request can use.</item>
/// </list>
/// The patterns lean towards offering tools when unsure: a missing tool makes the agent unable to do the job, while an extra one only
/// costs context.
/// </remarks>
internal static partial class ToolRouter
{
	// The tools that change files. Select hides them unless the user's request is about files, so the model cannot write a file by accident.
	static readonly string[] FileWriters = ["Write", "Edit"];

	// Matches requests that are about words or numbers only. Any one of these five alternatives is enough:
	//  1. the request starts (after any punctuation and an optional "please") with an instruction verb: write, translate, explain...
	//  2. it starts with "if" and has a digit later: a word problem ("If a train goes 60 km in 2 hours...")
	//  3. it mentions a square root
	//  4. a digit followed by a percent sign
	//  5. arithmetic between two digits (+ - * / × x): "12 * 7"
	// A match alone does not mean "no tools"; WantsNoTools also checks the request for words that need a tool.
	[GeneratedRegex(@"^\W*(please\s+)?(write|rewrite|translate|summari[sz]e|explain|draft|compose|rephrase|paraphrase|proofread|correct|improve|describe|give me)\b|^\W*if\b.*\d|\bsquare root\b|\d\s*%|\d\s*[-+*/×x]\s*\d", RegexOptions.IgnoreCase)]
	private static partial Regex WordsOnlyPattern();

	// Matches words that mean the answer needs something outside the model: the web or live data (a URL, search, latest, news, current,
	// price, weather, score, headlines, population) or the user's own material (file, workspace, note, pdf, or anything shaped like
	// "name.ext"). It beats WordsOnlyPattern: "Summarize the latest news" starts with a verb but still needs the web.
	[GeneratedRegex(@"https?://|www\.|\bsearch\b|\blatest\b|\bnews\b|\bcurrent(ly)?\b|\bprice\b|\bweather\b|\bscore\b|\bheadlines?\b|\bpopulation\b|\bfiles?\b|\bworkspace\b|\bnotes?\b|\bpdf\b|\b[\w-]+\.[a-z]{2,4}\b", RegexOptions.IgnoreCase)]
	private static partial Regex NeedsToolsPattern();

	// Programming questions ("How do I delete a file in Python?") mention files without meaning the workspace.
	// Matches "in / with / using" followed by a language name, which marks a question about code rather than a job to run.
	[GeneratedRegex(@"\b(in|with|using)\s+(python|javascript|typescript|swift|c#|java|kotlin|sql|bash|regex|html|css)\b", RegexOptions.IgnoreCase)]
	private static partial Regex CodeHelpPattern();

	// The tools that go online. Select hides them when the request names a workspace file.
	static readonly string[] WebTools = ["WebSearch", "WebFetch"];

	// Matches a file name with a known extension (notes.md, photo.heic, data.csv, Program.cs...): a word, then a dot, then one of the listed extensions.
	[GeneratedRegex(@"\b[\w-]+\.(md|txt|pdf|png|jpe?g|heic|ipynb|csv|json|xml|ya?ml|py|js|ts|cs|swift|html)\b", RegexOptions.IgnoreCase)]
	private static partial Regex FileNamePattern();

	/// <summary>True for requests that only need words or arithmetic (write, translate, summarize, calculate, code questions): no tool should be offered at all.</summary>
	/// <remarks>
	/// Two rules, both only for short requests (400 characters or fewer; a long message is probably pasted material or a real task):
	/// <list type="number">
	/// <item>A question about code ("in Python", "using SQL") needs no tool, unless it names the workspace or contains a link.</item>
	/// <item>A request that looks like words or arithmetic needs no tool, unless the instruction part mentions a tool-needing word.</item>
	/// </list>
	/// </remarks>
	public static bool WantsNoTools(string request)
	{
		// A long paste that was saved in the workspace (see LongPrompt) is opened with Read, however short the digest that replaced it is.
		if (request.Contains(LongPrompt.Folder + "/paste-", StringComparison.Ordinal))
			return false;
		// Rule 1: a code question. "http" is checked as a plain substring, so any link keeps the tools.
		if (request.Length <= 400 && CodeHelpPattern().IsMatch(request) && !request.Contains("workspace", StringComparison.OrdinalIgnoreCase)
			&& !request.Contains("http", StringComparison.OrdinalIgnoreCase))
			return true;
		// "Summarize: <pasted text>" is judged by the instruction before the colon, not by words inside the text.
		// Only a colon in the first 60 characters counts; later ones are part of ordinary text.
		var colon = request.IndexOf(':');
		var instruction = colon > 0 && colon < 60 ? request[..colon] : request;
		// Rule 2: the whole request must look like words or maths, while only the instruction is checked for tool-needing words.
		return request.Length <= 400 && WordsOnlyPattern().IsMatch(request) && !NeedsToolsPattern().IsMatch(instruction);
	}

	// Words that appear in almost any question and say nothing about its subject. AnswersFromNotes ignores them.
	static readonly HashSet<string> FillerWords = ["what", "which", "where", "when", "whom", "whose", "that", "this", "with", "have", "does", "tell", "about", "your", "from", "know", "remember", "please", "there", "their", "they", "them", "then"];

	/// <summary>True when every meaningful word of a short question appears in one saved note, so the note is the answer and no tool is needed.</summary>
	/// <remarks>
	/// Example: with the note "My favorite color is blue", the question "What is my favorite color?" has the meaningful words "favorite" and
	/// "color", both found in the note, so it returns true. The check is a plain substring match, not an understanding of the question, so it
	/// is deliberately strict (all words must match in one note) to avoid answering from a note that only looks related.
	/// </remarks>
	public static bool AnswersFromNotes(string request, IReadOnlyList<string> notes)
	{
		// Long questions and ones that need the web or files are never answered from notes alone.
		if (request.Length > 120 || NeedsToolsPattern().IsMatch(request))
			return false;
		// Meaningful words: runs of letters or digits at least 4 long ("is", "my", "the" drop out), lower-cased, minus filler words, without repeats.
		var words = Regex.Matches(request.ToLowerInvariant(), @"[\p{L}\p{N}]{4,}").Select(m => m.Value).Where(w => !FillerWords.Contains(w)).Distinct().ToList();
		// Nothing to compare ("What is it?"): do not claim a note answers it.
		if (words.Count == 0)
			return false;
		// One note must contain every word. Words spread over different notes do not count.
		return notes.Any(note => words.All(w => note.Contains(w, StringComparison.OrdinalIgnoreCase)));
	}

	/// <summary>Filters the full tool list down to the tools this request can use.</summary>
	/// <param name="request">The user's message.</param>
	/// <param name="tools">Every tool enabled for the run.</param>
	/// <returns>
	/// An empty list when <see cref="WantsNoTools"/> is true. Otherwise <paramref name="tools"/> without the file-writing tools (Write, Edit),
	/// unless the request asks for file work, and without the web tools (WebSearch, WebFetch) when it names a local file.
	/// </returns>
	public static IReadOnlyList<AIFunction> Select(string request, IReadOnlyList<AIFunction> tools)
	{
		if (WantsNoTools(request))
			return [];
		// A named workspace file is read with Read; with web tools around the model searches for it online instead.
		// A link or "www." in the request means the name may be part of a web address, so the web tools stay then.
		var namesFile = FileNamePattern().IsMatch(request) && !request.Contains("http", StringComparison.OrdinalIgnoreCase) && !request.Contains("www.", StringComparison.OrdinalIgnoreCase);
		// FileTools decides whether the wording asks to create or change a file (this is what lets Write and Edit through).
		var asksForFile = AsksForFile(request);
		// Keep a tool when: it is not a file writer, or the user asked for file work; and it is not a web tool, or no local file is named.
		return [.. tools.Where(t => (asksForFile || !FileWriters.Contains(t.Name)) && !(namesFile && WebTools.Contains(t.Name)))];
	}

	[GeneratedRegex(@"\b(save|store|export|append|overwrite)\b|\b(edit|replace|rename|create|write|make|add|put|update|record|jot|change|modify|delete|remove|insert|rewrite)\b.{0,40}\b(files?|notes?|[\w-]+\.(md|txt|json|csv|html|xml|ya?ml|py|js|ts|css|cs|swift|java|kt|sh|sql|toml|ini|log))\b|\b[\w-]+\.(md|txt|json|csv|html|xml|ya?ml|py|js|ts|css|cs|swift|java|kt|sh|sql|toml|ini|log)\b.{0,40}\b(edit|replace|rename|update|add|append|change|delete|remove|insert|rewrite)\b|\bwrite\b.{0,15}\b(to|into|in)\b", RegexOptions.IgnoreCase)]
	private static partial Regex FileIntentPattern();

	/// <summary>Whether the user's message is about saving or changing a file; the small model otherwise "writes" every answer to a file.</summary>
	internal static bool AsksForFile(string request) => FileIntentPattern().IsMatch(request);
}
