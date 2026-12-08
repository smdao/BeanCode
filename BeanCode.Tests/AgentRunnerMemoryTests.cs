using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using System.Diagnostics;
using Xunit;

namespace BeanCode.Tests;

/// <summary>How the notes reach the model: the system prompt, the question that a note answers, the context estimate, and a new embedder set with Configure.</summary>
public class AgentRunnerMemoryTests
{
	const string StoryRequest = "Tell me a story about the forest and its dragons.";
	const string KnownHeading = "What you already know about the user";

	// ---- BuildInstructions ----

	[Fact]
	public async Task The_system_prompt_lists_the_notes_in_the_order_given()
	{
		await WithClient(new RecordingChat(), null, client =>
		{
			var prompt = AgentRunner.BuildInstructions(client._services, client._runtime, ["first note", "second note", "third note"]);

			Assert.Contains(KnownHeading, prompt);
			Assert.Contains("- first note\n- second note\n- third note", prompt);
			return Task.CompletedTask;
		});
	}

	[Fact]
	public async Task The_system_prompt_has_no_notes_section_without_notes()
	{
		await WithClient(new RecordingChat(), null, client =>
		{
			Assert.DoesNotContain(KnownHeading, AgentRunner.BuildInstructions(client._services, client._runtime, []));
			return Task.CompletedTask;
		});
	}

	[Fact]
	public async Task The_extra_instructions_still_follow_the_notes()
	{
		await WithClient(new RecordingChat(), new AgentOptions { ExtraInstructions = "Always answer in Vietnamese." }, client =>
		{
			var prompt = AgentRunner.BuildInstructions(client._services, client._runtime, ["a note"]);

			Assert.True(prompt.IndexOf("- a note", StringComparison.Ordinal) < prompt.IndexOf("Always answer in Vietnamese.", StringComparison.Ordinal));
			return Task.CompletedTask;
		});
	}

	// ---- the notes in a real query ----

	[Fact]
	public async Task A_query_puts_the_saved_notes_in_the_system_prompt_oldest_first()
	{
		var chat = new RecordingChat();
		await WithClient(chat, null, async client =>
		{
			await client.Memory.SendAsync(new SaveMemory("I live in Da Lat"));
			await client.Memory.SendAsync(new SaveMemory("My cat is called Mimi"));

			await AskAsync(client, StoryRequest);

			var prompt = Assert.Single(chat.Instructions)!;
			Assert.Contains("- I live in Da Lat\n- My cat is called Mimi", prompt);
			Assert.NotEmpty(Assert.Single(chat.Tools));
		});
	}

	[Fact]
	public async Task Notes_saved_between_two_queries_are_in_the_second_prompt_and_not_in_the_first()
	{
		var chat = new RecordingChat();
		await WithClient(chat, null, async client =>
		{
			await AskAsync(client, StoryRequest);
			await client.Memory.SendAsync(new SaveMemory("I live in Da Lat"));
			await AskAsync(client, StoryRequest);

			Assert.Equal(2, chat.Instructions.Count);
			Assert.DoesNotContain("I live in Da Lat", chat.Instructions[0]);
			Assert.Contains("- I live in Da Lat", chat.Instructions[1]);
		});
	}

	[Fact]
	public async Task Only_the_newest_notes_that_fit_the_prompt_budget_are_used()
	{
		var chat = new RecordingChat();
		await WithClient(chat, new AgentOptions { MemoryPromptChars = 40 }, async client =>
		{
			await client.Memory.SendAsync(new SaveMemory("an old note of twenty-ish"));
			await client.Memory.SendAsync(new SaveMemory("a newer note of twenty"));

			await AskAsync(client, StoryRequest);

			var prompt = Assert.Single(chat.Instructions)!;
			Assert.Contains("- a newer note of twenty", prompt);
			Assert.DoesNotContain("an old note", prompt);
		});
	}

	[Fact]
	public async Task A_prompt_budget_of_zero_keeps_the_notes_out_of_the_prompt()
	{
		var chat = new RecordingChat();
		await WithClient(chat, new AgentOptions { MemoryPromptChars = 0 }, async client =>
		{
			await client.Memory.SendAsync(new SaveMemory("I live in Da Lat"));

			await AskAsync(client, StoryRequest);

			Assert.DoesNotContain("Da Lat", Assert.Single(chat.Instructions));
		});
	}

	[Fact]
	public async Task With_the_remember_tool_switched_off_the_notes_stay_out_of_the_prompt()
	{
		var chat = new RecordingChat();
		var options = new AgentClientOptions { DisallowedTools = ["remember"] };
		await WithClient(chat, null, options, async client =>
		{
			await client.Memory.SendAsync(new SaveMemory("I live in Da Lat"));

			await AskAsync(client, StoryRequest);

			var prompt = Assert.Single(chat.Instructions)!;
			Assert.DoesNotContain("Da Lat", prompt);
			Assert.DoesNotContain(KnownHeading, prompt);
		});
	}

