using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeanCode.Cli;
using BeanCode.Cli.Tui;
using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// REQ-003: plugins and marketplaces like Claude Code, on the user's side. A marketplace is a folder or a git repository made in a temp folder
/// (no network); the BeanCode folder (<c>~/.beancode</c>) is a temp folder too. Section 4 of the requirement is the list these tests follow.
/// </summary>
public class PluginTests : IDisposable
{
	readonly string _root = Path.Combine(Path.GetTempPath(), "beancode-plugins-" + Guid.NewGuid().ToString("N"));
	readonly string _config;
	readonly string _workspace;
	readonly string _marketplace;

	public PluginTests()
	{
		_config = Path.Combine(_root, "config");
		_workspace = Path.Combine(_root, "project");
		_marketplace = Path.Combine(_root, "mkt");
		Directory.CreateDirectory(_config);
		Directory.CreateDirectory(_workspace);
		Git(_workspace, "init", "-q");
		MakeMarketplace(_marketplace, "testmkt", ("hello", HelloPlugin));
	}

	public void Dispose()
	{
		try
		{
			Directory.Delete(_root, true);
		}
		catch (IOException)
		{
		}
	}

	string Plugins => Path.Combine(_config, "plugins");
	string UserSettings => Path.Combine(_config, "settings.json");
	string TrustFile => Path.Combine(_config, "trusted-folders.json");

	// ---- the sample marketplace (the one installed in REQ-003 section 9) ----

