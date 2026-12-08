using System.Text.Json;
using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// The picture budget (<see cref="ToolImageBudgetTests"/>) when the rounds of a turn are mixed: several pictures of one round, a tool next to a picture that gives only text, a tool that fails with a picture in its answer,
/// and pictures that say what they cost next to pictures that do not. A picture that never reaches the model (a failed call) takes nothing of the budget, a text takes nothing, the order of the calls is the order of age
/// inside one round, and a note stands in the place of its picture in the same message.
/// </summary>
public class ToolImageBudgetMixedRoundTests : IDisposable
{
	static readonly byte[] Png = [.. Enumerable.Range(0, 64).Select(i => (byte)(0x42 ^ (i * 3)))];

	readonly string _folder = Path.Combine(Path.GetTempPath(), "beancode-toolimage-mixed-test-" + Guid.NewGuid().ToString("N"));

	public ToolImageBudgetMixedRoundTests() => Directory.CreateDirectory(Path.Combine(_folder, "w"));

	public void Dispose() => Directory.Delete(_folder, true);

	/// <summary>A function of an in-process server that answers with what the test gives.</summary>
	sealed class Tool(string name, Func<object?> answer) : AIFunction
	{
		public override string Name => name;

		public override string Description => "A tool.";

		public override JsonElement JsonSchema { get; } = JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();

		protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) => new(answer());
	}

	static ToolImage Picture(string shows, int? tokens = 1_500) => new(Png, "image/png", shows, tokens);

	static Tool Shot(string name, params ToolImage[] pictures) => new(name, () => new ToolResultWithImages($"{name} done", pictures));

	/// <summary>The calls of one round; the id of each is its own in the whole turn.</summary>
	static IList<AIContent> Calls(int round, string[] tools) =>
		[.. tools.Select((tool, index) => (AIContent)new FunctionCallContent($"r{round}-{tool}-{index}", "mcp__shots__" + tool, new Dictionary<string, object?>()))];

	/// <summary>Runs a turn with the rounds given (the tools each round calls), then an answer; gives the messages of the model's last call.</summary>
	async Task<List<ChatMessage>> TurnAsync(int budget, Tool[] tools, params string[][] rounds)
	{
		var replies = new List<Func<ChatOptions?, IList<AIContent>>>();
		for (var number = 0; number < rounds.Length; number++)
		{
			var (at, calls) = (number, rounds[number]);
			replies.Add(_ => Calls(at, calls));
		}

		replies.Add(_ => [new TextContent("Done.")]);
		var chat = new ScriptedModelChat([.. replies]);
		await using var client = new AgentClient(new AgentClientOptions
		{
			ChatClient = chat,
			DataPath = _folder,
			WorkspacePath = Path.Combine(_folder, "w"),
			PermissionMode = PermissionMode.BypassPermissions,
			McpServers = new Dictionary<string, McpServerConfig> { ["shots"] = new McpSdkServer(tools) },
			ToolImageTokenBudget = budget,
		});

		var messages = new List<AgentMessage>();
		await foreach (var message in client.QueryAsync("Go"))
			messages.Add(message);

		Assert.False(Assert.IsType<ResultMessage>(messages[^1]).IsError);
		return chat.Calls[^1];
	}

	static List<string> Shows(List<ChatMessage> messages) =>
		[.. messages.SelectMany(m => m.Contents).OfType<DataContent>().Where(d => d.AdditionalProperties?.ContainsKey("toolImage") == true).Select(d => (string)d.AdditionalProperties!["toolImage"]!)];

	static List<string> Notes(List<ChatMessage> messages) =>
		[.. messages.SelectMany(m => m.Contents).OfType<TextContent>().Select(t => t.Text).Where(t => t.StartsWith("[earlier", StringComparison.Ordinal))];

	[Fact]
	public async Task Two_pictures_of_one_round_that_do_not_both_fit_keep_the_later_call_and_the_note_of_the_earlier_stands_in_its_place_in_the_same_message()
	{
		var last = await TurnAsync(2_000, [Shot("first", Picture("the first")), Shot("second", Picture("the second"))], ["first", "second"]);

		Assert.Equal(["the second"], Shows(last));
		Assert.Equal(["[earlier the first]"], Notes(last));
		var pictures = last.Single(m => m.Role == ChatRole.User && m.Contents.Any(c => c is DataContent || (c is TextContent text && text.Text.StartsWith("[earlier", StringComparison.Ordinal))));
		Assert.Equal(2, pictures.Contents.Count);
		Assert.IsType<TextContent>(pictures.Contents[0]);
		Assert.IsType<DataContent>(pictures.Contents[1]);
	}

	[Fact]
	public async Task A_tool_with_text_only_and_a_failed_tool_next_to_a_picture_take_nothing_of_the_budget()
	{
		var tools = new[]
		{
			Shot("older", Picture("the older")),
			new Tool("plain", () => "Just text."),
			new Tool("says", () => new ToolResultWithImages("Error: the window is gone.", [Picture("never shown")])),
			new Tool("throws", () => throw new InvalidOperationException("boom")),
			Shot("newer", Picture("the newer")),
		};

		// 3,000 holds two pictures of 1,500: the two that reached the model. Had the failed call's picture counted, the older one would be a note.
		var last = await TurnAsync(3_000, tools, ["older", "plain", "says", "throws"], ["newer"]);

		Assert.Equal(["the older", "the newer"], Shows(last));
		Assert.Empty(Notes(last));
		Assert.DoesNotContain(last.SelectMany(m => m.Contents).OfType<DataContent>(), d => d.AdditionalProperties?["toolImage"] as string == "never shown");
	}

	[Fact]
	public async Task A_picture_that_says_what_it_costs_and_one_that_does_not_are_counted_each_in_its_own_way_in_one_round()
	{
		// Newest first: the default 1,500, then 400 (1,900 in all), then 2,000 more would make 3,900 over the budget of 3,000: the oldest is a note.
		var tools = new[] { Shot("big", Picture("the big one", 2_000)), Shot("small", Picture("the small one", 400)), Shot("unknown", Picture("the unknown one", null)) };

		var last = await TurnAsync(3_000, tools, ["big", "small", "unknown"]);

		Assert.Equal(["the small one", "the unknown one"], Shows(last));
		Assert.Equal(["[earlier the big one]"], Notes(last));
	}

	[Fact]
	public async Task A_round_of_text_between_two_rounds_of_pictures_does_not_split_the_budget_or_hide_an_older_picture()
	{
		var tools = new[] { Shot("shot", Picture("a picture")), new Tool("plain", () => "Just text.") };

		var last = await TurnAsync(3_000, tools, ["shot"], ["plain"], ["shot"]);

		Assert.Equal(["a picture", "a picture"], Shows(last));
		Assert.Empty(Notes(last));
	}
}
