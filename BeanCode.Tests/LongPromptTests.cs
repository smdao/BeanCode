using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// A user message too big for the window: saved in the workspace, read in pieces, and replaced in the conversation by a digest. The chunk reader
/// that the digest and WebFetch share is tested here too.
/// </summary>
public class LongPromptTests
{
	// A window of 1,000 tokens lets a message have 1,050 characters before it counts as long.
	static readonly AgentOptions SmallWindow = new() { ContextTokens = 1_000 };

	// ---- when a prompt is long ----

	[Fact]
	public void A_message_may_take_a_share_of_the_window()
	{
		Assert.Equal(4_300, LongPrompt.Threshold(new AgentOptions { ContextTokens = 4_096 }));
		Assert.Equal(1_050, LongPrompt.Threshold(SmallWindow));
		Assert.Equal(33_600, LongPrompt.Threshold(new AgentOptions()));
	}

	[Fact]
	public void The_apple_intelligence_window_makes_a_page_of_text_long()
	{
		var apple = AgentOptions.ForAppleIntelligence();

		Assert.False(LongPrompt.IsLong(new string('a', 4_300), apple));
		Assert.True(LongPrompt.IsLong(new string('a', 4_301), apple));
	}

	// ---- the instruction and the text ----

	[Fact]
	public void A_short_first_paragraph_is_the_instruction()
	{
		var (instruction, text) = LongPrompt.Split("Summarize this report.\n\nFirst part.\n\nSecond part.");

		Assert.Equal("Summarize this report.", instruction);
		Assert.Equal("First part.\n\nSecond part.", text);
	}

	[Fact]
	public void A_short_last_paragraph_is_the_instruction_when_the_first_is_long()
	{
		var body = new string('x', 400);

		var (instruction, text) = LongPrompt.Split($"{body}\n\nMore text.\n\nWhat are the risks?");

		Assert.Equal("What are the risks?", instruction);
		Assert.Equal($"{body}\n\nMore text.", text);
	}

	[Fact]
	public void A_first_sentence_ending_with_a_colon_is_the_instruction_in_one_block()
	{
		var (instruction, text) = LongPrompt.Split("Translate this to French: " + new string('y', 500));

		Assert.Equal("Translate this to French:", instruction);
		Assert.Equal(new string('y', 500), text);
	}

	[Fact]
	public void A_text_without_an_instruction_is_all_text()
	{
		var body = new string('z', 600);

		var (instruction, text) = LongPrompt.Split(body);

		Assert.Equal("", instruction);
		Assert.Equal(body, text);
	}

	[Fact]
	public void A_labelled_first_line_is_not_an_instruction()
	{
		var (instruction, _) = LongPrompt.Split("Chapter 1: " + new string('c', 500));

		Assert.Equal("", instruction);
	}

	[Fact]
	public void A_link_is_not_mistaken_for_an_instruction()
	{
		var (instruction, _) = LongPrompt.Split("https://example.com/" + new string('p', 500));

		Assert.Equal("", instruction);
	}

	// ---- in a real query ----

	[Fact]
	public async Task A_short_message_goes_to_the_model_as_it_is()
	{
		var chat = new ScriptedChat();
		await WithClient(chat, SmallWindow, async client =>
		{
			await AskAsync(client, "Hello there");

			Assert.Empty(chat.Extractions);
			Assert.Equal("Hello there", Assert.Single(chat.Calls).UserText);
			Assert.False(Directory.Exists(Path.Combine(client.Workspace.Root, LongPrompt.Folder)));
		});
	}

