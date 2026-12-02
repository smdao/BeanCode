using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// Pins the texts that the remember and recall tools and the /memory command return, so the move to the vector memory module
/// does not change what the user and the model see. Written against the text-file store first; the two deliberate changes are
/// newest first with a hint line for several notes (FR-017), and forget in the /memory usage line.
/// </summary>
public class MemoryResultStringTests
{
	const string LinePattern = @"- \d{4}-\d{2}-\d{2} \d{2}:\d{2} · ";

	[Fact]
	public async Task Remember_confirms_with_the_note_and_the_count()
	{
		await WithClient(async client =>
		{
			Assert.Equal("Saved to memory: \"I live in Da Lat\" (1 note in memory).", await client.CallToolAsync("remember", """{"note":"I live in Da Lat"}"""));
			Assert.Equal("Saved to memory: \"My cat is called Mimi\" (2 notes in memory).", await client.CallToolAsync("remember", """{"note":"My cat is called Mimi"}"""));
		});
	}

	[Fact]
	public async Task Recall_on_an_empty_store_says_nothing_was_saved()
	{
		await WithClient(async client =>
		{
			Assert.Equal("Memory is empty. Nothing has been saved with remember yet.", await client.CallToolAsync("recall", """{"query":"cat"}"""));
			Assert.Equal("Memory is empty. Nothing has been saved with remember yet.", await client.CallToolAsync("recall", "{}"));
		});
	}

	[Fact]
	public async Task Recall_with_no_match_names_the_query_and_the_note_count()
	{
		await WithClient(async client =>
		{
			await client.CallToolAsync("remember", """{"note":"I live in Da Lat"}""");

			Assert.Equal(
				"No saved notes match \"zebra\". Memory has 1 note(s); call recall with an empty query to see them all.",
				await client.CallToolAsync("recall", """{"query":"  zebra  "}"""));
		});
	}

	[Fact]
	public async Task Recall_with_one_match_lists_the_dated_line()
	{
		await WithClient(async client =>
		{
			await client.CallToolAsync("remember", """{"note":"I live in Da Lat"}""");
			await client.CallToolAsync("remember", """{"note":"My cat is called Mimi"}""");

			var result = await client.CallToolAsync("recall", """{"query":"Lat"}""");

			Assert.NotNull(result);
			Assert.Matches("^1 saved note\\(s\\):\n" + LinePattern + "I live in Da Lat$", result);
		});
	}

	[Fact]
	public async Task Recall_with_an_empty_query_returns_every_note()
	{
		await WithClient(async client =>
		{
			await client.CallToolAsync("remember", """{"note":"I live in Da Lat"}""");
			await client.CallToolAsync("remember", """{"note":"My cat is called Mimi"}""");

			var result = await client.CallToolAsync("recall", """{"query":""}""");

			Assert.NotNull(result);
			Assert.StartsWith("2 saved note(s):\n", result);
			var lines = result.Split('\n');
			Assert.Matches("^" + LinePattern + "I live in Da Lat$", lines.Single(l => l.EndsWith("Da Lat", StringComparison.Ordinal)));
			Assert.Matches("^" + LinePattern + "My cat is called Mimi$", lines.Single(l => l.EndsWith("Mimi", StringComparison.Ordinal)));
		});
	}

	[Fact]
	public async Task Recall_with_only_short_words_returns_every_note()
	{
		await WithClient(async client =>
		{
			await client.CallToolAsync("remember", """{"note":"I live in Da Lat"}""");

			var result = await client.CallToolAsync("recall", """{"query":"is it?"}""");

			Assert.NotNull(result);
			Assert.Matches("^1 saved note\\(s\\):\n" + LinePattern + "I live in Da Lat$", result);
		});
	}

