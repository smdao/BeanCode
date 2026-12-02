using System.Text.Json;
using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// The pictures tools return are kept within a token budget (<see cref="AgentClientOptions.ToolImageTokenBudget"/>, AC-013): in what a model call is sent the newest pictures stay pictures, each older one that would take
/// the total over the budget is a line of text naming what it showed (<c>[earlier screenshot of Notes]</c>) and so is every picture older than it, the newest always stays, however big it is, a conversation without pictures and
/// the pictures the user attached are not touched, and the conversation itself is not rewritten, so a picture that was replaced stays replaced in every later call.
/// </summary>
public class ToolImageBudgetTests : IDisposable
{
	static readonly byte[] Png = [.. Enumerable.Range(0, 64).Select(i => (byte)(0x89 ^ (i * 5)))];

	readonly string _folder = Path.Combine(Path.GetTempPath(), "beancode-toolimage-budget-test-" + Guid.NewGuid().ToString("N"));

	public ToolImageBudgetTests() => Directory.CreateDirectory(Path.Combine(_folder, "w"));

	public void Dispose() => Directory.Delete(_folder, true);

	/// <summary>A tool that answers each call with one picture whose words and cost the test chooses by the call's <c>n</c>.</summary>
	sealed class Shot(Func<int, ToolImage> picture) : AIFunction
	{
		public override string Name => "screenshot";

		public override string Description => "Takes a picture.";

		public override JsonElement JsonSchema { get; } = JsonDocument.Parse("""{"type":"object","properties":{"n":{"type":"number"}}}""").RootElement.Clone();

		protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
		{
			var n = arguments.TryGetValue("n", out var value) && value is JsonElement element ? element.GetInt32() : 0;
			return new((object?)new ToolResultWithImages($"picture {n}", [picture(n)]));
		}
	}

	static IList<AIContent> Call(int n) => [new FunctionCallContent($"c{n}", "mcp__shots__screenshot", new Dictionary<string, object?> { ["n"] = n })];

	static IList<AIContent> Text(string text) => [new TextContent(text)];

	/// <summary>Runs a turn in which the model takes <paramref name="pictures"/> pictures, one in each round, then answers; gives the messages of the model's last call.</summary>
	async Task<(List<ChatMessage> Last, ScriptedModelChat Chat, AgentClient Client)> TurnAsync(int pictures, Func<int, ToolImage> picture, int? budget = null, string prompt = "Look around")
	{
		var replies = new List<Func<ChatOptions?, IList<AIContent>>>();
		for (var n = 1; n <= pictures; n++)
		{
			var round = n;
			replies.Add(_ => Call(round));
		}

		replies.Add(_ => Text("Done."));
		var chat = new ScriptedModelChat([.. replies]);
		var client = new AgentClient(new AgentClientOptions
		{
			ChatClient = chat,
			DataPath = _folder,
			WorkspacePath = Path.Combine(_folder, "w"),
			PermissionMode = PermissionMode.BypassPermissions,
			McpServers = new Dictionary<string, McpServerConfig> { ["shots"] = new McpSdkServer(new Shot(picture)) },
			ToolImageTokenBudget = budget ?? new AgentClientOptions().ToolImageTokenBudget,
		});
		await foreach (var _ in client.QueryAsync(prompt))
		{
		}

		return (chat.Calls[^1], chat, client);
	}

	static ToolImage Cost(int n, int? tokens = 1_500) => new(Png, "image/png", $"screenshot {n}", tokens);

	static List<DataContent> PicturesOf(List<ChatMessage> messages) => [.. messages.SelectMany(message => message.Contents).OfType<DataContent>()];

	static List<string> NotesOf(List<ChatMessage> messages) => [.. messages.SelectMany(message => message.Contents).OfType<TextContent>().Select(text => text.Text).Where(text => text.StartsWith("[earlier", StringComparison.Ordinal))];

	[Fact]
	public async Task Six_pictures_of_fifteen_hundred_tokens_with_a_budget_of_four_thousand_keep_the_newest_two_and_the_four_older_ones_are_notes_naming_what_they_showed()
	{
		var (last, _, client) = await TurnAsync(6, n => new ToolImage(Png, "image/png", $"screenshot of Notes {n}", 1_500), budget: 4_000);
		await using var _ = client;

		var pictures = PicturesOf(last);
		Assert.Equal(["screenshot of Notes 5", "screenshot of Notes 6"], pictures.Select(picture => (string)picture.AdditionalProperties!["toolImage"]!));
		Assert.Equal(["[earlier screenshot of Notes 1]", "[earlier screenshot of Notes 2]", "[earlier screenshot of Notes 3]", "[earlier screenshot of Notes 4]"], NotesOf(last));
	}

	[Fact]
	public async Task The_notes_are_in_the_place_of_the_pictures_after_their_tool_result_and_say_nothing_about_a_picture_that_has_no_words()
	{
		var (last, _, client) = await TurnAsync(3, n => new ToolImage(Png, "image/png", n == 1 ? string.Empty : $"screenshot {n}", 1_500), budget: 1_500);
		await using var _ = client;

		Assert.Equal(["[earlier picture]", "[earlier screenshot 2]"], NotesOf(last));
		var tools = last.FindAll(message => message.Role == ChatRole.Tool);
		Assert.Equal(3, tools.Count);
		var afterFirst = last[last.IndexOf(tools[0]) + 1];
		Assert.Equal(ChatRole.User, afterFirst.Role);
		Assert.Equal("[earlier picture]", Assert.IsType<TextContent>(Assert.Single(afterFirst.Contents)).Text);
	}

