using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.Skills.Plugins;
using BeanCode.Sdk;
using System.Text.Json.Nodes;
#if BEANCODE_SHELL
using System.Diagnostics;
using System.Text.Json;
#endif

namespace BeanCode.Harness.Tools;

/// <summary>
/// The command hooks of the plugins that are on, as hook callbacks: each runs its command with the event as JSON on stdin and reads the answer
/// the way Claude Code does. Exit code 0 goes on (JSON on stdout may decide; plain text of SessionStart and UserPromptSubmit is added to what the
/// model sees); exit code 2 blocks, with stderr as the reason; any other code is an error that blocks nothing. Computers only.
/// </summary>
internal static class PluginHooks
{
	/// <summary>The hooks of the plugins in <paramref name="plugins"/>; null when they have none (or this build cannot start programs).</summary>
	public static AgentHooks? Build(PluginSet plugins, string projectDir)
	{
#if BEANCODE_SHELL
		var pre = new List<HookMatcher<PreToolUseInput>>();
		var post = new List<HookMatcher<PostToolUseInput>>();
		var failed = new List<HookMatcher<PostToolUseFailureInput>>();
		var prompt = new List<HookMatcher<UserPromptSubmitInput>>();
		var subStart = new List<HookMatcher<SubagentStartInput>>();
		var subStop = new List<HookMatcher<SubagentStopInput>>();
		var start = new List<HookMatcher<SessionStartInput>>();
		var stop = new List<HookMatcher<StopInput>>();
		foreach (var plugin in plugins.Plugins)
			foreach (var hook in plugin.Components.Hooks)
			{
				// HookRunner stops a callback at the matcher's timeout; the command is killed then.
				var timeout = TimeSpan.FromSeconds(hook.TimeoutSeconds);
				HookCallback<T> Callback<T>() where T : HookInput => (input, _, ct) => RunAsync(hook, plugin, projectDir, input, ct);
				switch (hook.Event)
				{
					case "PreToolUse": pre.Add(new(hook.Matcher, [Callback<PreToolUseInput>()], timeout)); break;
					case "PostToolUse": post.Add(new(hook.Matcher, [Callback<PostToolUseInput>()], timeout)); break;
					case "PostToolUseFailure": failed.Add(new(hook.Matcher, [Callback<PostToolUseFailureInput>()], timeout)); break;
					case "UserPromptSubmit": prompt.Add(new(hook.Matcher, [Callback<UserPromptSubmitInput>()], timeout)); break;
					case "SubagentStart": subStart.Add(new(hook.Matcher, [Callback<SubagentStartInput>()], timeout)); break;
					case "SubagentStop": subStop.Add(new(hook.Matcher, [Callback<SubagentStopInput>()], timeout)); break;
					case "SessionStart": start.Add(new(hook.Matcher, [Callback<SessionStartInput>()], timeout)); break;
					case "Stop": stop.Add(new(hook.Matcher, [Callback<StopInput>()], timeout)); break;
				}
			}
		if (pre.Count + post.Count + failed.Count + prompt.Count + subStart.Count + subStop.Count + start.Count + stop.Count == 0)
			return null;
		static IReadOnlyList<T>? OrNull<T>(List<T> list) => list.Count == 0 ? null : list;
		return new AgentHooks
		{
			PreToolUse = OrNull(pre),
			PostToolUse = OrNull(post),
			PostToolUseFailure = OrNull(failed),
			UserPromptSubmit = OrNull(prompt),
			SubagentStart = OrNull(subStart),
			SubagentStop = OrNull(subStop),
			SessionStart = OrNull(start),
			Stop = OrNull(stop),
		};
#else
		return null;
#endif
	}

