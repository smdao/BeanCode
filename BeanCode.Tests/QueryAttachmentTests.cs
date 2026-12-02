using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// Images sent with a prompt reach the model as data, and the saved conversation keeps a one-line note for each picture and none of its bytes.
/// </summary>
public class QueryAttachmentTests : IDisposable
{
	// Distinctive bytes: their base64 text is what must never appear in a session file.
	static readonly byte[] Png = [.. Enumerable.Range(0, 96).Select(i => (byte)(0x89 ^ (i * 7)))];

	readonly string _folder = Path.Combine(Path.GetTempPath(), "beancode-attachment-test-" + Guid.NewGuid().ToString("N"));
	readonly SessionStore _store;

	public QueryAttachmentTests()
	{
		Directory.CreateDirectory(_folder);
		_store = new SessionStore(Path.Combine(_folder, "sessions"));
	}

	public void Dispose() => Directory.Delete(_folder, true);

	AgentClient NewClient(ScriptedModelChat chat) => new(new AgentClientOptions
	{
		ChatClient = chat,
		DataPath = _folder,
		WorkspacePath = Path.Combine(_folder, "w"),
		SessionStore = _store,
	});

	static async Task<List<AgentMessage>> QueryAsync(AgentClient client, string prompt, params QueryAttachment[] attachments)
	{
		var messages = new List<AgentMessage>();
		await foreach (var message in client.QueryAsync(prompt, new QueryOptions(Attachments: attachments)))
			messages.Add(message);
		return messages;
	}

	static ScriptedModelChat Answering(string text = "It is a picture.") => new(_ => [new TextContent(text)]);

	static ChatMessage UserMessageOf(List<ChatMessage> call) => call.Last(m => m.Role == ChatRole.User);

	string SessionText(AgentClient client) => File.ReadAllText(Path.Combine(_store.Folder, client.SessionId + ".jsonl"));

	[Fact]
	public async Task An_image_reaches_the_model_as_data_with_its_note_in_the_text()
	{
		var chat = Answering();
		await using var client = NewClient(chat);

		var messages = await QueryAsync(client, "What is this?", new QueryAttachment(Png, "image/png", "shot.png"));

		Assert.False(Assert.IsType<ResultMessage>(messages[^1]).IsError);
		var user = UserMessageOf(Assert.Single(chat.Calls));
		var data = Assert.Single(user.Contents.OfType<DataContent>());
		Assert.Equal("image/png", data.MediaType);
		Assert.Equal(Png, data.Data.ToArray());
		Assert.Equal("What is this?\n[image: shot.png]", user.Text);
	}

	[Fact]
	public async Task The_session_file_keeps_the_note_and_never_the_bytes()
	{
		var chat = Answering();
		await using var client = NewClient(chat);

		await QueryAsync(client, "What is this?", new QueryAttachment(Png, "image/png", "shot.png"));

		var file = SessionText(client);
		Assert.Contains("[image: shot.png]", file);
		Assert.DoesNotContain(Convert.ToBase64String(Png), file);
		Assert.DoesNotContain(Convert.ToBase64String(Png)[..40], file);
		var saved = _store.Load(client.SessionId)!;
		Assert.Equal(["What is this?\n[image: shot.png]", "It is a picture."], SessionTestData.Texts(saved));
		Assert.Equal("What is this?\n[image: shot.png]", client.Transcript[0].Text);
	}

	[Fact]
	public async Task An_image_with_no_name_is_noted_by_its_media_type_and_a_name_stays_on_one_line()
	{
		var chat = Answering();
		await using var client = NewClient(chat);

		await QueryAsync(client, "Look.", new QueryAttachment(Png, "image/jpeg"), new QueryAttachment(Png, "image/webp", "two\nlines.webp"), new QueryAttachment(Png, "image/gif", "  "));

		var user = UserMessageOf(Assert.Single(chat.Calls));
		Assert.Equal(3, user.Contents.OfType<DataContent>().Count());
		Assert.Equal("Look.\n[image: image/jpeg]\n[image: two lines.webp]\n[image: image/gif]", user.Text);
	}

	[Fact]
	public async Task A_file_that_is_not_an_image_is_ignored()
	{
		var chat = Answering();
		await using var client = NewClient(chat);

		await QueryAsync(client, "Read this.", new QueryAttachment(Png, "application/pdf", "paper.pdf"), new QueryAttachment(Png, "text/plain"), new QueryAttachment(ReadOnlyMemory<byte>.Empty, "image/png", "empty.png"));

		var user = UserMessageOf(Assert.Single(chat.Calls));
		Assert.Empty(user.Contents.OfType<DataContent>());
		Assert.Equal("Read this.", user.Text);
		Assert.DoesNotContain("[image:", SessionText(client));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task A_query_without_attachments_is_what_it_was_before(bool emptyList)
	{
		var chat = Answering();
		await using var client = NewClient(chat);
		var messages = new List<AgentMessage>();

		await foreach (var message in client.QueryAsync("Hello there.", emptyList ? new QueryOptions(Attachments: []) : null))
			messages.Add(message);

		Assert.False(Assert.IsType<ResultMessage>(messages[^1]).IsError);
		var user = UserMessageOf(Assert.Single(chat.Calls));
		var only = Assert.IsType<TextContent>(Assert.Single(user.Contents));
		Assert.Equal("Hello there.", only.Text);
		Assert.Equal(["Hello there.", "It is a picture."], SessionTestData.Texts(_store.Load(client.SessionId)!));
	}

	[Fact]
	public async Task The_image_stays_in_the_conversation_for_the_model_calls_that_follow_a_tool()
	{
		var chat = new ScriptedModelChat(
			_ => [new FunctionCallContent("c1", "get_datetime", new Dictionary<string, object?>())],
			_ => [new TextContent("It is a picture, and it is today.")]);
		await using var client = NewClient(chat);

		await QueryAsync(client, "What is this and what day is it?", new QueryAttachment(Png, "image/png", "shot.png"));

		Assert.Equal(2, chat.Calls.Count);
		foreach (var call in chat.Calls)
			Assert.Single(UserMessageOf(call).Contents.OfType<DataContent>());
	}

	[Fact]
	public async Task A_prompt_that_is_only_a_picture_is_still_a_message_of_the_conversation()
	{
		var chat = Answering();
		await using var client = NewClient(chat);

		await QueryAsync(client, "", new QueryAttachment(Png, "image/png", "shot.png"));

		Assert.Equal("[image: shot.png]", client.Transcript[0].Text.Trim());
		Assert.Single(UserMessageOf(Assert.Single(chat.Calls)).Contents.OfType<DataContent>());
	}
}