	[Fact]
	public async Task Recall_lists_several_notes_newest_first_and_ends_with_a_hint()
	{
		await WithClient(async client =>
		{
			await client.CallToolAsync("remember", """{"note":"I live in Da Lat"}""");
			await client.CallToolAsync("remember", """{"note":"My cat is called Mimi"}""");

			var result = await client.CallToolAsync("recall", "{}");

			Assert.NotNull(result);
			var lines = result.Split('\n');
			// FR-017: the newest note comes first, and one line says the newest note is right.
			Assert.Equal(4, lines.Length);
			Assert.Equal("2 saved note(s):", lines[0]);
			Assert.Matches("^" + LinePattern + "My cat is called Mimi$", lines[1]);
			Assert.Matches("^" + LinePattern + "I live in Da Lat$", lines[2]);
			Assert.Equal("If notes on the same topic differ, the newest one is correct.", lines[3]);
		});
	}

	[Fact]
	public async Task Memory_command_adds_a_note_and_counts_it()
	{
		await WithClient(async client =>
		{
			Assert.Equal("Saved to memory (1 note).", await RunMemoryAsync(client, "add I live in Da Lat"));
			Assert.Equal("Saved to memory (2 notes).", await RunMemoryAsync(client, "add   My cat is called Mimi  "));
		});
	}

	[Fact]
	public async Task Memory_command_on_an_empty_store_points_to_add()
	{
		await WithClient(async client =>
			Assert.Equal("Memory is empty. Add a note with /memory add TEXT.", await RunMemoryAsync(client, "")));
	}

	[Fact]
	public async Task Memory_command_lists_the_notes_oldest_first()
	{
		await WithClient(async client =>
		{
			await RunMemoryAsync(client, "add I live in Da Lat");
			await RunMemoryAsync(client, "add My cat is called Mimi");

			var lines = (await RunMemoryAsync(client, "")).Split('\n');

			Assert.Equal(3, lines.Length);
			Assert.Equal("2 note(s):", lines[0]);
			Assert.Matches("^" + LinePattern + "I live in Da Lat$", lines[1]);
			Assert.Matches("^" + LinePattern + "My cat is called Mimi$", lines[2]);
		});
	}

	[Fact]
	public async Task Memory_command_keeps_its_description_and_aliases()
	{
		await WithClient(client =>
		{
			var command = client.Commands.First(c => c.Name == "memory");

			Assert.Equal("List or add notes that are kept for later chats", command.Description);
			Assert.Null(command.Aliases);
			Assert.Equal("/memory [add TEXT | forget N]", command.Usage);
			return Task.CompletedTask;
		});
	}

	[Fact]
	public async Task Remember_and_recall_keep_their_tool_definitions()
	{
		await WithClient(client =>
		{
			var remember = ToolInfoFor(client, "remember");
			var recall = ToolInfoFor(client, "recall");

			Assert.Equal("Remember", remember.Title);
			Assert.Equal("Saves a fact or preference that stays available in future chats.", remember.Purpose);
			Assert.False(remember.ReadOnly);
			Assert.False(remember.RequiresApproval);
			Assert.Equal("Recall", recall.Title);
			Assert.Equal("Looks up saved facts and preferences by meaning or by words.", recall.Purpose);
			Assert.True(recall.ReadOnly);
			Assert.False(recall.RequiresApproval);
			return Task.CompletedTask;
		});
	}

	// ---- remember: the exact repeat, the trimmed note, the related-note sentence ----

	[Fact]
	public async Task Remember_trims_the_note_and_an_exact_repeat_does_not_add_a_second_note()
	{
		await WithClient(async client =>
		{
			Assert.Equal("Saved to memory: \"I live in Da Lat\" (1 note in memory).", await client.CallToolAsync("remember", """{"note":"  I live in Da Lat  "}"""));
			Assert.Equal("Saved to memory: \"I live in Da Lat\" (1 note in memory).", await client.CallToolAsync("remember", """{"note":"I live in Da Lat"}"""));
		});
	}

	[Fact]
	public async Task Remember_names_a_related_note_and_cuts_a_long_one_at_80_characters()
	{
		var longNote = "My favorite dish is bun bo Hue and I eat it every Sunday morning with my family and my friends";
		Assert.True(longNote.Length > 80);
		var vectors = new Dictionary<string, float[]> { [longNote] = [1f, 0f, 0f], ["My favorite dish is pho"] = MemoryRig.Angle(0.7) };

		await WithClient(Embedding(vectors), async client =>
		{
			Assert.Equal($"Saved to memory: \"{longNote}\" (1 note in memory).", await client.CallToolAsync("remember", Json(longNote)));

			var result = await client.CallToolAsync("remember", Json("My favorite dish is pho"));

			Assert.Equal(
				"Saved to memory: \"My favorite dish is pho\" (2 notes in memory)."
				+ $" A related note already exists (note 1): \"{longNote[..80]}…\"."
				+ " If it is outdated, ask the user whether to replace it; they can remove it with /memory forget 1.",
				result);
		});
	}

