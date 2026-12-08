using System.Text.Json.Nodes;
using BeanCode.Cli;
using BeanCode.Cli.Tui;
using BeanCode.Sdk;
using Xunit;

namespace BeanCode.Tests;

/// <summary>REQ-003 in the interactive interface: the question about the project's marketplaces (MKT-8) and the question before a plugin that runs commands is installed (INS-4).</summary>
public partial class TuiTests
{
	/// <summary>A marketplace "testmkt" in <paramref name="folder"/> with one plugin, "hello": a skill and a SessionStart hook (so installing it asks).</summary>
	static string MakeTestMarketplace(string folder)
	{
		var market = Path.Combine(folder, "market");
		var plugin = Path.Combine(market, "plugins", "hello");
		Directory.CreateDirectory(Path.Combine(market, ".claude-plugin"));
		Directory.CreateDirectory(Path.Combine(plugin, ".claude-plugin"));
		Directory.CreateDirectory(Path.Combine(plugin, "skills", "greet"));
		Directory.CreateDirectory(Path.Combine(plugin, "hooks"));
		File.WriteAllText(Path.Combine(market, ".claude-plugin", "marketplace.json"), """{"name":"testmkt","plugins":[{"name":"hello","source":"./plugins/hello"}]}""");
		File.WriteAllText(Path.Combine(plugin, ".claude-plugin", "plugin.json"), """{"name":"hello","version":"1.0.0"}""");
		File.WriteAllText(Path.Combine(plugin, "skills", "greet", "SKILL.md"), "---\ndescription: greet someone\n---\nSay hi\n");
		File.WriteAllText(Path.Combine(plugin, "hooks", "hooks.json"), """{"hooks":{"SessionStart":[{"hooks":[{"type":"command","command":"echo hi"}]}]}}""");
		return market;
	}

	static async Task Send(FakeTerminal terminal, string command)
	{
		terminal.Type(command);
		terminal.Press(KeyKind.Escape); // close the command menu
		terminal.Press(KeyKind.Enter);
		await Task.Yield();
	}

	[Fact]
	public async Task The_projects_marketplaces_are_offered_when_the_interface_opens_and_yes_adds_them()
	{
		var folder = Path.Combine(Path.GetTempPath(), "beancode-tui-plugins-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(Path.Combine(folder, ".beancode"));
		var market = MakeTestMarketplace(folder);
		File.WriteAllText(Path.Combine(folder, ".beancode", "settings.json"),
			new JsonObject { ["extraKnownMarketplaces"] = new JsonObject { ["testmkt"] = new JsonObject { ["source"] = new JsonObject { ["source"] = "directory", ["path"] = market } } } }.ToJsonString());
		var (run, terminal, _) = StartIn(folder, null, new ScriptedChat(() => Text("ok")));
		try
		{
			await WaitFor(terminal, "Add the project's marketplaces?");
			await WaitFor(terminal, "1. Yes, add them", 5);
			Assert.Contains("  testmkt", terminal.Output);
			Assert.Contains("/market)", terminal.Output); // the source follows the name (a long path wraps)
			terminal.Press(KeyKind.Enter); // the first choice is Yes, as in the question about imports; Esc is No
			await WaitFor(terminal, "Added marketplace testmkt (1 plugin(s))");
			await WaitFor(terminal, "for shortcuts");
			var known = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, ".config", "plugins", "known_marketplaces.json")))!;
			Assert.Equal(market, known["testmkt"]!["installLocation"]!.GetValue<string>());
			terminal.Press(KeyKind.CtrlD);
			await run.WaitAsync(TimeSpan.FromSeconds(30));