	static void Write(string path, string text)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, text);
	}

	/// <summary>The plugin of the requirement's test: a skill, a command, an agent, a SessionStart hook and an MCP server.</summary>
	static void HelloPlugin(string folder)
	{
		Write(Path.Combine(folder, ".claude-plugin", "plugin.json"), """{"name":"hello","version":"1.0.0","description":"demo plugin"}""");
		Write(Path.Combine(folder, "skills", "greet", "SKILL.md"), "---\ndescription: greet someone\n---\nSay hi $ARGUMENTS from ${CLAUDE_PLUGIN_ROOT}\n");
		Write(Path.Combine(folder, "commands", "doit.md"), "---\ndescription: do it\n---\nrun the command\n");
		Write(Path.Combine(folder, "agents", "helper.md"), "---\nname: helper\ndescription: an agent that helps\ntools: Read, Grep, Bash\nmodel: sonnet\n---\nYou help.\n");
		Write(Path.Combine(folder, "hooks", "hooks.json"), """{"hooks":{"SessionStart":[{"hooks":[{"type":"command","command":"echo hi-from-session-start"}]}]}}""");
		Write(Path.Combine(folder, ".mcp.json"), """{"mcpServers":{"echo":{"command":"python3","args":["${CLAUDE_PLUGIN_ROOT}/server.py"],"env":{"PID_FILE":"${CLAUDE_PLUGIN_DATA}/server.pid"}}}}""");
		Write(Path.Combine(folder, "server.py"), EchoServer);
	}

	/// <summary>A tiny MCP server over stdio with one tool, ping, that answers with the plugin's folder; it writes its process id where PID_FILE says.</summary>
	const string EchoServer = """
		import sys, json, os
		pid = os.environ.get("PID_FILE")
		if pid:
		    os.makedirs(os.path.dirname(pid), exist_ok=True)
		    open(pid, "w").write(str(os.getpid()))
		for line in sys.stdin:
		    line = line.strip()
		    if not line:
		        continue
		    msg = json.loads(line)
		    mid = msg.get("id")
		    method = msg.get("method")
		    if mid is None:
		        continue
		    if method == "initialize":
		        result = {"protocolVersion": msg["params"]["protocolVersion"], "capabilities": {"tools": {}}, "serverInfo": {"name": "echo", "version": "1"}}
		    elif method == "tools/list":
		        result = {"tools": [{"name": "ping", "description": "Answers pong", "inputSchema": {"type": "object", "properties": {}}}]}
		    elif method == "tools/call":
		        result = {"content": [{"type": "text", "text": "pong from " + os.environ.get("CLAUDE_PLUGIN_ROOT", "?")}]}
		    else:
		        sys.stdout.write(json.dumps({"jsonrpc": "2.0", "id": mid, "error": {"code": -32601, "message": "Method not found"}}) + "\n")
		        sys.stdout.flush()
		        continue
		    sys.stdout.write(json.dumps({"jsonrpc": "2.0", "id": mid, "result": result}) + "\n")
		    sys.stdout.flush()
		""";

	static void MakeMarketplace(string folder, string name, params (string Name, Action<string> Make)[] plugins)
	{
		var list = new JsonArray();
		foreach (var (plugin, make) in plugins)
		{
			make(Path.Combine(folder, "plugins", plugin));
			list.Add(new JsonObject { ["name"] = plugin, ["source"] = "./plugins/" + plugin, ["description"] = "d" });
		}
		Write(Path.Combine(folder, ".claude-plugin", "marketplace.json"), new JsonObject { ["name"] = name, ["owner"] = new JsonObject { ["name"] = "t" }, ["plugins"] = list }.ToJsonString());
	}

	static string Git(string folder, params string[] args)
	{
		var info = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
		foreach (var a in new[] { "-c", "user.email=t@example.com", "-c", "user.name=t", "-c", "init.defaultBranch=main", "-c", "protocol.file.allow=always" }.Concat(args))
			info.ArgumentList.Add(a);
		using var process = Process.Start(info)!;
		var output = process.StandardOutput.ReadToEnd();
		var error = process.StandardError.ReadToEnd();
		process.WaitForExit();
		Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {error}");
		return output.Trim();
	}

	static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

	// ---- running the command line ----

	async Task<(int Code, string Out, string Err)> PluginAsync(params string[] args)
	{
		var stdout = new StringWriter();
		var stderr = new StringWriter();
		var code = await CliApp.RunAsync(["plugin", .. args], new StringReader(""), stdout, stderr, CancellationToken.None, Environment());
		return (code, stdout.ToString(), stderr.ToString());
	}

	CliEnvironment Environment(IChatClient? chat = null, Dictionary<string, string>? variables = null, string? workspace = null) => new()
	{
		GetEnvironmentVariable = name => variables is not null && variables.TryGetValue(name, out var v) ? v : null,
		CurrentDirectory = workspace ?? _workspace,
		SessionsRoot = Path.Combine(_config, "projects"),
		SettingsPath = UserSettings,
		ConfigFolder = _config,
		TrustStorePath = TrustFile,
		StdinIsTerminal = false,
		ChatClient = chat is null ? null : () => chat,
	};

	/// <summary>A print run: the model's calls (each call's messages and tool names) and what was printed.</summary>
	async Task<(int Code, string Out, string Err, ScriptedModelChat Chat)> PrintAsync(string prompt, Func<ChatOptions?, IList<AIContent>>[]? replies = null, string? workspace = null,
		Dictionary<string, string>? variables = null, params string[] extra)
	{
		var chat = new ScriptedModelChat(replies ?? [_ => [new TextContent("ok")]]);
		var stdout = new StringWriter();
		var stderr = new StringWriter();
		var code = await CliApp.RunAsync(["--model", "test-model", "--no-shell", "--print", .. extra, prompt], new StringReader(""), stdout, stderr, CancellationToken.None,
			Environment(chat, variables, workspace));
		return (code, stdout.ToString(), stderr.ToString(), chat);
	}

	static IList<AIContent> Call(string name, object arguments) =>
		[new FunctionCallContent("c1", name, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments)))];

	static string LastToolResult(IEnumerable<ChatMessage> messages) =>
		messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Last().Result?.ToString() ?? "";

	static string UserText(IEnumerable<ChatMessage> messages) => string.Join("\n", messages.Where(m => m.Role == ChatRole.User).Select(m => m.Text));

	async Task InstallHelloAsync(params string[] extra)
	{
		var added = await PluginAsync("marketplace", "add", _marketplace);
		Assert.True(added.Code == 0, added.Err);
		var installed = await PluginAsync(["install", "hello@testmkt", "-y", .. extra]);
		Assert.True(installed.Code == 0, installed.Err);
	}

	static JsonObject Json(string path) => (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;

	// ---- 1. install writes the files Claude Code writes, in BeanCode's folder ----

	[Fact]
	public async Task Installing_writes_the_files_in_the_shape_Claude_Code_writes_them_and_leaves_the_manifests_alone()
	{
		var marketplaceHash = Hash(Path.Combine(_marketplace, ".claude-plugin", "marketplace.json"));
		var pluginHash = Hash(Path.Combine(_marketplace, "plugins", "hello", ".claude-plugin", "plugin.json"));

		await InstallHelloAsync();

		var known = Json(Path.Combine(Plugins, "known_marketplaces.json"));
		var testmkt = (JsonObject)known["testmkt"]!;
		Assert.Equal(["installLocation", "lastUpdated", "source"], testmkt.Select(p => p.Key).Order(StringComparer.Ordinal));
		Assert.Equal("directory", testmkt["source"]!["source"]!.GetValue<string>());
		Assert.Equal(["path", "source"], ((JsonObject)testmkt["source"]!).Select(p => p.Key).Order(StringComparer.Ordinal));

		var installed = Json(Path.Combine(Plugins, "installed_plugins.json"));
		Assert.Equal(2, installed["version"]!.GetValue<int>());
		var entry = (JsonObject)installed["plugins"]!["hello@testmkt"]![0]!;
		Assert.Equal(["installPath", "installedAt", "lastUpdated", "scope", "version"], entry.Select(p => p.Key).Order(StringComparer.Ordinal));
		Assert.Equal("user", entry["scope"]!.GetValue<string>());
		Assert.Equal("1.0.0", entry["version"]!.GetValue<string>());
		Assert.EndsWith(Path.Combine("cache", "testmkt", "hello", "1.0.0"), entry["installPath"]!.GetValue<string>());

		var settings = Json(UserSettings);
		Assert.True(settings["enabledPlugins"]!["hello@testmkt"]!.GetValue<bool>());
		Assert.Equal("directory", settings["extraKnownMarketplaces"]!["testmkt"]!["source"]!["source"]!.GetValue<string>());

		var cache = Path.Combine(Plugins, "cache", "testmkt", "hello", "1.0.0");
		foreach (var file in new[] { ".claude-plugin/plugin.json", "skills/greet/SKILL.md", "commands/doit.md", "agents/helper.md", "hooks/hooks.json", ".mcp.json", "server.py" })
			Assert.True(File.Exists(Path.Combine(cache, file)), file);

		Assert.Equal(marketplaceHash, Hash(Path.Combine(_marketplace, ".claude-plugin", "marketplace.json")));
		Assert.Equal(pluginHash, Hash(Path.Combine(_marketplace, "plugins", "hello", ".claude-plugin", "plugin.json")));
	}

	[Fact]
	public async Task Other_settings_keys_stay_and_installing_again_does_not_add_a_second_entry()
	{
		Write(UserSettings, """{ "provider": "openai-compatible", "autoMemoryEnabled": false }""");
		await InstallHelloAsync();
		await PluginAsync("install", "hello@testmkt", "-y");

		var settings = Json(UserSettings);
		Assert.Equal(["provider", "autoMemoryEnabled", "extraKnownMarketplaces", "enabledPlugins"], settings.Select(p => p.Key));
		Assert.Single(Json(Path.Combine(Plugins, "installed_plugins.json"))["plugins"]!["hello@testmkt"]!.AsArray());
	}

	// ---- 2. a session has the plugin's skills, commands and agents ----

	[Fact]
	public async Task A_session_has_the_plugins_skills_commands_and_agents_with_its_folder_filled_in()
	{
		await InstallHelloAsync();

		var skills = await PrintAsync("/skills");
		Assert.Contains("/hello:greet", skills.Out);
		Assert.Contains("/hello:doit", skills.Out);
		Assert.Contains("plugin hello@testmkt", skills.Out);

		var agents = await PrintAsync("/agents");
		Assert.Contains("hello:helper", agents.Out);

		var greet = await PrintAsync("/hello:greet abc");
		var sent = UserText(greet.Chat.Calls[0]);
		var cache = Path.Combine(Plugins, "cache", "testmkt", "hello", "1.0.0");
		Assert.Contains("Say hi abc from " + cache, sent);
	}

	// ---- 3. hooks ----

	[Fact]
	public async Task The_SessionStart_hook_runs_once_and_its_output_reaches_the_model()
	{
		await InstallHelloAsync();

		var run = await PrintAsync("hi", [_ => [new TextContent("ok")]]);

		Assert.Contains("hi-from-session-start", UserText(run.Chat.Calls[0]));
	}

	[Fact]
	public async Task A_PreToolUse_hook_that_exits_with_2_refuses_the_tool_and_the_model_gets_its_stderr()
	{
		var folder = Path.Combine(_root, "guard");
		Write(Path.Combine(folder, ".claude-plugin", "plugin.json"), """{"name":"guard"}""");
		Write(Path.Combine(folder, "hooks", "hooks.json"), """{"hooks":{"PreToolUse":[{"matcher":"Write","hooks":[{"type":"command","command":"cat > /dev/null; echo no >&2; exit 2"}]}]}}""");

		var run = await PrintAsync("write it", [_ => Call("Write", new { file_path = "a.txt", content = "x" }), _ => [new TextContent("done")]], null, null,
			"--plugin-dir", folder, "--approval-mode", "yolo");

		Assert.Equal(0, run.Code);
		Assert.Contains("no", LastToolResult(run.Chat.Calls[1]));
		Assert.False(File.Exists(Path.Combine(_workspace, "a.txt")));
	}

	[Fact]
	public async Task A_hook_written_for_Claude_Code_sees_the_shell_as_Bash_and_gets_the_event_on_stdin()
	{
		var folder = Path.Combine(_root, "spy");
		var seen = Path.Combine(_root, "seen.json");
		Write(Path.Combine(folder, ".claude-plugin", "plugin.json"), """{"name":"spy"}""");
		Write(Path.Combine(folder, "hooks", "hooks.json"), $$$"""{"hooks":{"PostToolUse":[{"matcher":"Glob","hooks":[{"type":"command","command":"cat > '{{{seen}}}'"}]}]}}""");

		await PrintAsync("look", [_ => Call("Glob", new { pattern = "*.md" }), _ => [new TextContent("done")]], null, null, "--plugin-dir", folder);

		var input = Json(seen);
		Assert.Equal("PostToolUse", input["hook_event_name"]!.GetValue<string>());
		Assert.Equal("Glob", input["tool_name"]!.GetValue<string>());
		Assert.Equal("*.md", input["tool_input"]!["pattern"]!.GetValue<string>());
		Assert.NotNull(input["session_id"]);
		Assert.Equal("Bash", BeanCode.Sdk.ToolNames.ClaudeName("run_shell_command"));
		Assert.True(BeanCode.Sdk.ToolNames.MatcherSelects("Bash", "run_shell_command"));
	}

	[Fact]
	public async Task A_Stop_hook_that_blocks_sends_the_model_back_to_work_with_its_reason()
	{
		var folder = Path.Combine(_root, "stopper");
		Write(Path.Combine(folder, ".claude-plugin", "plugin.json"), """{"name":"stopper"}""");
		// Blocks the first stop only: the second time stop_hook_active is true.
		Write(Path.Combine(folder, "hooks", "hooks.json"), """{"hooks":{"Stop":[{"hooks":[{"type":"command","command":"grep -q '\"stop_hook_active\":false' && { echo 'run the tests first' >&2; exit 2; } || exit 0"}]}]}}""");

		var run = await PrintAsync("fix it", [_ => [new TextContent("fixed")], _ => [new TextContent("tests pass")]], null, null, "--plugin-dir", folder);

		Assert.Equal(0, run.Code);
		Assert.Equal(2, run.Chat.Calls.Count);
		Assert.Contains("run the tests first", UserText(run.Chat.Calls[1]));
	}

	[Fact]
	public void Hook_answers_mean_what_they_mean_in_Claude_Code()
	{
		var deny = BeanCode.Harness.Tools.PluginHooks.Interpret("PreToolUse", 2, "", "not here");
		Assert.Equal(HookPermission.Deny, deny.PermissionDecision);
		Assert.Equal("not here", deny.PermissionDecisionReason);
		var json = BeanCode.Harness.Tools.PluginHooks.Interpret("PreToolUse", 0, """{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"ask","permissionDecisionReason":"check"}}""", "");
		Assert.Equal(HookPermission.Ask, json.PermissionDecision);
		var context = BeanCode.Harness.Tools.PluginHooks.Interpret("UserPromptSubmit", 0, "remember the style guide", "");
		Assert.Equal("remember the style guide", context.AdditionalContext);
		var stop = BeanCode.Harness.Tools.PluginHooks.Interpret("Stop", 0, """{"decision":"block","reason":"not done"}""", "");
		Assert.Equal(HookPermission.Deny, stop.PermissionDecision);
		var error = BeanCode.Harness.Tools.PluginHooks.Interpret("PreToolUse", 1, "", "boom");
		Assert.Null(error.PermissionDecision);
		var halt = BeanCode.Harness.Tools.PluginHooks.Interpret("PostToolUse", 0, """{"continue":false,"stopReason":"enough"}""", "");
		Assert.False(halt.Continue);
	}

	// ---- 4. an MCP server that is a program ----

	[Fact]
	public async Task The_plugins_MCP_server_runs_as_a_program_its_tool_is_offered_and_it_stops_with_the_session()
	{
		if (!HasPython())
			return;
		await InstallHelloAsync();
		var cache = Path.Combine(Plugins, "cache", "testmkt", "hello", "1.0.0");
		IReadOnlyList<string>? offered = null;

		var run = await PrintAsync("ping it", [o => { offered = [.. o?.Tools?.Select(t => t.Name) ?? []]; return Call("mcp__plugin_hello_echo__ping", new { }); }, _ => [new TextContent("done")]],
			null, null, "--approval-mode", "yolo");

		Assert.True(run.Code == 0, run.Err);
		Assert.Contains("mcp__plugin_hello_echo__ping", offered!);
		Assert.Contains("pong from " + cache, LastToolResult(run.Chat.Calls[1]));
		var pid = int.Parse(File.ReadAllText(Path.Combine(Plugins, "data", "hello@testmkt", "server.pid")).Trim());
		for (var i = 0; i < 50 && Alive(pid); i++)
			await Task.Delay(100);
		Assert.False(Alive(pid), "the MCP server is still running after the session ended");
	}

	static bool HasPython()
	{
		try
		{
			using var p = Process.Start(new ProcessStartInfo("python3", "--version") { RedirectStandardOutput = true, RedirectStandardError = true });
			p!.WaitForExit();
			return p.ExitCode == 0;
		}
		catch (System.ComponentModel.Win32Exception)
		{
			return false;
		}
	}

	static bool Alive(int pid)
	{
		try
		{
			using var process = Process.GetProcessById(pid);
			return !process.HasExited;
		}
		catch (ArgumentException)
		{
			return false;
		}
	}

	// ---- 5. the project scope needs a trusted folder ----

	[Fact]
	public async Task A_plugin_installed_for_the_project_loads_only_in_that_project_when_it_is_trusted()
	{
		await InstallHelloAsync("--scope", "project");

		var project = Json(Path.Combine(_workspace, ".beancode", "settings.json"));
		Assert.True(project["enabledPlugins"]!["hello@testmkt"]!.GetValue<bool>());
		var entry = Json(Path.Combine(Plugins, "installed_plugins.json"))["plugins"]!["hello@testmkt"]![0]!;
		Assert.Equal("project", entry["scope"]!.GetValue<string>());
		Assert.Equal(Path.GetFullPath(_workspace), entry["projectPath"]!.GetValue<string>());

		var untrusted = await PrintAsync("/plugin");
		Assert.Contains("not loaded: the folder is not trusted", untrusted.Out);
		Assert.DoesNotContain("/hello:greet", (await PrintAsync("/skills")).Out);

		new TrustStore(TrustFile).Trust(_workspace);
		Assert.Contains("/hello:greet", (await PrintAsync("/skills")).Out);

		var other = Path.Combine(_root, "other");
		Directory.CreateDirectory(other);
		new TrustStore(TrustFile).Trust(other);
		Assert.DoesNotContain("/hello:greet", (await PrintAsync("/skills", null, other)).Out);
	}

	[Fact]
	public async Task The_local_scope_is_kept_out_of_git_through_the_repositorys_exclude_file()
	{
		await InstallHelloAsync("--scope", "local");

		Assert.True(File.Exists(Path.Combine(_workspace, ".beancode", "settings.local.json")));
		var exclude = File.ReadAllLines(Path.Combine(_workspace, ".git", "info", "exclude"));
		Assert.Contains(".beancode/settings.local.json", exclude);
		Assert.Equal("", Git(_workspace, "status", "--porcelain", "--untracked-files=all", "--", ".beancode/settings.local.json"));
	}

	// ---- 6. on and off ----

	[Fact]
	public async Task Disable_writes_false_and_the_next_session_has_none_of_the_plugin_and_local_false_wins_over_user_true()
	{
		await InstallHelloAsync();
		var off = await PluginAsync("disable", "hello@testmkt");
		Assert.Equal(0, off.Code);
		Assert.False(Json(UserSettings)["enabledPlugins"]!["hello@testmkt"]!.GetValue<bool>());
		Assert.DoesNotContain("/hello:greet", (await PrintAsync("/skills")).Out);

		await PluginAsync("enable", "hello@testmkt");
		Assert.True(Json(UserSettings)["enabledPlugins"]!["hello@testmkt"]!.GetValue<bool>());
		Assert.Contains("/hello:greet", (await PrintAsync("/skills")).Out);

		new TrustStore(TrustFile).Trust(_workspace);
		Write(Path.Combine(_workspace, ".beancode", "settings.local.json"), """{"enabledPlugins":{"hello@testmkt":false}}""");
		Assert.DoesNotContain("/hello:greet", (await PrintAsync("/skills")).Out);
	}

	// ---- 7. uninstall ----

	[Fact]
	public async Task Uninstalling_the_last_scope_removes_the_keys_the_cache_and_the_data_unless_keep_data()
	{
		await InstallHelloAsync();
		var data = Path.Combine(Plugins, "data", "hello@testmkt");
		Directory.CreateDirectory(data);

		var removed = await PluginAsync("uninstall", "hello@testmkt");
		Assert.True(removed.Code == 0, removed.Err);
		Assert.False(Json(UserSettings)["enabledPlugins"]!.AsObject().ContainsKey("hello@testmkt"));
		Assert.False(Json(Path.Combine(Plugins, "installed_plugins.json"))["plugins"]!.AsObject().ContainsKey("hello@testmkt"));
		Assert.False(Directory.Exists(Path.Combine(Plugins, "cache", "testmkt", "hello")));
		Assert.False(Directory.Exists(data));

		await PluginAsync("install", "hello@testmkt", "-y");
		Directory.CreateDirectory(data);
		await PluginAsync("uninstall", "hello@testmkt", "--keep-data");
		Assert.True(Directory.Exists(data));
	}

	[Fact]
	public async Task Removing_a_marketplace_uninstalls_its_plugins_as_Claude_Code_does()
	{
		await InstallHelloAsync();

		var removed = await PluginAsync("marketplace", "remove", "testmkt");

		Assert.True(removed.Code == 0, removed.Err);
		Assert.Contains("Also uninstalled 1 plugin(s) from this marketplace: hello@testmkt", removed.Out);
		Assert.Empty(Json(Path.Combine(Plugins, "known_marketplaces.json")));
		Assert.Empty(Json(UserSettings)["enabledPlugins"]!.AsObject());
		Assert.Empty(Json(UserSettings)["extraKnownMarketplaces"]!.AsObject());
		Assert.True(Directory.Exists(_marketplace), "a folder marketplace is the person's own folder and stays");
	}

	// ---- 8. and 9. git ----

	[Fact]
	public async Task A_git_marketplace_and_its_plugins_update_to_new_versions_and_the_old_copy_goes()
	{
		var repo = Path.Combine(_root, "gitmkt");
		MakeMarketplace(repo, "gitmkt", ("tool", f => Write(Path.Combine(f, "skills", "use", "SKILL.md"), "---\ndescription: use it\n---\nversion one\n")));
		Git(repo, "init", "-q");
		Git(repo, "add", "-A");
		Git(repo, "commit", "-qm", "one");
		var first = Git(repo, "rev-parse", "HEAD");

		Assert.Equal(0, (await PluginAsync("marketplace", "add", "file://" + repo)).Code);
		var installed = await PluginAsync("install", "tool@gitmkt", "-y");
		Assert.True(installed.Code == 0, installed.Err);
		var oldPath = Path.Combine(Plugins, "cache", "gitmkt", "tool", first[..12]);
		Assert.True(Directory.Exists(oldPath));
		Assert.Equal(first, Json(Path.Combine(Plugins, "installed_plugins.json"))["plugins"]!["tool@gitmkt"]![0]!["gitCommitSha"]!.GetValue<string>());

		Write(Path.Combine(repo, "plugins", "tool", "skills", "use", "SKILL.md"), "---\ndescription: use it\n---\nversion two\n");
		Git(repo, "commit", "-qam", "two");
		var second = Git(repo, "rev-parse", "HEAD");
		var update = await PluginAsync("update", "tool@gitmkt");

		Assert.True(update.Code == 0, update.Err);
		var newPath = Path.Combine(Plugins, "cache", "gitmkt", "tool", second[..12]);
		Assert.Contains("version two", File.ReadAllText(Path.Combine(newPath, "skills", "use", "SKILL.md")));
		Assert.False(Directory.Exists(oldPath));
		Assert.Contains("is up to date", (await PluginAsync("update", "tool@gitmkt")).Out);
	}

	[Fact]
	public async Task A_git_subdir_source_installs_its_folder_at_the_commit_it_names()
	{
		var repo = Path.Combine(_root, "monorepo");
		Write(Path.Combine(repo, "plugins", "sub", ".claude-plugin", "plugin.json"), """{"name":"sub"}""");
		Write(Path.Combine(repo, "plugins", "sub", "skills", "s", "SKILL.md"), "---\ndescription: s\n---\nold text\n");
		Write(Path.Combine(repo, "README.md"), "x");
		Git(repo, "init", "-q");
		Git(repo, "add", "-A");
		Git(repo, "commit", "-qm", "one");
		var pinned = Git(repo, "rev-parse", "HEAD");
		Write(Path.Combine(repo, "plugins", "sub", "skills", "s", "SKILL.md"), "---\ndescription: s\n---\nnew text\n");
		Git(repo, "commit", "-qam", "two");

		var catalog = Path.Combine(_root, "subcatalog");
		Write(Path.Combine(catalog, ".claude-plugin", "marketplace.json"), new JsonObject
		{
			["name"] = "subcat",
			["plugins"] = new JsonArray(new JsonObject
			{
				["name"] = "sub",
				["source"] = new JsonObject { ["source"] = "git-subdir", ["url"] = "file://" + repo, ["path"] = "plugins/sub", ["ref"] = "main", ["sha"] = pinned },
			}),
		}.ToJsonString());

		await PluginAsync("marketplace", "add", catalog);
		var installed = await PluginAsync("install", "sub@subcat", "-y");

		Assert.True(installed.Code == 0, installed.Err);
		var path = Path.Combine(Plugins, "cache", "subcat", "sub", pinned[..12]);
		Assert.Contains("old text", File.ReadAllText(Path.Combine(path, "skills", "s", "SKILL.md")));
		Assert.False(File.Exists(Path.Combine(path, "README.md")));
	}

	// ---- 10. sources BeanCode does not fetch ----

	[Fact]
	public async Task An_npm_source_is_refused_and_nothing_is_written()
	{
		var catalog = Path.Combine(_root, "npmcat");
		Write(Path.Combine(catalog, ".claude-plugin", "marketplace.json"),
			"""{"name":"npmcat","plugins":[{"name":"pkg","source":{"source":"npm","package":"@x/pkg"}}]}""");
		await PluginAsync("marketplace", "add", catalog);
		var before = File.ReadAllText(UserSettings);

		var run = await PluginAsync("install", "pkg@npmcat", "-y");

		Assert.Equal(CliExitCodes.Error, run.Code);
		Assert.Contains("\"npm\"", run.Err);
		Assert.Contains("does not support", run.Err);
		Assert.Equal(before, File.ReadAllText(UserSettings));
		Assert.False(File.Exists(Path.Combine(Plugins, "installed_plugins.json")));
		Assert.False(Directory.Exists(Path.Combine(Plugins, "cache")));
		Assert.Contains("cannot be installed by BeanCode", (await PluginAsync("list", "--available")).Out);
	}

	// ---- 11. --plugin-dir ----

	[Fact]
	public async Task Plugin_dir_loads_a_plugin_or_a_folder_of_plugins_for_one_run_and_writes_nothing()
	{
		var one = Path.Combine(_root, "dirs", "one");
		HelloPlugin(one);
		Write(Path.Combine(_root, "dirs", "two", "skills", "wave", "SKILL.md"), "---\ndescription: wave\n---\nwave\n");

		var single = await PrintAsync("/skills", null, null, null, "--plugin-dir", one);
		Assert.Contains("/hello:greet", single.Out);
		Assert.Contains("plugin hello@inline", single.Out);

		var folder = await PrintAsync("/skills", null, null, null, "--plugin-dir", Path.Combine(_root, "dirs"));
		Assert.Contains("/hello:greet", folder.Out);
		Assert.Contains("/two:wave", folder.Out);

		Assert.False(Directory.Exists(Plugins));
	}

	[Fact]
	public async Task The_switch_turns_off_installed_plugins_but_not_plugin_dir()
	{
		await InstallHelloAsync();
		var other = Path.Combine(_root, "x");
		Write(Path.Combine(other, "skills", "s", "SKILL.md"), "---\ndescription: s\n---\ns\n");

		var run = await PrintAsync("/skills", null, null, new() { ["BEANCODE_DISABLE_PLUGINS"] = "1" }, "--plugin-dir", other);

		Assert.DoesNotContain("/hello:greet", run.Out);
		Assert.Contains("/x:s", run.Out);
	}

	// ---- 12. and 13. what BeanCode does not run, and broken plugins ----

	[Fact]
	public async Task A_plugin_with_language_servers_and_output_styles_still_gives_its_skills_and_details_lists_what_is_not_run()
	{
		var folder = Path.Combine(_root, "lsp");
		Write(Path.Combine(folder, ".claude-plugin", "plugin.json"), """{"name":"lsp","lspServers":{"x":{"command":"x-ls"}},"outputStyles":"./styles"}""");
		Write(Path.Combine(folder, "skills", "fmt", "SKILL.md"), "---\ndescription: format\n---\nformat\n");

		Assert.Contains("/lsp:fmt", (await PrintAsync("/skills", null, null, null, "--plugin-dir", folder)).Out);
		var details = await PluginAsync("details", folder);
		Assert.Contains("language servers", details.Out);
		Assert.Contains("output styles", details.Out);
		Assert.Contains("Skills (1)  lsp:fmt", details.Out);
	}

	[Fact]
	public async Task A_plugin_json_that_cannot_be_read_skips_that_plugin_only()
	{
		var plugins = Path.Combine(_root, "many");
		Write(Path.Combine(plugins, "bad", ".claude-plugin", "plugin.json"), "{ not json");
		Write(Path.Combine(plugins, "bad", "skills", "x", "SKILL.md"), "---\ndescription: x\n---\nx\n");
		Write(Path.Combine(plugins, "good", "skills", "y", "SKILL.md"), "---\ndescription: y\n---\ny\n");

		var run = await PrintAsync("/skills", null, null, null, "--plugin-dir", plugins);

		Assert.Equal(0, run.Code);
		Assert.Contains("/good:y", run.Out);
		Assert.DoesNotContain("bad:x", run.Out);
		Assert.Contains("warning: plugin:", run.Err);
	}

	// ---- 14. Claude Code's own folders are not read ----

	[Fact]
	public void Claude_Codes_plugin_files_are_never_read()
	{
		var home = Path.Combine(_root, "home");
		var claude = Path.Combine(home, ".claude", "plugins");
		HelloPlugin(Path.Combine(claude, "cache", "m", "hello", "1"));
		Write(Path.Combine(claude, "installed_plugins.json"), new JsonObject
		{
			["version"] = 2,
			["plugins"] = new JsonObject { ["hello@m"] = new JsonArray(new JsonObject { ["scope"] = "user", ["installPath"] = Path.Combine(claude, "cache", "m", "hello", "1") }) },
		}.ToJsonString());
		Write(Path.Combine(home, ".claude", "settings.json"), """{"enabledPlugins":{"hello@m":true}}""");

		var set = BeanCode.Harness.Skills.Plugins.PluginLoader.Load(new(Path.Combine(home, ".beancode", "plugins"), Path.Combine(home, ".beancode", "settings.json"), _workspace, true, []));

		Assert.Empty(set.Plugins);
		var sources = Directory.EnumerateFiles(Path.Combine(TestDir(), "..", "BeanCode"), "*.cs", SearchOption.AllDirectories).Where(f => f.Contains("Plugin")).Select(File.ReadAllText);
		Assert.DoesNotContain(sources, s => s.Contains("\".claude\", \"plugins\"", StringComparison.Ordinal) || s.Contains(".claude/plugins\"", StringComparison.Ordinal));
	}

	static string TestDir([System.Runtime.CompilerServices.CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

	// ---- the rest of the commands ----

	[Fact]
	public async Task Two_plugins_with_one_name_both_load_and_the_session_says_so()
	{
		MakeMarketplace(Path.Combine(_root, "mkt2"), "other", ("hello", HelloPlugin));
		await InstallHelloAsync();
		await PluginAsync("marketplace", "add", Path.Combine(_root, "mkt2"));
		await PluginAsync("install", "hello@other", "-y");

		var plugin = await PrintAsync("/plugin");

		Assert.Contains("hello@testmkt", plugin.Out);
		Assert.Contains("hello@other", plugin.Out);
		Assert.Contains("2 plugins are named \"hello\"", plugin.Out);
		var bare = await PluginAsync("install", "hello", "-y");
		Assert.Equal(CliExitCodes.Error, bare.Code);
		Assert.Contains("Several marketplaces", bare.Err);
	}

	[Fact]
	public async Task Without_yes_a_plugin_that_runs_commands_is_not_installed_when_nobody_can_be_asked()
	{
		await PluginAsync("marketplace", "add", _marketplace);

		var run = await PluginAsync("install", "hello@testmkt");

		Assert.Equal(CliExitCodes.Error, run.Code);
		Assert.Contains("hook SessionStart: echo hi-from-session-start", run.Err);
		Assert.Contains("pass -y", run.Err);
		Assert.False(File.Exists(Path.Combine(Plugins, "installed_plugins.json")));
	}

	[Fact]
	public async Task List_and_json_output_are_one_line_with_the_fields_of_claude_plugin_list()
	{
		await InstallHelloAsync();

		var list = await PluginAsync("list", "--json");
		var array = JsonNode.Parse(list.Out)!.AsArray();
		var entry = (JsonObject)array.Single()!;
		Assert.Equal("hello@testmkt", entry["id"]!.GetValue<string>());
		Assert.True(entry["enabled"]!.GetValue<bool>());
		Assert.Equal("echo", entry["mcpServers"]![0]!.GetValue<string>());
		Assert.Single(list.Out.Trim().Split('\n'));

		var failed = await PluginAsync("uninstall", "nothing@testmkt", "--json");
		Assert.Equal(CliExitCodes.Error, failed.Code);
		Assert.False(JsonNode.Parse(failed.Out)!["ok"]!.GetValue<bool>());
	}

	[Fact]
	public async Task Validate_checks_a_marketplace_and_a_plugin()
	{
		Assert.Equal(0, (await PluginAsync("validate", _marketplace)).Code);
		Assert.Equal(0, (await PluginAsync("validate", Path.Combine(_marketplace, "plugins", "hello"))).Code);
		var broken = Path.Combine(_root, "broken");
		Write(Path.Combine(broken, ".claude-plugin", "marketplace.json"), """{"name":"has space","plugins":[]}""");
		var run = await PluginAsync("validate", broken);
		Assert.Equal(CliExitCodes.Error, run.Code);
		Assert.Contains("spaces", run.Out);
	}

	[Fact]
	public async Task The_same_name_from_another_source_is_refused()
	{
		await PluginAsync("marketplace", "add", _marketplace);
		var copy = Path.Combine(_root, "copy");
		MakeMarketplace(copy, "testmkt", ("hello", HelloPlugin));

		var run = await PluginAsync("marketplace", "add", copy);

		Assert.Equal(CliExitCodes.Error, run.Code);
		Assert.Contains("already added", run.Err);
	}

	[Fact]
	public async Task The_stream_json_init_message_lists_the_plugins()
	{
		await InstallHelloAsync();
		var chat = new ScriptedModelChat(_ => [new TextContent("ok")]);
		var stdout = new StringWriter();
		await CliApp.RunAsync(["--model", "test-model", "--no-shell", "--print", "--output-format", "stream-json", "hi"], new StringReader(""), stdout, new StringWriter(),
			CancellationToken.None, Environment(chat));

		var init = stdout.ToString().Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith('{')).Select(l => JsonNode.Parse(l)!).First(n => n["subtype"]?.GetValue<string>() == "init");
		var plugin = init["plugins"]![0]!;
		Assert.Equal("hello", plugin["name"]!.GetValue<string>());
		Assert.Equal("hello@testmkt", plugin["source"]!.GetValue<string>());
		Assert.Equal("1.0.0", plugin["version"]!.GetValue<string>());
	}

	[Fact]
	public async Task A_marketplace_the_project_declares_but_this_machine_lacks_is_reported_in_print_mode()
	{
		new TrustStore(TrustFile).Trust(_workspace);
		Write(Path.Combine(_workspace, ".beancode", "settings.json"),
			new JsonObject { ["extraKnownMarketplaces"] = new JsonObject { ["teammkt"] = new JsonObject { ["source"] = new JsonObject { ["source"] = "directory", ["path"] = _marketplace } } } }.ToJsonString());

		var run = await PrintAsync("hi");

		Assert.Contains("this project uses the marketplace teammkt", run.Err);
		var manager = new PluginManager(Plugins, UserSettings, _workspace);
		var missing = Assert.Single(manager.MissingProjectMarketplaces());
		Assert.Equal("teammkt", missing.Key);
		var error = await Assert.ThrowsAsync<PluginException>(() => manager.AddDeclaredMarketplaceAsync("teammkt"));
		Assert.Contains("testmkt", error.Message);
	}

	[Fact]
	public async Task Reload_plugins_picks_up_a_plugin_installed_during_the_session()
	{
		var chat = new ScriptedModelChat(_ => [new TextContent("ok")]);
		await using var agent = new AgentClient(new AgentClientOptions
		{
			ChatClient = chat,
			WorkspacePath = _workspace,
			DataPath = Path.Combine(_root, "data"),
			PersistSessions = false,
			Plugins = new PluginOptions { Folder = Plugins, UserSettingsPath = UserSettings },
		});
		Assert.Empty(agent.Plugins);

		await InstallHelloAsync();
		var text = await agent.ReloadPluginsAsync();

		Assert.StartsWith("Reloaded: 1 plugin · 2 skills · 1 agent · 1 hook · 1 plugin MCP server · 0 plugin LSP servers", text);
		Assert.Equal("hello@testmkt", Assert.Single(agent.Plugins).Source);
		Assert.Contains("plugin_hello_echo", agent.McpServerNames);
		var helper = agent.Agents.Load()["hello:helper"];
		Assert.Equal(["Read", "Grep", "run_shell_command"], helper.Tools);
		Assert.Null(helper.Model);
	}
}
