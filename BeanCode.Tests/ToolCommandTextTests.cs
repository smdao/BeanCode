using BeanCode.Sdk;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// The words of the <c>/tool</c> command say what is true since the first fix round: a tool that <see cref="AgentClientOptions.DisallowedTools"/> lists cannot be called (and is not in the list the
/// command gives), a tool that only the <see cref="AgentClientOptions.Tools"/> list leaves out can. The first words of the "no such tool" answer stay "There is no tool named" (hosts match on them).
/// </summary>
public class ToolCommandTextTests : IDisposable
{
	const string NoTool = "There is no tool named";

	readonly string _root = Path.Combine(Path.GetTempPath(), "beancode-toolcommandtext-test-" + Guid.NewGuid().ToString("N"));

	public ToolCommandTextTests() => Directory.CreateDirectory(Work);

	public void Dispose() => Directory.Delete(_root, true);

	string Work => Path.Combine(_root, "w");

	AgentClient Client(IReadOnlyList<string>? tools = null, IReadOnlyList<string>? disallowed = null) => new(new AgentClientOptions
	{
		ChatClient = new NoModelChat(),
		DataPath = _root,
		WorkspacePath = Work,
		PermissionMode = PermissionMode.BypassPermissions,
		Tools = tools,
		DisallowedTools = disallowed ?? [],
	});

	/// <summary>Types a prompt (a command) and gives the answer of the command.</summary>
	static async Task<string> AnswerAsync(AgentClient client, string prompt)
	{
		await foreach (var message in client.QueryAsync(prompt))
			if (message is CommandMessage command)
				return command.Output;

		throw new InvalidOperationException("The prompt did not run a command.");
	}

	/// <summary>Gives the names after "Tools: " in the "no such tool" answer.</summary>
	static string[] ListedIn(string answer) => answer[(answer.IndexOf("Tools: ", StringComparison.Ordinal) + "Tools: ".Length)..].Split(", ");

	[Fact]
	public async Task The_usage_text_says_a_tool_that_is_not_offered_to_the_model_can_be_called_and_a_disallowed_one_cannot()
	{
		await using var client = Client();

		var usage = await AnswerAsync(client, "/tool");

		Assert.StartsWith("Usage: /tool NAME", usage);
		Assert.Contains("not offered to the model", usage);
		Assert.Contains("disallowed", usage);
		Assert.DoesNotContain("switched off", usage);
		Assert.DoesNotContain("any tool", usage);
	}

	[Theory]
	[InlineData("Write")]
	[InlineData("write_file")]
	[InlineData("Edit")]
	public async Task A_disallowed_tool_gets_the_answer_for_a_tool_that_is_not_there_and_is_not_in_its_list(string name)
	{
		await using var client = Client(disallowed: ["Write", "Edit"]);

		var answer = await AnswerAsync(client, $"/tool {name} {{\"file_path\":\"notes.txt\",\"content\":\"x\"}}");

		Assert.StartsWith(NoTool + $" \"{name}\"", answer);
		Assert.Contains("that this chat may call", answer);
		var listed = ListedIn(answer);
		Assert.DoesNotContain("Write", listed);
		Assert.DoesNotContain("Edit", listed);
		Assert.Contains("Read", listed);
		Assert.False(File.Exists(Path.Combine(Work, "notes.txt")));
	}

	[Fact]
	public async Task A_tool_that_only_the_Tools_list_leaves_out_is_called_and_is_in_the_list_of_a_name_that_does_not_exist()
	{
		await using var client = Client(tools: ["Read"]);

		var written = await AnswerAsync(client, "/tool Write {\"file_path\":\"notes.txt\",\"content\":\"by command\"}");
		var unknown = await AnswerAsync(client, "/tool no_such_tool {}");

		Assert.DoesNotContain(NoTool, written);
		Assert.Equal("by command", await File.ReadAllTextAsync(Path.Combine(Work, "notes.txt")));
		Assert.StartsWith(NoTool + " \"no_such_tool\"", unknown);
		Assert.Contains("Write", ListedIn(unknown));
	}

	[Fact]
	public async Task With_nothing_disallowed_the_list_of_a_name_that_does_not_exist_is_every_built_in_tool()
	{
		await using var client = Client();

		var unknown = await AnswerAsync(client, "/tool no_such_tool {}");

		Assert.Equal(AgentClient.BuiltInTools.Select(tool => tool.Name), ListedIn(unknown));
	}
}