	[Fact]
	public async Task A_question_that_a_note_answers_is_asked_with_no_tools_and_the_notes_as_the_prompt()
	{
		var chat = new RecordingChat();
		await WithClient(chat, null, async client =>
		{
			await client.Memory.SendAsync(new SaveMemory("My favorite color is blue"));

			await AskAsync(client, "What is my favorite color?");

			var prompt = Assert.Single(chat.Instructions)!;
			Assert.Contains("The user saved these notes about themselves. Answer from them:\n- My favorite color is blue", prompt);
			Assert.Empty(Assert.Single(chat.Tools));
		});
	}

	[Fact]
	public async Task The_same_question_is_not_answered_from_notes_when_the_prompt_budget_is_zero()
	{
		var chat = new RecordingChat();
		await WithClient(chat, new AgentOptions { MemoryPromptChars = 0 }, async client =>
		{
			await client.Memory.SendAsync(new SaveMemory("My favorite color is blue"));

			await AskAsync(client, "What is my favorite color?");

			Assert.NotEmpty(Assert.Single(chat.Tools));
			Assert.DoesNotContain("favorite color is blue", Assert.Single(chat.Instructions));
		});
	}

	[Fact]
	public async Task A_damaged_memory_file_does_not_stop_the_agent_loop_and_the_prompt_has_no_notes()
	{
		var chat = new RecordingChat("An answer without notes.");
		var data = Path.Combine(Path.GetTempPath(), "crewdaemon-runner-test-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(data);
		var junk = new byte[3_000].Select((_, i) => (byte)(i * 13 + 5)).ToArray();
		await File.WriteAllBytesAsync(Path.Combine(data, "memory.db"), junk);
		try
		{
			await using var client = new AgentClient(new AgentClientOptions { ChatClient = chat, DataPath = data, WorkspacePath = Path.Combine(data, "workspace") });

			var result = await AskAsync(client, StoryRequest);

			Assert.False(result.IsError);
			Assert.Equal("An answer without notes.", result.Result);
			Assert.DoesNotContain(KnownHeading, Assert.Single(chat.Instructions));
			Assert.Equal(junk, await File.ReadAllBytesAsync(Path.Combine(data, "memory.db")));
		}
		finally
		{
			Directory.Delete(data, true);
		}
	}

	// ---- AnswersFromNotes ----

	[Fact]
	public async Task The_notes_that_the_memory_returns_still_work_with_the_question_check()
	{
		using var rig = new MemoryRig(withEmbedder: false);
		await rig.SaveAllAsync("My favorite color is blue", "I live in Da Lat");
		var notes = (await rig.SendAsync(new GetRecentMemories(300))).Texts;

		Assert.True(ToolRouter.AnswersFromNotes("What is my favorite color?", notes));
		Assert.True(ToolRouter.AnswersFromNotes("Where do I live in Da Lat?", notes));
		Assert.False(ToolRouter.AnswersFromNotes("What is the weather in Paris?", notes));
		Assert.False(ToolRouter.AnswersFromNotes("What is my favorite food?", notes));
		Assert.False(ToolRouter.AnswersFromNotes("What is my favorite color?", []));
	}

	// ---- the context estimate ----

	[Fact]
	public async Task The_context_estimate_counts_the_prompt_budget_for_notes_whether_or_not_notes_exist()
	{
		var without = await InstructionTokensAsync(new AgentOptions { MemoryPromptChars = 0 }, null);
		var with300 = await InstructionTokensAsync(new AgentOptions { MemoryPromptChars = 300 }, null);
		var with1500 = await InstructionTokensAsync(new AgentOptions { MemoryPromptChars = 1_500 }, null);

		Assert.Equal((int)Math.Ceiling(300 / AgentClient.CharsPerToken), with300 - without);
		Assert.Equal((int)Math.Ceiling(1_500 / AgentClient.CharsPerToken), with1500 - without);
	}

	[Fact]
	public async Task The_context_estimate_adds_nothing_for_notes_when_the_remember_tool_is_off()
	{
		var options = new AgentClientOptions { DisallowedTools = ["remember"] };

		var without = await InstructionTokensAsync(new AgentOptions { MemoryPromptChars = 0 }, options);
		var with300 = await InstructionTokensAsync(new AgentOptions { MemoryPromptChars = 300 }, options);

		Assert.Equal(without, with300);
	}

	[Fact]
	public async Task The_context_estimate_is_synchronous_and_neither_opens_nor_waits_for_the_database()
	{
		var data = Path.Combine(Path.GetTempPath(), "crewdaemon-runner-test-" + Guid.NewGuid().ToString("N"));
		try
		{
			await using var client = new AgentClient(new AgentClientOptions { ChatClient = new NoModelChat(), DataPath = data, WorkspacePath = Path.Combine(data, "workspace"), Runtime = new AgentOptions { MemoryPromptChars = 300 } });

			// A plain return value, not a task: the compiler would refuse this line otherwise.
			ContextUsage usage = client.GetContextUsage();

			Assert.True(usage.Instructions > 0);
			Assert.False(File.Exists(Path.Combine(data, "memory.db")), "Measuring the context must not create or open the notes file.");

			// With the file locked by another program, the estimate still comes back at once.
			await client.Memory.SendAsync(new ListMemories());
			using var blocker = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(data, "memory.db")};Pooling=False");
			blocker.Open();
			using (var begin = blocker.CreateCommand())
			{
				begin.CommandText = "BEGIN EXCLUSIVE";
				begin.ExecuteNonQuery();
			}
			var watch = Stopwatch.StartNew();
			var locked = client.GetContextUsage();
			watch.Stop();
			Assert.Equal(usage.Instructions, locked.Instructions);
			Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"The estimate took {watch.Elapsed.TotalSeconds:0.0} s: it waited for the database.");
		}
		finally
		{
			try
			{
				Directory.Delete(data, true);
			}
			catch (IOException)
			{
				// A temporary folder left behind does not fail a test.
			}
		}
	}

	// ---- Configure ----

	[Fact]
	public async Task Configure_with_an_embedder_makes_the_same_hub_use_it_from_the_next_command()
	{
		var data = Path.Combine(Path.GetTempPath(), "crewdaemon-runner-test-" + Guid.NewGuid().ToString("N"));
		var embedder = new HashingEmbedder { ModelId = "configured-model" };
		try
		{
			await using var client = new AgentClient(new AgentClientOptions { ChatClient = new NoModelChat(), DataPath = data, WorkspacePath = Path.Combine(data, "workspace") });
			var hub = client.Memory;
			await hub.SendAsync(new SaveMemory("saved before the embedder"));
			Assert.Empty(embedder.Calls);
			Assert.Null((await hub.SendAsync(new GetMemoryStatus())).EmbedderModelId);

			client.Configure(new AgentClientOptions { ChatClient = new NoModelChat(), DataPath = data, WorkspacePath = Path.Combine(data, "workspace"), Embedder = embedder });
			var saved = await client.Memory.SendAsync(new SaveMemory("saved after the embedder"));

			Assert.Same(hub, client.Memory);
			Assert.Null(saved.Problem);
			Assert.Equal(["Passage:saved after the embedder"], embedder.Calls.Select(c => $"{c.Kind}:{c.Text}"));
			var status = await hub.SendAsync(new GetMemoryStatus());
			Assert.Equal(("configured-model", "configured-model", 2, 1), (status.EmbedderModelId, status.StoredModelId, status.Notes, status.MissingVectors));

			// Taking the embedder away again is just as quick, and the notes stay.
			client.Configure(new AgentClientOptions { ChatClient = new NoModelChat(), DataPath = data, WorkspacePath = Path.Combine(data, "workspace") });
			Assert.Null((await hub.SendAsync(new GetMemoryStatus())).EmbedderModelId);
			Assert.Equal(2, (await hub.SendAsync(new ListMemories())).Total);
		}
		finally
		{
			try
			{
				Directory.Delete(data, true);
			}
			catch (IOException)
			{
				// A temporary folder left behind does not fail a test.
			}
		}
	}

	[Fact]
	public async Task Configure_keeps_the_notes_and_the_hub_when_only_other_options_change()
	{
		await WithClient(new RecordingChat(), null, async client =>
		{
			var hub = client.Memory;
			await hub.SendAsync(new SaveMemory("I live in Da Lat"));

			client.Configure(new AgentClientOptions { ChatClient = new RecordingChat(), DataPath = client._options.DataPath, WorkspacePath = client._options.WorkspacePath, Runtime = new AgentOptions { MemoryPromptChars = 100 } });

			Assert.Same(hub, client.Memory);
			Assert.Equal(["I live in Da Lat"], (await client.Memory.SendAsync(new ListMemories())).Hits.Select(h => h.Text));
		});
	}

	// ---- helpers ----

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

	/// <summary>The instruction tokens of the context estimate for a client with these runtime options.</summary>
	static async Task<int> InstructionTokensAsync(AgentOptions runtime, AgentClientOptions? basis)
	{
		var instructions = 0;
		await WithClient(new RecordingChat(), runtime, basis, client =>
		{
			instructions = client.GetContextUsage().Instructions;
			return Task.CompletedTask;
		});
		return instructions;
	}

	static Task WithClient(RecordingChat chat, AgentOptions? runtime, Func<AgentClient, Task> body) => WithClient(chat, runtime, null, body);

	static Task WithClient(RecordingChat chat, AgentOptions? runtime, AgentClientOptions? basis, Func<AgentClient, Task> body) => WithClientCore(chat, runtime, basis, body);

	static async Task WithClientCore(RecordingChat chat, AgentOptions? runtime, AgentClientOptions? basis, Func<AgentClient, Task> body)
	{
		var data = Path.Combine(Path.GetTempPath(), "crewdaemon-runner-test-" + Guid.NewGuid().ToString("N"));
		try
		{
			await using var client = new AgentClient(new AgentClientOptions
			{
				ChatClient = chat,
				DataPath = data,
				WorkspacePath = Path.Combine(data, "workspace"),
				Runtime = runtime,
				DisallowedTools = basis?.DisallowedTools ?? [],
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
				// A temporary folder left behind does not fail a test.
			}
		}
	}
}