	[Fact]
	public async Task Remember_quotes_a_short_related_note_whole_and_gives_its_number()
	{
		var vectors = new Dictionary<string, float[]> { ["I live in Da Lat"] = [1f, 0f, 0f], ["I like tea"] = [0f, 0f, 1f], ["I live near Da Lat market"] = MemoryRig.Angle(0.7) };

		await WithClient(Embedding(vectors), async client =>
		{
			await client.CallToolAsync("remember", Json("I like tea"));
			await client.CallToolAsync("remember", Json("I live in Da Lat"));

			var result = await client.CallToolAsync("remember", Json("I live near Da Lat market"));

			Assert.Equal(
				"Saved to memory: \"I live near Da Lat market\" (3 notes in memory)."
				+ " A related note already exists (note 2): \"I live in Da Lat\"."
				+ " If it is outdated, ask the user whether to replace it; they can remove it with /memory forget 2.",
				result);
		});
	}

	[Fact]
	public async Task Remember_of_the_same_fact_in_other_words_replaces_the_note_and_adds_no_sentence()
	{
		var vectors = new Dictionary<string, float[]> { ["I live in Da Lat"] = [1f, 0f, 0f], ["My home is Da Lat"] = MemoryRig.Angle(0.97) };

		await WithClient(Embedding(vectors), async client =>
		{
			await client.CallToolAsync("remember", Json("I live in Da Lat"));

			var result = await client.CallToolAsync("remember", Json("My home is Da Lat"));

			Assert.Equal("Saved to memory: \"My home is Da Lat\" (1 note in memory).", result);
			var all = await client.CallToolAsync("recall", "{}");
			Assert.Contains("My home is Da Lat", all);
			Assert.DoesNotContain("I live in Da Lat", all);
		});
	}

	[Theory]
	[InlineData("{}")]
	[InlineData("""{"note":""}""")]
	[InlineData("""{"note":"   "}""")]
	public async Task Remember_without_a_note_is_an_error_and_saves_nothing(string arguments)
	{
		await WithClient(async client =>
		{
			Assert.Equal("Error: 'note' is required", await client.CallToolAsync("remember", arguments));
			Assert.Equal("Memory is empty. Nothing has been saved with remember yet.", await client.CallToolAsync("recall", "{}"));
		});
	}

	// ---- recall: order, hint line, matches by meaning ----

	[Fact]
	public async Task Recall_with_two_matches_among_three_notes_lists_the_newest_first_and_ends_with_the_hint()
	{
		await WithClient(async client =>
		{
			await client.CallToolAsync("remember", Json("Mimi is a cat"));
			await client.CallToolAsync("remember", Json("Tea is good"));
			await client.CallToolAsync("remember", Json("Mimi likes fish"));

			var lines = (await client.CallToolAsync("recall", """{"query":"mimi"}"""))!.Split('\n');

			Assert.Equal(4, lines.Length);
			Assert.Equal("2 saved note(s):", lines[0]);
			Assert.Matches("^" + LinePattern + "Mimi likes fish$", lines[1]);
			Assert.Matches("^" + LinePattern + "Mimi is a cat$", lines[2]);
			Assert.Equal("If notes on the same topic differ, the newest one is correct.", lines[3]);
		});
	}

	[Fact]
	public async Task Recall_with_one_match_has_no_hint_line()
	{
		await WithClient(async client =>
		{
			await client.CallToolAsync("remember", Json("Mimi is a cat"));
			await client.CallToolAsync("remember", Json("Tea is good"));

			var result = await client.CallToolAsync("recall", """{"query":"tea"}""");

			Assert.DoesNotContain("newest one is correct", result);
			Assert.Equal(2, result!.Split('\n').Length);
		});
	}