			// Added once, it is not asked about again.
			var (again, second, _) = StartIn(folder, null, new ScriptedChat(() => Text("ok")));
			await WaitFor(second, "for shortcuts");
			Assert.DoesNotContain("Add the project's marketplaces?", second.Output);
			second.Press(KeyKind.CtrlD);
			await again.WaitAsync(TimeSpan.FromSeconds(30));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task Saying_no_to_the_projects_marketplaces_adds_nothing()
	{
		var folder = Path.Combine(Path.GetTempPath(), "beancode-tui-plugins-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(Path.Combine(folder, ".beancode"));
		var market = MakeTestMarketplace(folder);
		File.WriteAllText(Path.Combine(folder, ".beancode", "settings.json"),
			new JsonObject { ["extraKnownMarketplaces"] = new JsonObject { ["testmkt"] = new JsonObject { ["source"] = new JsonObject { ["source"] = "directory", ["path"] = market } } } }.ToJsonString());
		var (run, terminal, _) = StartIn(folder, null, new ScriptedChat(() => Text("ok")));
		try
		{
			await WaitFor(terminal, "Add the project's marketplaces?");
			terminal.Press(KeyKind.Down); // No, not now
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "for shortcuts");
			Assert.False(File.Exists(Path.Combine(folder, ".config", "plugins", "known_marketplaces.json")));
			terminal.Press(KeyKind.CtrlD);
			await run.WaitAsync(TimeSpan.FromSeconds(30));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task Plugin_install_in_the_interface_shows_the_commands_and_installs_on_yes_then_reload_brings_its_skill()
	{
		var folder = Path.Combine(Path.GetTempPath(), "beancode-tui-plugins-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		var market = MakeTestMarketplace(folder);
		await new PluginManager(Path.Combine(folder, ".config", "plugins"), Path.Combine(folder, "settings.test.json"), folder).AddMarketplaceAsync(market);
		var (run, terminal, _) = StartIn(folder, null, new ScriptedChat(() => Text("ok")));
		try
		{
			await WaitFor(terminal, "for shortcuts");
			await Send(terminal, "/plugin install hello@testmkt");
			await WaitFor(terminal, "runs these commands on this machine");
			Assert.Contains("hook SessionStart: echo hi", terminal.Output);
			terminal.Press(KeyKind.Enter); // Install
			await WaitFor(terminal, "Installed hello@testmkt 1.0.0 (scope: user)");
			Assert.True(File.Exists(Path.Combine(folder, ".config", "plugins", "installed_plugins.json")));

			await Send(terminal, "/reload-plugins");
			await WaitFor(terminal, "Reloaded: 1 plugin · 1 skill · 0 agents · 1 hook · 0 plugin MCP servers · 0 plugin LSP servers");
			await Send(terminal, "/plugin list");
			await WaitFor(terminal, "1 plugin(s) on in this session:");
			Assert.Contains("hello@testmkt 1.0.0 (user) — 1 skill(s), 1 hook(s)", terminal.Output);
			terminal.Press(KeyKind.CtrlD);
			await run.WaitAsync(TimeSpan.FromSeconds(30));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task Plugin_install_in_the_interface_installs_nothing_on_cancel()
	{
		var folder = Path.Combine(Path.GetTempPath(), "beancode-tui-plugins-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		var market = MakeTestMarketplace(folder);
		await new PluginManager(Path.Combine(folder, ".config", "plugins"), Path.Combine(folder, "settings.test.json"), folder).AddMarketplaceAsync(market);
		var (run, terminal, _) = StartIn(folder, null, new ScriptedChat(() => Text("ok")));
		try
		{
			await WaitFor(terminal, "for shortcuts");
			await Send(terminal, "/plugin install hello@testmkt");
			await WaitFor(terminal, "runs these commands on this machine");
			terminal.Press(KeyKind.Down); // Cancel
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "hello@testmkt was not installed.");
			Assert.False(File.Exists(Path.Combine(folder, ".config", "plugins", "installed_plugins.json")));
			terminal.Press(KeyKind.CtrlD);
			await run.WaitAsync(TimeSpan.FromSeconds(30));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}
}
