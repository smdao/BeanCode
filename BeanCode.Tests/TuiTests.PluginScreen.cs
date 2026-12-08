using System.Text.Json.Nodes;
using BeanCode.Cli.Tui;
using BeanCode.Sdk;
using Xunit;

namespace BeanCode.Tests;

/// <summary>REQ-003, 3.8: the plugin screen of <c>/plugin</c>, like Claude Code's, on a fake terminal (acceptance criteria 17 to 22).</summary>
public partial class TuiTests
{
	/// <summary>
	/// A marketplace "testmkt" with three plugins: "hello" (a skill and a SessionStart hook), "tools" (a command, an agent and an MCP server) and "broken"
	/// (its plugin.json names an output-styles folder that is not there, which is an error).
	/// </summary>
	static string MakeScreenMarketplace(string folder)
	{
		var market = Path.Combine(folder, "market");
		void Write(string relative, string text)
		{
			var path = Path.Combine(market, relative);
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			File.WriteAllText(path, text);
		}
		Write(".claude-plugin/marketplace.json", """{"name":"testmkt","plugins":[{"name":"hello","source":"./plugins/hello","description":"Says hello"},{"name":"tools","source":"./plugins/tools","description":"Useful tools"},{"name":"broken","source":"./plugins/broken","description":"Has a missing folder"}]}""");
		Write("plugins/hello/.claude-plugin/plugin.json", """{"name":"hello","version":"1.0.0","description":"Says hello"}""");
		Write("plugins/hello/skills/greet/SKILL.md", "---\ndescription: greet\n---\nSay hi\n");
		Write("plugins/hello/hooks/hooks.json", """{"hooks":{"SessionStart":[{"hooks":[{"type":"command","command":"echo hi"}]}]}}""");
		Write("plugins/tools/.claude-plugin/plugin.json", """{"name":"tools","version":"2.0.0","description":"Useful tools","author":{"name":"Lab"}}""");
		Write("plugins/tools/commands/run.md", "---\ndescription: run it\n---\nrun\n");
		Write("plugins/tools/agents/helper.md", "---\nname: helper\ndescription: helps\n---\nhelp\n");
		Write("plugins/tools/.mcp.json", """{"mcpServers":{"srv":{"command":"no-such-program-for-the-test"}}}""");
		Write("plugins/broken/.claude-plugin/plugin.json", """{"name":"broken","version":"0.1.0","outputStyles":"./styles"}""");
		Write("plugins/broken/skills/x/SKILL.md", "---\ndescription: x\n---\nx\n");
		return market;
	}