	[Fact]
	public async Task A_long_message_is_read_in_pieces_and_replaced_by_a_digest()
	{
		var chat = new ScriptedChat();
		var prompt = "Summarize this report:\n\n" + Paragraphs(6_000);
		await WithClient(chat, SmallWindow, async client =>
		{
			var result = await AskAsync(client, prompt);

			Assert.False(result.IsError);
			Assert.Equal(ChunkReader.Split(LongPrompt.Split(prompt).Text).Count, chat.Extractions.Count);
			Assert.All(chat.Extractions, e => Assert.Contains("Question: Summarize this report:", e));
			var sent = Assert.Single(chat.Calls).UserText;
			Assert.StartsWith("Summarize this report:", sent);
			Assert.Contains("- fact 1", sent);
			Assert.Contains("- fact 2", sent);
			Assert.True(sent.Length < LongPrompt.Threshold(SmallWindow) * 2, $"The digest has {sent.Length} characters.");
			Assert.DoesNotContain(prompt[100..400], sent);

			var path = Regex.Match(sent, @"pastes/paste-[\w-]+\.txt").Value;
			Assert.NotEqual("", path);
			Assert.Equal(prompt, await File.ReadAllTextAsync(Path.Combine(client.Workspace.Root, path)));
		});
	}

	[Fact]
	public async Task The_conversation_keeps_the_digest_and_not_the_whole_message()
	{
		var chat = new ScriptedChat();
		var prompt = "Summarize this report:\n\n" + Paragraphs(6_000);
		await WithClient(chat, SmallWindow, async client =>
		{
			await AskAsync(client, prompt);

			var kept = client.Transcript.First(m => m.Role == "user").Text;
			Assert.Contains("pastes/paste-", kept);
			Assert.True(kept.Length < prompt.Length / 2);
		});
	}

	[Fact]
	public async Task Read_is_offered_at_once_so_the_model_need_not_look_for_it()
	{
		var chat = new ScriptedChat();
		await WithClient(chat, SmallWindow, new AgentClientOptions { LazyToolLoading = true }, async client =>
		{
			await AskAsync(client, "Summarize this:\n\n" + Paragraphs(4_000));

			Assert.Contains("Read", Assert.Single(chat.Calls).Tools);
		});
	}

	[Fact]
	public async Task A_very_long_message_is_read_in_a_limited_number_of_pieces()
	{
		var chat = new ScriptedChat();
		await WithClient(chat, SmallWindow, async client =>
		{
			await AskAsync(client, "Summarize this:\n\n" + Paragraphs(40_000));

			Assert.Equal(8, chat.Extractions.Count);
			Assert.Matches(@"Notes from 8 of its \d+ parts", Assert.Single(chat.Calls).UserText);
		});
	}

	[Fact]
	public async Task A_model_that_fails_leaves_the_start_and_the_end_of_the_text()
	{
		var chat = new ScriptedChat { FailExtraction = true };
		var prompt = "Summarize this:\n\n" + "BEGINNING " + Paragraphs(6_000) + " FINISH";
		await WithClient(chat, SmallWindow, async client =>
		{
			var result = await AskAsync(client, prompt);

			Assert.False(result.IsError);
			var sent = Assert.Single(chat.Calls).UserText;
			Assert.Contains("Start: BEGINNING", sent);
			Assert.Contains("End: ", sent);
			Assert.Contains("FINISH", sent.Split("End: ")[1]);
		});
	}

	[Fact]
	public async Task A_message_with_no_instruction_is_summarized()
	{
		var chat = new ScriptedChat();
		await WithClient(chat, SmallWindow, async client =>
		{
			await AskAsync(client, Paragraphs(4_000));

			Assert.All(chat.Extractions, e => Assert.Contains("Question: Summarize the main points", e));
			var sent = Assert.Single(chat.Calls).UserText;
			Assert.Contains("Start of it: Paragraph 1:", sent);
			Assert.Contains("End of it: ", sent);
		});
	}

	[Fact]
	public void A_headline_is_not_taken_for_an_instruction()
	{
		var (instruction, text) = LongPrompt.Split("Committee approves the new budget\n\n" + Paragraphs(1_500));

		Assert.Equal("", instruction);
		Assert.StartsWith("Committee approves", text);
	}

	[Theory]
	[InlineData("Tóm tắt giúp tôi đoạn này")]
	[InlineData("Please translate it to German")]
	[InlineData("Which of these is cheapest")]
	[InlineData("Is this contract fair?")]
	public void A_short_paragraph_that_reads_like_a_request_is_the_instruction(string request)
	{
		var (instruction, text) = LongPrompt.Split(request + "\n\n" + Paragraphs(1_500));

		Assert.Equal(request, instruction);
		Assert.StartsWith("Paragraph 1", text);
	}

