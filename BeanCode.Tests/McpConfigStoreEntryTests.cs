using System.Text.Json.Nodes;
using BeanCode.Sdk;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// The first fix round made <see cref="McpConfigStore.List"/> leave out an entry with a value of the wrong kind and list the others. These tests use files with several entries of which some are wrong
/// in different ways and at different places, and look at what the edits of the store (switch, rule, save, remove) do to the entries the list leaves out: they are the user's hand-written text and
/// must stay in the file.
/// </summary>
public class McpConfigStoreEntryTests : IDisposable
{
	static readonly Dictionary<string, string> Entries = new()
	{
		["g1"] = """{ "type": "http", "url": "http://localhost:1/1" }""",
		["g2"] = """{ "type": "sse", "url": "http://localhost:1/2", "disabled": true }""",
		["g3"] = """{ "url": "http://localhost:1/3", "oauth": true, "headers": { "A": "b" }, "toolRules": { "x": "block" } }""",
		["o1"] = """{ "url": 7 }""",
		["o2"] = """{ "type": 5, "url": "http://localhost:1/o" }""",
		["o3"] = """{ "url": "http://localhost:1/o", "disabled": "true" }""",
		["o4"] = """{ "url": "http://localhost:1/o", "oauth": 1 }""",
		["o5"] = """{ "url": ["http://localhost:1/o"] }""",
		["o6"] = """{ "url": "http://localhost:1/o", "disabled": 0 }""",
		["o7"] = "\"just text\"",
		["o8"] = "[1, 2]",
		["o9"] = "null",
		["o10"] = """{ "command": "npx", "args": ["server"] }""",
	};

	readonly string _root = Path.Combine(Path.GetTempPath(), "beancode-mcpentries-test-" + Guid.NewGuid().ToString("N"));

	public McpConfigStoreEntryTests() => Directory.CreateDirectory(_root);

	public void Dispose() => Directory.Delete(_root, true);

	string PathOfFile => Path.Combine(_root, "mcp.json");

	McpConfigStore Store(string order)
	{
		var body = string.Join(",\n", order.Split(',').Select(name => $"\"{name}\": {Entries[name]}"));
		File.WriteAllText(PathOfFile, $$"""{ "mcpServers": { {{body}} } }""");
		return new McpConfigStore(PathOfFile);
	}

	[Theory]
	[InlineData("o1,g1,g2,g3", "g1,g2,g3")]
	[InlineData("g1,g2,g3,o1", "g1,g2,g3")]
	[InlineData("g1,o2,g2,o3,g3,o4", "g1,g2,g3")]
	[InlineData("o1,o2,o3,o4,o5,o6", "")]
	[InlineData("o7,o8,o9,o10,g2", "g2")]
	[InlineData("o1,o2,o3,o4,o5,o6,o7,o8,o9,o10,g3", "g3")]
	[InlineData("g3,o1,o2,o3,o4,o5,o6,o7,o8,o9,o10,g1", "g3,g1")]
	[InlineData("o6,g1", "g1")]
	public void The_entries_that_are_right_are_listed_in_the_files_order_wherever_the_wrong_ones_stand(string order, string listed)
	{
		var store = Store(order);

		var entries = store.List();

		Assert.Equal(listed.Length == 0 ? [] : listed.Split(','), entries.Select(e => e.Name));
	}

	[Fact]
	public void Only_the_switched_on_entries_that_are_right_are_given_to_a_client()
	{
		var store = Store("o3,g1,o4,g2,g3,o1");

		var configs = store.ToConfigs();

		Assert.Equal(["g1", "g3"], configs.Keys);
	}

	[Fact]
	public void An_entry_whose_switch_is_a_word_is_never_connected_whatever_the_word_says()
	{
		// "disabled": "true" is a natural mistake: the reader cannot tell what was meant, so the server is not connected rather than connected against the user's wish.
		File.WriteAllText(PathOfFile, """{ "mcpServers": { "a": { "url": "http://localhost:1/a", "disabled": "true" }, "b": { "url": "http://localhost:1/b", "disabled": "false" }, "c": { "url": "http://localhost:1/c", "disabled": "yes" } } }""");
		var store = new McpConfigStore(PathOfFile);

		Assert.Empty(store.List());
		Assert.Empty(store.ToConfigs());
	}

