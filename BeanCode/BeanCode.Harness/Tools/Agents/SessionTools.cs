using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Tools;

/// <summary>The tool that starts a linked session. SendMessage, which also reaches one, is in <see cref="AgentTools"/>.</summary>
internal static class SessionTools
{
	/// <summary>
	/// StartSession: starts a child session with a name and a task and returns at once. The child works by itself (its own conversation, on its own task) and its final answer comes back
	/// to this conversation as a note. Only a conversation that has a session manager offers it; a child has none.
	/// </summary>
	public static AIFunction CreateStartSession(AgentRun run, ToolServices services) => new ToolFunction(
		"StartSession",
		"Start a linked session: a separate conversation that works on one task by itself, in parallel or after others, and sends its short final report back to you as a note. Give it a short name and the whole task. It only reads unless allow_edits is true; give each editing session its own files. Continue it with SendMessage (to = its name).",
		"""
		{"type":"object","properties":{
		 "name":{"type":"string","description":"Short name: letters, digits and dashes"},
		 "prompt":{"type":"string","description":"The whole task, with every file name or fact it needs"},
		 "title":{"type":"string","description":"Optional longer name to show"},
		 "allow_edits":{"type":"boolean","description":"Let it write and edit files and run commands. Default false (read only)"}},
		 "required":["name","prompt"]}
		""",
		async (args, ct) =>
		{
			var sessions = services.Sessions ?? throw new ToolArgumentException("linked sessions are not available here");
			if (sessions.IsChild)
				return "Error: a linked session cannot start other sessions. Do the task yourself and answer with your report.";
			var name = args.Required("name");
			var prompt = args.Required("prompt");
			if (string.IsNullOrWhiteSpace(prompt))
				return "Error: 'prompt' is required: write the whole task for the session in it.";
			// The session knows nothing but this text; a small model sent only the file name ("rain.md") and the session made its answer up.
			if (!prompt.Trim().Any(char.IsWhiteSpace) && prompt.IndexOfAny(['.', '/', '\\']) >= 0)
				return $"Error: 'prompt' must be the whole task in a sentence, not just \"{prompt.Trim()}\". The session knows nothing else, for example: \"Read rain.md and report what it says\".";
			try
			{
				return await sessions.StartAsync(name, prompt, args.String("title"), args.Bool("allow_edits", false), run?.SawUntrustedContent == true, ct);
			}
			catch (ArgumentException ex)
			{
				return $"Error: {ex.Message}";
			}
		});
}