	[Fact]
	public async Task Saved_messages_older_than_a_week_are_removed()
	{
		var chat = new ScriptedChat();
		await WithClient(chat, SmallWindow, async client =>
		{
			var folder = Path.Combine(client.Workspace.Root, LongPrompt.Folder);
			Directory.CreateDirectory(folder);
			var old = Path.Combine(folder, "paste-old.txt");
			var recent = Path.Combine(folder, "paste-recent.txt");
			await File.WriteAllTextAsync(old, "old");
			await File.WriteAllTextAsync(recent, "recent");
			File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-8));
			File.SetLastWriteTimeUtc(recent, DateTime.UtcNow.AddDays(-2));

			await AskAsync(client, "Summarize this:\n\n" + Paragraphs(4_000));

			Assert.False(File.Exists(old));
			Assert.True(File.Exists(recent));
			Assert.Equal(2, Directory.GetFiles(folder).Length);
		});
	}

	[Fact]
	public async Task A_large_model_window_leaves_the_same_message_alone()
	{
		var chat = new ScriptedChat();
		var prompt = "Summarize this:\n\n" + Paragraphs(6_000);
		await WithClient(chat, new AgentOptions { ContextTokens = 32_000 }, async client =>
		{
			await AskAsync(client, prompt);

			Assert.Empty(chat.Extractions);
			Assert.Equal(prompt, Assert.Single(chat.Calls).UserText);
		});
	}

	[Fact]
	public void A_digest_that_names_the_saved_text_keeps_the_tools_even_though_it_is_short()
	{
		var digest = "Summarize this:\n\n[The user pasted 9,000 characters. The whole text is saved as pastes/paste-20261110-101500-ab12.txt: use Read.]\n- fact 1";

		Assert.False(ToolRouter.WantsNoTools(digest));
		Assert.True(ToolRouter.WantsNoTools("Summarize this: the quick brown fox"));
	}

	// ---- the chunk reader ----

	[Fact]
	public void The_pieces_of_a_text_join_back_into_the_text_and_none_is_too_big()
	{
		var text = Paragraphs(12_345);

		var chunks = ChunkReader.Split(text);

		Assert.Equal(text, string.Concat(chunks));
		Assert.All(chunks, c => Assert.True(c.Length <= ChunkReader.ChunkChars));
	}

	[Fact]
	public void A_piece_ends_at_a_blank_line_when_there_is_one()
	{
		var text = Paragraphs(6_000);

		var chunks = ChunkReader.Split(text);

		Assert.All(chunks.SkipLast(1), c => Assert.EndsWith("\n\n", c));
	}

	[Fact]
	public void A_text_without_any_break_is_cut_at_the_size()
	{
		var chunks = ChunkReader.Split(new string('q', 6_000), 2_500);

		Assert.Equal([2_500, 2_500, 1_000], chunks.Select(c => c.Length));
	}

	[Fact]
	public void Pieces_that_share_words_with_the_question_are_chosen_with_the_first_one()
	{
		List<string> chunks = [.. Enumerable.Range(0, 10).Select(i => $"chunk {i} about weather")];
		chunks[6] = "the invoice number is 4471 and the invoice date is today";

		var chosen = ChunkReader.Select(chunks, "What is the invoice number?", 3);

		Assert.Contains(chunks[0], chosen);
		Assert.Contains(chunks[6], chosen);
		Assert.Equal(3, chosen.Count);
		Assert.Equal(chosen.OrderBy(c => chunks.IndexOf(c)), chosen);
	}

	[Fact]
	public void Without_a_shared_word_the_pieces_are_spread_over_the_text()
	{
		List<string> chunks = [.. Enumerable.Range(0, 20).Select(i => $"part {i}")];

		var chosen = ChunkReader.Select(chunks, "Summarize the main points", 5);

		Assert.Equal(5, chosen.Count);
		Assert.Equal("part 0", chosen[0]);
		Assert.True(chunks.IndexOf(chosen[^1]) >= 15, "The last piece should come from the end of the text.");
	}

	[Fact]
	public void A_text_with_few_pieces_is_read_whole()
	{
		List<string> chunks = ["a", "b", "c"];

		Assert.Equal(chunks, ChunkReader.Select(chunks, "anything", 8));
	}

	// ---- helpers ----

	/// <summary>About <paramref name="chars"/> characters of text in paragraphs of a few lines, each ending with a blank line.</summary>
	static string Paragraphs(int chars)
	{
		var text = new StringBuilder();
		for (var n = 1; text.Length < chars; n++)
			text.Append($"Paragraph {n}: the quick brown fox jumps over the lazy dog while the committee reviews budget line {n}. ")
				.Append("It then writes down every figure, compares it with last year, and moves on to the next item on the agenda.\n\n");
		return text.ToString();
	}

	static async Task<ResultMessage> AskAsync(AgentClient client, string prompt)
	{
		ResultMessage? result = null;
		await foreach (var message in client.QueryAsync(prompt))
		{
			if (message is ResultMessage r)
				result = r;
		}
		return result ?? throw new InvalidOperationException("The query ended without a result.");
	}

	static Task WithClient(ScriptedChat chat, AgentOptions runtime, Func<AgentClient, Task> body) => WithClient(chat, runtime, new AgentClientOptions(), body);

	static async Task WithClient(ScriptedChat chat, AgentOptions runtime, AgentClientOptions basis, Func<AgentClient, Task> body)
	{
		var data = Path.Combine(Path.GetTempPath(), "crewdaemon-longprompt-test-" + Guid.NewGuid().ToString("N"));
		try
		{
			await using var client = new AgentClient(new AgentClientOptions
			{
				ChatClient = chat,
				DataPath = data,
				WorkspacePath = Path.Combine(data, "workspace"),
				Runtime = runtime,
				LazyToolLoading = basis.LazyToolLoading,
			});
			await body(client);
		}
		finally
		{
			try
			{
				if (Directory.Exists(data))
					Directory.Delete(data, true);
			}
			catch (IOException)
			{
			}
		}
	}

	/// <summary>One call of the main conversation: the last user message and the tool names.</summary>
	sealed record Call(string UserText, IReadOnlyList<string> Tools);

	/// <summary>
	/// Answers the piece-reading calls with a numbered fact and the main conversation with a fixed text, and writes down what each saw.
	/// </summary>
	sealed class ScriptedChat : IChatClient
	{
		readonly object _gate = new();
		readonly List<string> _extractions = [];
		readonly List<Call> _calls = [];

		/// <summary>Makes the piece-reading calls throw.</summary>
		public bool FailExtraction { get; init; }

		/// <summary>The prompts of the piece-reading calls, in order.</summary>
		public IReadOnlyList<string> Extractions
		{
			get
			{
				lock (_gate)
					return [.. _extractions];
			}
		}

		/// <summary>The calls of the main conversation, in order.</summary>
		public IReadOnlyList<Call> Calls
		{
			get
			{
				lock (_gate)
					return [.. _calls];
			}
		}

		public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
		{
			var prompt = messages.Last().Text;
			if (prompt.Contains("Extract only the facts", StringComparison.Ordinal))
			{
				int number;
				lock (_gate)
				{
					_extractions.Add(prompt);
					number = _extractions.Count;
				}
				if (FailExtraction)
					throw new InvalidOperationException("The model is not available.");
				return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, $"- fact {number}")));
			}
			return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "- combined")));
		}

		public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
			IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			lock (_gate)
				_calls.Add(new Call(messages.Last(m => m.Role == ChatRole.User).Text, [.. (options?.Tools ?? []).Select(t => t.Name)]));
			await Task.Yield();
			yield return new ChatResponseUpdate(ChatRole.Assistant, "Done.");
		}

		public object? GetService(Type serviceType, object? serviceKey = null) => null;

		public void Dispose()
		{
		}
	}
}