	/// <summary>The event as Claude Code's hooks read it on stdin: <c>session_id</c>, <c>cwd</c>, <c>hook_event_name</c> and the fields of the event.</summary>
	internal static JsonObject InputJson(HookInput input)
	{
		var o = new JsonObject { ["session_id"] = input.SessionId, ["cwd"] = input.Cwd, ["hook_event_name"] = input.HookEventName };
		switch (input)
		{
			case PreToolUseInput p:
				o["tool_name"] = ToolNames.ClaudeName(p.ToolName);
				o["tool_input"] = p.ToolInput.DeepClone();
				break;
			case PostToolUseInput p:
				o["tool_name"] = ToolNames.ClaudeName(p.ToolName);
				o["tool_input"] = p.ToolInput.DeepClone();
				o["tool_response"] = p.ToolResponse;
				break;
			case PostToolUseFailureInput p:
				o["tool_name"] = ToolNames.ClaudeName(p.ToolName);
				o["tool_input"] = p.ToolInput.DeepClone();
				o["error"] = p.Error;
				break;
			case UserPromptSubmitInput p:
				o["prompt"] = p.Prompt;
				break;
			case SubagentStartInput p:
				o["agent_id"] = p.AgentId;
				o["agent_type"] = p.AgentType;
				break;
			case SubagentStopInput p:
				o["agent_id"] = p.AgentId;
				o["agent_type"] = p.AgentType;
				o["last_assistant_message"] = p.Summary;
				o["stop_hook_active"] = false;
				break;
			case SessionStartInput p:
				o["source"] = p.Source;
				break;
			case StopInput p:
				o["stop_hook_active"] = p.StopHookActive;
				break;
		}
		return o;
	}

	/// <summary>
	/// What a hook's answer means, as in Claude Code: exit code 2 blocks with stderr as the reason (a tool is refused, a prompt is refused, the
	/// model goes on after Stop, the model is told after a tool ran); exit code 0 with JSON decides with <c>decision</c>, <c>continue</c> and
	/// <c>hookSpecificOutput</c>; exit code 0 with plain text adds it for SessionStart and UserPromptSubmit; any other code changes nothing.
	/// </summary>
	internal static HookOutput Interpret(string eventName, int exit, string stdout, string stderr)
	{
		if (exit == 2)
		{
			var reason = stderr.Trim().Length > 0 ? stderr.Trim() : stdout.Trim();
			return eventName switch
			{
				"PreToolUse" or "UserPromptSubmit" or "Stop" or "SubagentStop" => HookOutput.Deny(reason.Length > 0 ? reason : $"Blocked by a {eventName} hook."),
				"PostToolUse" or "PostToolUseFailure" => reason.Length > 0 ? new HookOutput { AdditionalContext = reason } : HookOutput.Proceed,
				_ => HookOutput.Proceed,
			};
		}
		if (exit != 0)
			return HookOutput.Proceed;
		var text = stdout.Trim();
		if (text.StartsWith('{') && ParseObject(text) is { } json)
			return FromJson(eventName, json);
		return text.Length > 0 && eventName is "SessionStart" or "UserPromptSubmit" ? new HookOutput { AdditionalContext = text } : HookOutput.Proceed;
	}

	static JsonObject? ParseObject(string text)
	{
		try
		{
			return JsonNode.Parse(text) as JsonObject;
		}
		catch (System.Text.Json.JsonException)
		{
			return null;
		}
	}