	[Fact]
	public async Task Recall_lists_notes_found_by_meaning_newest_first_whatever_their_score()
	{
		var vectors = new Dictionary<string, float[]>
		{
			["alpha fact"] = MemoryRig.Angle(0.96),   // the older note is the closer one
			["bravo fact"] = MemoryRig.Angle(0.8),
			["compass heading"] = MemoryRig.Angle(1.0),
		};

		await WithClient(Embedding(vectors, duplicate: 0.999), async client =>
		{
			await client.CallToolAsync("remember", Json("alpha fact"));
			await client.CallToolAsync("remember", Json("bravo fact"));

			var lines = (await client.CallToolAsync("recall", """{"query":"compass heading"}"""))!.Split('\n');

			Assert.Equal("2 saved note(s):", lines[0]);
			Assert.EndsWith("bravo fact", lines[1]);
			Assert.EndsWith("alpha fact", lines[2]);
			Assert.Equal("If notes on the same topic differ, the newest one is correct.", lines[3]);
		});
	}

	[Fact]
	public async Task Recall_with_one_match_by_meaning_lists_one_line_and_no_hint()
	{
		var vectors = new Dictionary<string, float[]> { ["home note"] = [1f, 0f, 0f], ["tea note"] = [0f, 1f, 0f], ["dwelling"] = [1f, 0f, 0f] };

		await WithClient(Embedding(vectors), async client =>
		{
			await client.CallToolAsync("remember", Json("home note"));
			await client.CallToolAsync("remember", Json("tea note"));

			var result = await client.CallToolAsync("recall", """{"query":"dwelling"}""");

			Assert.Matches("^1 saved note\\(s\\):\n" + LinePattern + "home note$", result);
		});
	}

	// ---- recall stays small ----

	// Fix round 1 (S4): the old version of this test pinned the LOSS of the hint line (the generic cut took the last 2,500+ characters off the
	// end). The requirement changed: recall drops the oldest notes it would show, so the whole answer stays within the limit and still ends
	// with the hint; the count in the first line is the number shown.
	[Fact]
	public async Task Recall_with_many_notes_shows_only_the_newest_that_fit_the_tool_result_limit_and_still_ends_with_the_hint()
	{
		const string hint = "If notes on the same topic differ, the newest one is correct.";
		var limits = AgentOptions.ForAppleIntelligence();
		Assert.Equal(2_500, limits.MaxToolResultChars);

		await WithClient(dataPath => new AgentClientOptions { ChatClient = new NoModelChat(), DataPath = dataPath, WorkspacePath = Path.Combine(dataPath, "workspace"), Runtime = AgentOptions.ForAppleIntelligence() }, async (client, _) =>
		{
			for (var i = 1; i <= 80; i++)
				Assert.Null((await client.Memory.SendAsync(new SaveMemory($"note number {i:00} about something the user said at some length"))).Problem);
			var newestFirst = (await client.Memory.SendAsync(new ListMemories())).Hits.OrderByDescending(h => h.Number).Select(h => h.Line).ToList();
			string Expected(int shown) => $"{shown} saved note(s):\n{string.Join("\n", newestFirst.Take(shown))}\n{hint}";
			Assert.True(Expected(80).Length > 2_500, "The test needs more notes than fit.");

			var result = (await client.CallToolAsync("recall", "{}"))!;

			// The most notes that fit: that many (and no fewer) of the newest, the count says so, the hint is the last line, nothing was cut.
			var shown = Enumerable.Range(2, 79).Last(n => Expected(n).Length <= 2_500);
			Assert.True(shown is > 10 and < 80, $"{shown} notes fit; the test data is off.");
			Assert.Equal(Expected(shown), result);
			Assert.True(result.Length <= limits.MaxToolResultChars);
			Assert.Equal(hint, result.Split('\n')[^1]);
			Assert.StartsWith($"{shown} saved note(s):\n", result);
			Assert.Equal(shown + 2, result.Split('\n').Length);
			Assert.Contains("note number 80 ", result);
			Assert.DoesNotContain("note number 01 ", result);
			Assert.DoesNotContain("truncated", result);
		});
	}