	[Fact]
	public void The_fields_that_are_right_keep_their_meaning_beside_entries_that_are_wrong()
	{
		var store = Store("o1,g1,g2,g3");

		var listed = store.List().ToDictionary(e => e.Name);

		Assert.True(listed["g1"].Enabled);
		Assert.False(listed["g2"].Enabled);
		Assert.True(listed["g3"].OAuth);
		Assert.Equal("b", listed["g3"].Headers!["A"]);
		Assert.Equal("block", listed["g3"].ToolRules!["x"]);
	}

	[Fact]
	public void Explicit_true_and_false_are_read_as_true_and_false()
	{
		File.WriteAllText(PathOfFile, """{ "mcpServers": { "on": { "url": "http://localhost:1/a", "disabled": false, "oauth": false }, "off": { "url": "http://localhost:1/b", "disabled": true, "oauth": true } } }""");
		var listed = new McpConfigStore(PathOfFile).List().ToDictionary(e => e.Name);

		Assert.True(listed["on"].Enabled);
		Assert.False(listed["on"].OAuth);
		Assert.False(listed["off"].Enabled);
		Assert.True(listed["off"].OAuth);
	}

	// ---- what the edits do to the entries the list leaves out ----

	static JsonObject ServersOf(string path) => (JsonObject)JsonNode.Parse(File.ReadAllText(path))!["mcpServers"]!;

	[Fact]
	public void Switching_ruling_saving_and_removing_other_entries_keeps_every_entry_the_list_leaves_out_as_it_was_written()
	{
		var store = Store("o1,o2,g1,o3,o4,g2,o5,o6,o7,o8,o9,o10,g3");
		var before = ServersOf(PathOfFile);
		var odd = before.Select(kv => kv.Key).Where(key => key.StartsWith('o')).ToList();

		store.SetEnabled("g1", false);
		store.SetEnabled("g2", true);
		store.SetToolRule("g3", "y", "ask");
		store.Save(new McpServerEntry("New", "http://localhost:1/new"));
		Assert.True(store.Remove("g2"));

		var after = ServersOf(PathOfFile);
		foreach (var key in odd)
			Assert.True(JsonNode.DeepEquals(before[key], after[key]), $"the entry {key} was changed or lost: {after[key]?.ToJsonString() ?? "(gone)"}");

		Assert.Equal(odd.Count + 3, after.Count);
		Assert.Equal(["g1", "g3", "new"], store.List().Select(e => e.Name));
		Assert.False(store.List().First(e => e.Name == "g1").Enabled);
	}

	[Fact]
	public void A_switch_of_an_entry_that_is_left_out_changes_nothing_but_that_entry_and_the_list_still_leaves_it_out()
	{
		var store = Store("g1,o3,g2");
		var before = ServersOf(PathOfFile);

		store.SetEnabled("nobody", false);

		var after = ServersOf(PathOfFile);
		Assert.True(JsonNode.DeepEquals(before, after));
		Assert.Equal(["g1", "g2"], store.List().Select(e => e.Name));
	}

	[Fact]
	public void Saving_over_an_entry_that_is_left_out_replaces_it_with_a_whole_one()
	{
		var store = Store("o1,g1");

		store.Save(new McpServerEntry("o1", "http://localhost:1/fixed"));

		Assert.Equal(["o1", "g1"], store.List().Select(e => e.Name));
		Assert.Equal("http://localhost:1/fixed", store.List().First(e => e.Name == "o1").Url);
	}

	[Fact]
	public void The_events_of_the_store_still_come_for_an_edit_beside_entries_that_are_left_out()
	{
		var store = Store("o1,g1");
		var raised = 0;
		store.Changed += () => raised++;

		store.SetEnabled("g1", false);

		Assert.Equal(1, raised);
	}
}