	[Fact]
	public async Task A_single_picture_bigger_than_the_whole_budget_still_stays_and_the_newest_always_stays()
	{
		var (last, _, client) = await TurnAsync(1, n => Cost(n, 9_000), budget: 6_000);
		await using var _ = client;

		Assert.Single(PicturesOf(last));
		Assert.Empty(NotesOf(last));

		var (zero, _, zeroClient) = await TurnAsync(3, n => Cost(n), budget: 0);
		await using var __ = zeroClient;
		Assert.Equal(["screenshot 3"], PicturesOf(zero).Select(picture => (string)picture.AdditionalProperties!["toolImage"]!));
		Assert.Equal(2, NotesOf(zero).Count);
	}

	[Fact]
	public async Task A_picture_that_does_not_say_what_it_costs_counts_for_fifteen_hundred_tokens_and_the_default_budget_is_six_thousand()
	{
		Assert.Equal(6_000, new AgentClientOptions().ToolImageTokenBudget);
		var (last, _, client) = await TurnAsync(6, n => new ToolImage(Png, "image/png", $"screenshot {n}"));
		await using var _ = client;

		Assert.Equal(4, PicturesOf(last).Count);
		Assert.Equal(["[earlier screenshot 1]", "[earlier screenshot 2]"], NotesOf(last));
	}

	[Fact]
	public async Task A_picture_that_says_it_costs_more_takes_more_of_the_budget_and_once_one_is_replaced_every_older_picture_is_too()
	{
		// Newest to oldest: 1,000, 5,500 (over 6,000 together: replaced), then a small one that would fit but is older than a replaced one.
		var costs = new Dictionary<int, int> { [1] = 100, [2] = 5_500, [3] = 1_000 };
		var (last, _, client) = await TurnAsync(3, n => Cost(n, costs[n]), budget: 6_000);
		await using var _ = client;

		Assert.Equal(["screenshot 3"], PicturesOf(last).Select(picture => (string)picture.AdditionalProperties!["toolImage"]!));
		Assert.Equal(["[earlier screenshot 1]", "[earlier screenshot 2]"], NotesOf(last));
	}

	[Fact]
	public async Task A_conversation_without_pictures_is_sent_as_it_was()
	{
		var chat = new ScriptedModelChat(_ => Text("Hello."));
		await using var client = new AgentClient(new AgentClientOptions { ChatClient = chat, DataPath = _folder, WorkspacePath = Path.Combine(_folder, "w"), ToolImageTokenBudget = 1 });

		await foreach (var _ in client.QueryAsync("Hi"))
		{
		}

		Assert.Equal("Hi", Assert.Single(chat.Calls[0]).Text);
		Assert.Empty(PicturesOf(chat.Calls[0]));
		Assert.Empty(NotesOf(chat.Calls[0]));
	}

	[Fact]
	public async Task The_pictures_the_user_attached_are_not_counted_and_never_replaced()
	{
		var chat = new ScriptedModelChat(_ => Call(1), _ => Call(2), _ => Text("Done."));
		await using var client = new AgentClient(new AgentClientOptions
		{
			ChatClient = chat,
			DataPath = _folder,
			WorkspacePath = Path.Combine(_folder, "w"),
			PermissionMode = PermissionMode.BypassPermissions,
			McpServers = new Dictionary<string, McpServerConfig> { ["shots"] = new McpSdkServer(new Shot(n => Cost(n))) },
			ToolImageTokenBudget = 1_500,
		});

		await foreach (var _ in client.QueryAsync("What is this?", new QueryOptions(Attachments: [new QueryAttachment(Png, "image/png", "mine.png")])))
		{
		}

		var last = chat.Calls[^1];
		Assert.Contains(PicturesOf(last), picture => picture.AdditionalProperties is null || !picture.AdditionalProperties.ContainsKey("toolImage"));
		Assert.Equal(["screenshot 2"], PicturesOf(last).Where(picture => picture.AdditionalProperties?.ContainsKey("toolImage") == true).Select(picture => (string)picture.AdditionalProperties!["toolImage"]!));
		Assert.Equal(["[earlier screenshot 1]"], NotesOf(last));
	}

	[Fact]
	public async Task The_conversation_is_not_rewritten_so_a_replaced_picture_stays_replaced_in_every_later_call_and_the_budget_reaches_every_call()
	{
		var (last, chat, client) = await TurnAsync(4, n => Cost(n), budget: 3_000);
		await using var _ = client;

		// Every call of the turn: the newest pictures that fit, and the notes of the ones before, never a picture after a note.
		for (var call = 1; call < chat.Calls.Count; call++)
		{
			var messages = chat.Calls[call];
			var pictures = PicturesOf(messages).Count;
			var notes = NotesOf(messages).Count;
			Assert.Equal(call, pictures + notes);
			Assert.Equal(Math.Min(call, 2), pictures);
		}

		// A new question in the same client: what the history holds is the pictures, not the notes, and the budget is applied again.
		var again = new List<AgentMessage>();
		await foreach (var message in client.QueryAsync("And now?"))
			again.Add(message);

		Assert.False(Assert.IsType<ResultMessage>(again[^1]).IsError);
		var next = chat.Calls[^1];
		Assert.Equal(2, PicturesOf(next).Count);
		Assert.Equal(["[earlier screenshot 1]", "[earlier screenshot 2]"], NotesOf(next));
		Assert.Equal(2, PicturesOf(last).Count);
	}
}