	[Fact]
	public async Task Recall_keeps_every_note_when_the_answer_is_exactly_at_the_limit_and_drops_only_the_oldest_when_it_is_one_over()
	{
		var (full, _) = await RecallWithLimitAsync(100_000, 12);
		Assert.EndsWith("the newest one is correct.", full);
		Assert.StartsWith("12 saved note(s):\n", full);

		var (atLimit, _) = await RecallWithLimitAsync(full.Length, 12);
		var (oneOver, newest) = await RecallWithLimitAsync(full.Length - 1, 12);

		// Few notes: exactly as before (the times in the lines can differ between the clients, the shape and length cannot).
		Assert.Equal(full.Length, atLimit.Length);
		Assert.StartsWith("12 saved note(s):\n", atLimit);
		Assert.Equal(12 + 2, atLimit.Split('\n').Length);
		Assert.Contains("short note 01", atLimit);
		Assert.True(oneOver.Length <= full.Length - 1);
		Assert.Equal($"11 saved note(s):\n{string.Join("\n", newest.Take(11))}\nIf notes on the same topic differ, the newest one is correct.", oneOver);
		Assert.DoesNotContain("short note 01", oneOver); // the oldest went
		Assert.Contains("short note 12", oneOver);
	}

	[Fact]
	public async Task Recall_with_a_single_note_longer_than_the_limit_is_still_cut_by_the_generic_limit()
	{
		// The documented limit of the fix: a note is meant to be one short fact; if one is longer than the whole answer may be, it is shown alone
		// and the generic cut applies (so the hint can still be lost here, and only here).
		await WithClient(dataPath => new AgentClientOptions { ChatClient = new NoModelChat(), DataPath = dataPath, WorkspacePath = Path.Combine(dataPath, "workspace"), Runtime = AgentOptions.ForAppleIntelligence() }, async (client, _) =>
		{
			await client.Memory.SendAsync(new SaveMemory("a short note"));
			await client.Memory.SendAsync(new SaveMemory(new string('q', 3_000)));

			var result = (await client.CallToolAsync("recall", "{}"))!;

			Assert.StartsWith("1 saved note(s):\n", result);
			Assert.Contains("…[truncated,", result);
			Assert.DoesNotContain("a short note", result);
		});
	}

	static async Task<(string Result, List<string> NewestFirstLines)> RecallWithLimitAsync(int limit, int notes)
	{
		(string Result, List<string> Lines) outcome = default!;
		await WithClient(dataPath => new AgentClientOptions { ChatClient = new NoModelChat(), DataPath = dataPath, WorkspacePath = Path.Combine(dataPath, "workspace"), Runtime = new AgentOptions { MaxToolResultChars = limit } }, async (client, _) =>
		{
			for (var i = 1; i <= notes; i++)
				await client.Memory.SendAsync(new SaveMemory($"short note {i:00}"));
			var lines = (await client.Memory.SendAsync(new ListMemories())).Hits.OrderByDescending(h => h.Number).Select(h => h.Line).ToList();
			outcome = ((await client.CallToolAsync("recall", "{}"))!, lines);
		});
		return outcome;
	}

	[Fact]
	public async Task Recall_that_fits_is_not_cut_and_keeps_its_hint_line()
	{
		await WithClient(dataPath => new AgentClientOptions { ChatClient = new NoModelChat(), DataPath = dataPath, WorkspacePath = Path.Combine(dataPath, "workspace"), Runtime = AgentOptions.ForAppleIntelligence() }, async (client, _) =>
		{
			for (var i = 1; i <= 12; i++)
				await client.CallToolAsync("remember", Json($"short note {i:00}"));

			var result = await client.CallToolAsync("recall", "{}");

			Assert.True(result!.Length <= 2_500);
			Assert.DoesNotContain("truncated", result);
			Assert.EndsWith("If notes on the same topic differ, the newest one is correct.", result);
			Assert.Equal(12 + 2, result.Split('\n').Length);
		});
	}

	[Fact]
	public void Apple_intelligence_keeps_its_limits_for_tool_results_and_prompt_notes()
	{
		var apple = AgentOptions.ForAppleIntelligence();

		Assert.Equal(2_500, apple.MaxToolResultChars);
		Assert.Equal(300, apple.MemoryPromptChars);
		Assert.Equal(4_096, apple.ContextTokens);
	}