	static HookOutput FromJson(string eventName, JsonObject json)
	{
		string? Text(JsonObject? o, string key) => o?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
		var specific = json["hookSpecificOutput"] as JsonObject;
		var reason = Text(json, "reason");
		var context = Text(specific, "additionalContext");
		if (json["continue"] is JsonValue c && c.TryGetValue<bool>(out var go) && !go)
			return new HookOutput { Continue = false, StopReason = Text(json, "stopReason") ?? reason ?? $"Stopped by a {eventName} hook.", AdditionalContext = context };
		HookPermission? decision = null;
		string? decisionReason = null;
		switch (Text(specific, "permissionDecision")?.ToLowerInvariant())
		{
			case "allow": decision = HookPermission.Allow; break;
			case "deny": decision = HookPermission.Deny; break;
			case "ask": decision = HookPermission.Ask; break;
		}
		if (decision is not null)
			decisionReason = Text(specific, "permissionDecisionReason") ?? reason;
		switch (Text(json, "decision")?.ToLowerInvariant())
		{
			case "block":
				if (eventName is "PostToolUse" or "PostToolUseFailure")
					context = string.Join("\n", new[] { context, reason }.Where(t => !string.IsNullOrWhiteSpace(t)));
				else
				{
					decision = HookPermission.Deny;
					decisionReason = reason ?? $"Blocked by a {eventName} hook.";
				}
				break;
			case "approve" when eventName == "PreToolUse":
				decision ??= HookPermission.Allow;
				decisionReason ??= reason;
				break;
		}
		return new HookOutput
		{
			PermissionDecision = decision,
			PermissionDecisionReason = decisionReason,
			UpdatedInput = eventName == "PreToolUse" ? specific?["updatedInput"] as JsonObject is { } changed ? (JsonObject)changed.DeepClone() : null : null,
			AdditionalContext = string.IsNullOrWhiteSpace(context) ? null : context,
		};
	}

#if BEANCODE_SHELL
	static readonly BeanCode.Harness.Core.Diagnostics.DebugLogger Log = BeanCode.Harness.Core.Diagnostics.DebugLogger.Create("hooks");

	/// <summary>Runs one command hook. Cancelled (the timeout, or the run stopping), the command and its children are killed.</summary>
	static async Task<HookOutput> RunAsync(PluginHookCommand hook, LoadedPlugin plugin, string projectDir, HookInput input, CancellationToken ct)
	{
		var values = plugin.Variables(projectDir);
		try
		{
			Directory.CreateDirectory(plugin.DataFolder);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
		}
		var info = new ProcessStartInfo
		{
			UseShellExecute = false,
			RedirectStandardInput = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			WorkingDirectory = Directory.Exists(projectDir) ? projectDir : plugin.Root,
		};
		if (hook.Args is { } args)
		{
			// The exec form: no shell, each argument as it is with the plugin's paths filled in.
			info.FileName = PluginVariables.Expand(hook.Command, values);
			foreach (var arg in args)
				info.ArgumentList.Add(PluginVariables.Expand(arg, values));
		}
		else if (OperatingSystem.IsWindows())
		{
			info.FileName = "cmd.exe";
			foreach (var arg in new[] { "/d", "/s", "/c", PluginVariables.Expand(hook.Command, values) })
				info.ArgumentList.Add(arg);
		}
		else
		{
			// The shell fills in ${CLAUDE_PLUGIN_ROOT} and the rest from the environment, so a path is never parsed twice.
			info.FileName = File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh";
			info.ArgumentList.Add("-c");
			info.ArgumentList.Add(hook.Command);
		}
		foreach (var (key, value) in PluginVariables.ProgramEnvironment(values))
			info.Environment[key] = value;
		Process? process;
		try
		{
			process = Process.Start(info);
		}
		catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
		{
			Log.Warn($"{plugin.Id} {hook.Event} hook could not start: {e.Message}");
			return HookOutput.Proceed;
		}
		if (process is null)
			return HookOutput.Proceed;
		using (process)
		{
			var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
			var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
			try
			{
				await process.StandardInput.WriteAsync(InputJson(input).ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).AsMemory(), ct).ConfigureAwait(false);
				process.StandardInput.Close();
			}
			catch (IOException)
			{
				// The command ended without reading its input.
			}
			try
			{
				await process.WaitForExitAsync(ct).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				try
				{
					process.Kill(entireProcessTree: true);
				}
				catch (InvalidOperationException)
				{
				}
				Log.Warn($"{plugin.Id} {hook.Event} hook did not finish in {hook.TimeoutSeconds} s and was stopped");
				throw;
			}
			var stdout = await output.ConfigureAwait(false);
			var stderr = await error.ConfigureAwait(false);
			if (process.ExitCode is not (0 or 2))
				Log.Warn($"{plugin.Id} {hook.Event} hook exited with {process.ExitCode}: {stderr.Trim()}");
			return Interpret(hook.Event, process.ExitCode, stdout, stderr);
		}
	}
#endif
}