	/// <summary>A folder with the marketplace added (and <paramref name="install"/> installed for the person) in its own BeanCode folder (<c>.config</c>).</summary>
	static async Task<(string Folder, string Market, PluginManager Manager)> ScreenFolderAsync(bool addMarketplace = true, params string[] install)
	{
		var folder = Path.Combine(Path.GetTempPath(), "beancode-tui-screen-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		var market = MakeScreenMarketplace(folder);
		var manager = new PluginManager(Path.Combine(folder, ".config", "plugins"), Path.Combine(folder, "settings.test.json"), folder);
		if (addMarketplace)
			await manager.AddMarketplaceAsync(market);
		foreach (var id in install)
			await manager.InstallAsync(id);
		return (folder, market, manager);
	}

	static JsonObject ReadJson(string path) => (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;

	[Fact]
	public async Task Plugin_screen_shows_Claude_Codes_tabs_search_and_footer_and_Discover_leaves_out_installed_plugins()
	{
		var (folder, _, _) = await ScreenFolderAsync(true, "hello@testmkt");
		var (run, terminal, _) = StartIn(folder, null, new ScriptedChat(() => Text("ok")));
		try
		{
			await WaitFor(terminal, "for shortcuts");
			await Send(terminal, "/plugin");
			await WaitFor(terminal, "Plugins  Discover   Installed   Built-in   Marketplaces   Errors");
			Assert.Contains("⌕ Search plugins…", terminal.Output);
			Assert.Contains("All 2 · testmkt 2  (ctrl+s to filter by marketplace)", terminal.Output);
			Assert.Contains("[ ] tools", terminal.Output);
			Assert.Contains("[ ] broken", terminal.Output);
			Assert.DoesNotContain("[ ] hello", terminal.Output);
			Assert.Contains("↑/↓ to navigate · ←/→ to switch · Space to toggle · / to search · Enter to select · Esc to close", terminal.Output);

			terminal.Press(KeyKind.Left); // from Discover round to Stats
			await WaitFor(terminal, "Skills loaded this session");
			terminal.Press(KeyKind.Left);
			await WaitFor(terminal, "No plugin or marketplace errors.");
			terminal.Press(KeyKind.Right);
			terminal.Press(KeyKind.Right);
			terminal.Type("/");
			terminal.Type("zzz");
			await WaitFor(terminal, "No plugins match \"zzz\"");
			await WaitFor(terminal, "Esc to clear");
			terminal.Press(KeyKind.Escape);
			terminal.Type(" ");
			await WaitFor(terminal, "i to install 1");
			terminal.Press(KeyKind.Escape);
			terminal.Press(KeyKind.CtrlD);
			await run.WaitAsync(TimeSpan.FromSeconds(30));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task Installing_from_a_plugins_page_closes_the_screen_and_the_plugin_is_on_at_once()
	{
		var (folder, _, _) = await ScreenFolderAsync();
		var (run, terminal, _) = StartIn(folder, null, new ScriptedChat(() => Text("ok")));
		try
		{
			await WaitFor(terminal, "for shortcuts");
			await Send(terminal, "/plugin");
			await WaitFor(terminal, "Search plugins…");
			terminal.Type("/");
			terminal.Type("tools");
			terminal.Press(KeyKind.Down);
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "Will install:");
			Assert.Contains("● Commands: run", terminal.Output);
			Assert.Contains("● Agents: helper", terminal.Output);
			Assert.Contains("● MCP servers: srv", terminal.Output);
			Assert.Contains("Author:       Lab", terminal.Output);
			Assert.Contains("⚠ Plugins can run code on your computer", terminal.Output);
			Assert.Contains("Install for all collaborators on this repository (project scope)", terminal.Output);
			terminal.Press(KeyKind.Enter); // Install for you (user scope)
			await WaitFor(terminal, "✓ Installed tools. Plugin is now active.");
			await Send(terminal, "/skills");
			await WaitFor(terminal, "/tools:run");
			terminal.Press(KeyKind.CtrlD);
			await run.WaitAsync(TimeSpan.FromSeconds(30));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task Space_turns_a_plugin_off_in_place_and_closing_the_screen_reloads_the_plugins()
	{
		var (folder, _, _) = await ScreenFolderAsync(true, "hello@testmkt");
		var (run, terminal, _) = StartIn(folder, null, new ScriptedChat(() => Text("ok")));
		try
		{
			await WaitFor(terminal, "for shortcuts");
			await Send(terminal, "/plugin");
			await WaitFor(terminal, "Search plugins…");
			terminal.Press(KeyKind.Right);
			await WaitFor(terminal, "⌕ Search installed items…");
			await WaitFor(terminal, "f to favorite");
			terminal.Type(" ");
			await WaitFor(terminal, "✔ Turned off hello. Applies when you close this menu.");
			await WaitFor(terminal, "◯ hello");
			await WaitFor(terminal, "off · testmkt");
			terminal.Press(KeyKind.Escape);
			await WaitFor(terminal, "Reloaded: 0 plugins · 0 skills · 0 agents · 0 hooks · 0 plugin MCP servers · 0 plugin LSP servers");
			Assert.False(ReadJson(Path.Combine(folder, "settings.test.json"))["enabledPlugins"]!["hello@testmkt"]!.GetValue<bool>());
			terminal.Press(KeyKind.CtrlD);
			await run.WaitAsync(TimeSpan.FromSeconds(30));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task Favorites_and_turning_off_one_MCP_server_are_kept_like_Claude_Codes()
	{
		var (folder, _, _) = await ScreenFolderAsync(true, "hello@testmkt", "tools@testmkt");
		var (run, terminal, _) = StartIn(folder, null, new ScriptedChat(() => Text("ok")));
		try
		{
			await WaitFor(terminal, "for shortcuts");
			await Send(terminal, "/plugin");
			await WaitFor(terminal, "Search plugins…");
			terminal.Press(KeyKind.Right);
			await WaitFor(terminal, "└ srv");
			terminal.Type("f"); // hello is first in the User group
			await WaitFor(terminal, "Added hello to favorites.");
			await WaitFor(terminal, "Favorites");
			var state = ReadJson(Path.Combine(folder, ".config", "plugins", "state.json"));
			Assert.Contains("hello@testmkt", state["favoritePlugins"]!.AsArray().Select(n => n!.GetValue<string>()));

			terminal.Press(KeyKind.Down); // tools
			terminal.Press(KeyKind.Down); // └ srv
			terminal.Type(" ");
			await WaitFor(terminal, "Turned off srv. Applies when you close this menu.");
			state = ReadJson(Path.Combine(folder, ".config", "plugins", "state.json"));
			var project = state["projects"]!.AsObject().Single().Value!;
			Assert.Contains("plugin:tools:srv", project["disabledMcpServers"]!.AsArray().Select(n => n!.GetValue<string>()));
			terminal.Press(KeyKind.Escape);
			await WaitFor(terminal, "0 plugin MCP servers");
			terminal.Press(KeyKind.CtrlD);
			await run.WaitAsync(TimeSpan.FromSeconds(30));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task An_installed_plugins_page_lists_its_parts_and_Uninstall_removes_it()
	{
		var (folder, _, _) = await ScreenFolderAsync(true, "hello@testmkt");
		var (run, terminal, _) = StartIn(folder, null, new ScriptedChat(() => Text("ok")));
		try
		{
			await WaitFor(terminal, "for shortcuts");
			await Send(terminal, "/plugin");
			await WaitFor(terminal, "Search plugins…");
			terminal.Press(KeyKind.Right);
			await WaitFor(terminal, "f to favorite");
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "Installed components:");
			Assert.Contains("Status:       on · last used today", terminal.Output);
			Assert.Contains("Scope:        user", terminal.Output);
			Assert.Contains("Version:      1.0.0", terminal.Output);
			Assert.Contains("● Skills: greet", terminal.Output);
			Assert.Contains("● Hooks: SessionStart", terminal.Output);
			foreach (var option in new[] { "Disable plugin", "Add to favorites", "Mark for update", "Update now", "Uninstall", "Back to plugin list" })
				Assert.Contains(option, terminal.Output);
			for (var i = 0; i < 4; i++)
				terminal.Press(KeyKind.Down);
			terminal.Press(KeyKind.Enter); // Uninstall
			await WaitFor(terminal, "✔ Uninstalled hello. Applies when you close this menu.");
			Assert.False(ReadJson(Path.Combine(folder, ".config", "plugins", "installed_plugins.json"))["plugins"]!.AsObject().ContainsKey("hello@testmkt"));
			terminal.Press(KeyKind.Escape);
			await WaitFor(terminal, "Reloaded: 0 plugins");
			terminal.Press(KeyKind.CtrlD);
			await run.WaitAsync(TimeSpan.FromSeconds(30));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task A_marketplace_is_added_with_the_form_and_removed_from_its_page()
	{
		var (folder, market, _) = await ScreenFolderAsync(addMarketplace: false);
		var (run, terminal, _) = StartIn(folder, null, new ScriptedChat(() => Text("ok")));
		try
		{
			await WaitFor(terminal, "for shortcuts");
			await Send(terminal, "/plugin");
			await WaitFor(terminal, "Search plugins…");
			terminal.Press(KeyKind.Left);
			terminal.Press(KeyKind.Left);
			terminal.Press(KeyKind.Left); // Stats, Errors, then Marketplaces
			await WaitFor(terminal, "+ Add marketplace");
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "Marketplace source");
			Assert.Contains("GitHub:  owner/repo", terminal.Output);
			Assert.Contains("Folder:  ./path/to/marketplace", terminal.Output);
			Assert.Contains("Enter to add · Esc to cancel", terminal.Output);
			terminal.Type(market);
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "✔ Added marketplace testmkt (3 plugins).");
			await WaitFor(terminal, "3 available · 0 installed · updated");
			terminal.Press(KeyKind.Down);
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "Browse plugins (3)");
			Assert.Contains("Available:  3 plugins", terminal.Output);
			terminal.Press(KeyKind.Down);
			terminal.Press(KeyKind.Down);
			terminal.Press(KeyKind.Enter); // Remove marketplace
			await WaitFor(terminal, "✔ Removed marketplace testmkt.");
			Assert.Empty(ReadJson(Path.Combine(folder, ".config", "plugins", "known_marketplaces.json")));
			terminal.Press(KeyKind.Escape);
			terminal.Press(KeyKind.CtrlD);
			await run.WaitAsync(TimeSpan.FromSeconds(30));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task A_plugin_with_a_missing_folder_is_in_Errors_and_resolving_it_uninstalls_it()
	{
		var (folder, _, _) = await ScreenFolderAsync(true, "broken@testmkt");
		var (run, terminal, _) = StartIn(folder, null, new ScriptedChat(() => Text("ok")));
		try
		{
			await WaitFor(terminal, "for shortcuts");
			await Send(terminal, "/plugin");
			await WaitFor(terminal, "Errors (1)");
			terminal.Press(KeyKind.Right);
			await WaitFor(terminal, "Needs attention");
			await WaitFor(terminal, "1 error · testmkt");
			terminal.Press(KeyKind.Left);
			terminal.Press(KeyKind.Left);
			terminal.Press(KeyKind.Left); // Discover, Stats, then Errors
			await WaitFor(terminal, "broken @ testmkt   user");
			await WaitFor(terminal, "output-styles path not found");
			Assert.Contains("Check that the path in your manifest or marketplace config is correct", terminal.Output);
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "Uninstall broken @ testmkt?");
			Assert.Contains("Uninstalling this plugin clears its error.", terminal.Output);
			terminal.Press(KeyKind.Up); // "No, cancel" is chosen first
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "✔ Uninstalled broken. Applies when you close this menu.");
			await WaitFor(terminal, "No plugin or marketplace errors.");
			terminal.Press(KeyKind.Escape);
			await WaitFor(terminal, "Reloaded: 0 plugins");
			terminal.Press(KeyKind.CtrlD);
			await run.WaitAsync(TimeSpan.FromSeconds(30));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}
}