	// ---- the /memory command ----

	[Fact]
	public async Task Memory_command_forgets_a_note_by_number_and_counts_what_is_left()
	{
		await WithClient(async client =>
		{
			foreach (var note in new[] { "first note", "second note", "third note" })
				await RunMemoryAsync(client, "add " + note);

			Assert.Equal("Forgot note 2 (2 notes left).", await RunMemoryAsync(client, "forget 2"));
			Assert.EndsWith("third note", (await RunMemoryAsync(client, "")).Split('\n')[2]);
			Assert.Equal("Forgot note 1 (1 note left).", await RunMemoryAsync(client, "forget 1"));
			Assert.Equal("Forgot note 1 (0 notes left).", await RunMemoryAsync(client, "FORGET 1"));
			Assert.Equal("Memory is empty. Add a note with /memory add TEXT.", await RunMemoryAsync(client, ""));
		});
	}

	[Theory]
	[InlineData("forget 5")]
	[InlineData("forget 0")]
	[InlineData("forget -1")]
	public async Task Memory_command_says_when_there_is_no_such_note(string args)
	{
		await WithClient(async client =>
		{
			await RunMemoryAsync(client, "add only note");
			var number = args["forget ".Length..];

			Assert.Equal($"There is no note {number}. /memory lists them; the Nth line is note N.", await RunMemoryAsync(client, args));
			Assert.StartsWith("1 note(s):", await RunMemoryAsync(client, ""));
		});
	}

	[Theory]
	[InlineData("forget")]
	[InlineData("forget ")]
	[InlineData("forget abc")]
	[InlineData("forget 1.5")]
	[InlineData("forget two")]
	public async Task Memory_command_shows_the_usage_when_the_number_is_missing_or_not_a_number(string args)
	{
		await WithClient(async client =>
		{
			await RunMemoryAsync(client, "add only note");

			Assert.Equal("Usage: /memory forget N", await RunMemoryAsync(client, args));
			Assert.StartsWith("1 note(s):", await RunMemoryAsync(client, ""));
		});
	}

	[Fact]
	public async Task Memory_command_add_of_only_spaces_saves_nothing_and_says_so()
	{
		await WithClient(async client =>
		{
			Assert.Equal("Nothing to save.", await RunMemoryAsync(client, "add    "));
			Assert.Equal("Memory is empty. Add a note with /memory add TEXT.", await RunMemoryAsync(client, ""));
		});
	}

	[Fact]
	public async Task Memory_command_lines_are_the_same_dated_lines_the_recall_tool_gives()
	{
		await WithClient(async client =>
		{
			await RunMemoryAsync(client, "add I live in Da Lat");
			var hits = (await client.Memory.SendAsync(new ListMemories())).Hits;

			Assert.Equal($"1 note(s):\n{hits[0].Line}", await RunMemoryAsync(client, ""));
			Assert.Equal($"1 saved note(s):\n{hits[0].Line}", await client.CallToolAsync("recall", "{}"));
		});
	}

	// ---- the memory file cannot be used: the Problem text is shown as it is ----

	[Fact]
	public async Task When_the_memory_file_is_damaged_every_tool_and_command_shows_the_same_problem_text_and_the_file_is_left_alone()
	{
		byte[] junk = [.. Enumerable.Range(0, 3_000).Select(i => (byte)(i * 17 + 3))];
		await WithClient(dataPath =>
		{
			Directory.CreateDirectory(dataPath);
			File.WriteAllBytes(Path.Combine(dataPath, "memory.db"), junk);
			return new AgentClientOptions { ChatClient = new NoModelChat(), DataPath = dataPath, WorkspacePath = Path.Combine(dataPath, "workspace") };
		}, async (client, dataPath) =>
		{
			var results = new[]
			{
				await client.CallToolAsync("remember", Json("I live in Da Lat")),
				await client.CallToolAsync("recall", "{}"),
				await client.CallToolAsync("recall", """{"query":"Lat"}"""),
				await RunMemoryAsync(client, ""),
				await RunMemoryAsync(client, "add I live in Da Lat"),
				await RunMemoryAsync(client, "forget 1"),
			};

			foreach (var result in results)
			{
				Assert.StartsWith("Memory is unavailable: ", result);
				Assert.EndsWith(" The file memory.db was left unchanged.", result);
			}
			Assert.Equal(junk, await File.ReadAllBytesAsync(Path.Combine(dataPath, "memory.db")));
		});
	}

