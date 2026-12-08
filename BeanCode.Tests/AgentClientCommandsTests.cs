using BeanCode.Sdk;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// <c>AgentClient.Commands</c> is what a host reads to build its slash menu (Agent Swarm hides the commands it does itself). These tests pin the public
/// property and the names a host relies on, so a rename breaks a BeanCode test and not a host without a sign.
/// </summary>
public class AgentClientCommandsTests : IDisposable
{
	readonly string _folder = Path.Combine(Path.GetTempPath(), "beancode-commands-test-" + Guid.NewGuid().ToString("N"));

	public AgentClientCommandsTests() => Directory.CreateDirectory(_folder);

	public void Dispose() => Directory.Delete(_folder, true);

	AgentClient NewClient(IReadOnlyList<SlashCommand>? hostCommands = null) => new(new AgentClientOptions
	{
		ChatClient = new NoModelChat(),
		DataPath = _folder,
		WorkspacePath = Path.Combine(_folder, "w"),
		Commands = hostCommands,
	});

	[Fact]
	public async Task A_client_lists_the_commands_a_host_hides_or_shows_without_sending_anything()
	{
		await using var client = NewClient();

		var names = client.Commands.Select(c => c.Name).ToList();

		foreach (var name in new[] { "clear", "rewind", "resume", "sessions", "save", "permissions", "compact", "help", "tool", "jobs" })
			Assert.Contains(name, names);
		Assert.All(client.Commands, c => Assert.False(string.IsNullOrWhiteSpace(c.Description), c.Name));
	}

	[Fact]
	public async Task Names_are_lower_case_and_unique_and_two_commands_have_aliases_a_host_must_hide_too()
	{
		await using var client = NewClient();

		var names = client.Commands.Select(c => c.Name).ToList();

		Assert.All(names, name => Assert.Equal(name.ToLowerInvariant(), name));
		Assert.Equal(names.Count, names.Distinct().Count());
		Assert.Contains("new", client.Commands.Single(c => c.Name == "clear").Aliases!);
		Assert.Contains("rename", client.Commands.Single(c => c.Name == "save").Aliases!);
	}

	[Fact]
	public async Task The_commands_of_the_host_follow_the_built_in_ones_and_replace_one_of_the_same_name()
	{
		var mine = SlashCommand.Text("model", "Choose the model", _ => "ok");
		var replacement = SlashCommand.Text("help", "My help", _ => "mine");
		await using var client = NewClient([mine, replacement]);

		var commands = client.Commands;

		Assert.Equal(["model", "help"], commands.TakeLast(2).Select(c => c.Name));
		Assert.Single(commands, c => c.Name == "help");
		Assert.Same(replacement, commands.Single(c => c.Name == "help"));
		Assert.Contains(commands, c => c.Name == "clear");
	}

	[Fact]
	public async Task The_init_message_of_a_query_names_the_same_commands()
	{
		await using var client = NewClient();
		var messages = new List<AgentMessage>();

		// A command answers without calling the model.
		await foreach (var message in client.QueryAsync("/help"))
			messages.Add(message);

		var init = messages.OfType<SystemInitMessage>().Single();
		// Like the Claude Agent SDK's slash_commands: the commands, then the skills the person may start with /name (REQ-002, D22).
		var commands = client.Commands.Select(c => c.Name).ToList();
		Assert.Equal([.. commands, .. client.Skills.List().Where(s => s.UserInvocable && !commands.Contains(s.Name)).Select(s => s.Name)], init.SlashCommands);
	}
}