	// ---- the tool definitions did not change ----

	[Fact]
	public async Task Remember_and_recall_keep_their_names_descriptions_and_schemas_byte_for_byte()
	{
		await WithClient(client =>
		{
			var remember = AgentTools.CreateRemember(client._services);
			var recall = AgentTools.CreateRecall(client._services);

			Assert.Equal("remember", remember.Name);
			Assert.Equal("Save a short fact or preference to long-term memory so it is available in future chats. Use it when the user asks you to remember something.", remember.Description);
			AssertSchema("""{"type":"object","properties":{"note":{"type":"string","description":"One short, self-contained fact"}},"required":["note"],"title":"remember_arguments"}""", remember.JsonSchema.GetRawText());

			Assert.Equal("recall", recall.Name);
			Assert.Equal("Look up facts and preferences saved with remember in earlier chats, by meaning or by words. Use it when the user refers to something they told you before.", recall.Description);
			AssertSchema("""{"type":"object","properties":{"query":{"type":"string","description":"Words to look for. Leave empty to get every note"}},"title":"recall_arguments"}""", recall.JsonSchema.GetRawText());
			return Task.CompletedTask;
		});
	}

	static void AssertSchema(string expected, string actual) =>
		Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual)), $"The schema changed.\nExpected: {expected}\nActual:   {actual}");

	static string Json(string note) => System.Text.Json.JsonSerializer.Serialize(new { note });

	/// <summary>Client options with a fake embedder that gives each listed text its vector and (0, 0, 1) to any other.</summary>
	static Func<string, AgentClientOptions> Embedding(IReadOnlyDictionary<string, float[]> vectors, double duplicate = 0.9) =>
		dataPath => new AgentClientOptions
		{
			ChatClient = new NoModelChat(),
			DataPath = dataPath,
			WorkspacePath = Path.Combine(dataPath, "workspace"),
			Embedder = MemoryRig.Mapped(vectors, duplicate),
		};

	static Task WithClient(Func<string, AgentClientOptions> options, Func<AgentClient, Task> body) => WithClient(options, (client, _) => body(client));

	static async Task WithClient(Func<string, AgentClientOptions> options, Func<AgentClient, string, Task> body)
	{
		var data = Path.Combine(Path.GetTempPath(), "crewdaemon-memory-test-" + Guid.NewGuid().ToString("N"));
		try
		{
			var client = new AgentClient(options(data));
			try
			{
				await body(client, data);
			}
			finally
			{
				await client.DisposeAsync();
			}
		}
		finally
		{
			if (Directory.Exists(data))
				Directory.Delete(data, true);
		}
	}

	static ToolInfo ToolInfoFor(AgentClient client, string name) => AgentClient.BuiltInTools.Single(t => t.Name == name);

	static async Task<string> RunMemoryAsync(AgentClient client, string args)
	{
		var command = client.Commands.First(c => c.Name == "memory");
		return (await command.Run(new CommandContext(client, args, default))).Output;
	}

	static async Task WithClient(Func<AgentClient, Task> body)
	{
		var data = Path.Combine(Path.GetTempPath(), "crewdaemon-memory-test-" + Guid.NewGuid().ToString("N"));
		try
		{
			var client = new AgentClient(new AgentClientOptions { ChatClient = new UnusedChat(), DataPath = data, WorkspacePath = Path.Combine(data, "workspace") });
			try
			{
				await body(client);
			}
			finally
			{
				await client.DisposeAsync();
			}
		}
		finally
		{
			if (Directory.Exists(data))
				Directory.Delete(data, true);
		}
	}

	sealed class UnusedChat : IChatClient
	{
		public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new InvalidOperationException("The model should not be called.");
		public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new InvalidOperationException("The model should not be called.");
		public object? GetService(Type serviceType, object? serviceKey = null) => null;
		public void Dispose() { }
	}
}
