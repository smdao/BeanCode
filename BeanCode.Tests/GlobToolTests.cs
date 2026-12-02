using System.Text.RegularExpressions;
using BeanCode.Harness.Core.Agent;
using BeanCode.Sdk;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// Glob over a real folder, through the client: a small workspace lists each file with its size and date as before; the folders of tools and builds are left out; and an answer never goes past
/// what a tool result may hold, however many files match, so a coding agent in a big repository cannot fill a small model's window with one listing (found on Apple Intelligence: 24,000 to
/// 33,000 tokens against a window of 8,192).
/// </summary>
public class GlobToolTests
{
	static string NewFolder()
	{
		var folder = Path.Combine(Path.GetTempPath(), "beancode-glob-test-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		return folder;
	}

	static AgentClient Client(string folder, int resultChars = 4_000) => new(new AgentClientOptions
	{
		ChatClient = new NoModelChat(),
		DataPath = Path.Combine(folder, "data"),
		WorkspacePath = Path.Combine(folder, "w"),
		Runtime = new AgentOptions { MaxToolResultChars = resultChars },
	});

	static void Touch(string folder, string relative, string text = "x")
	{
		var path = Path.Combine(folder, "w", relative);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, text);
	}

	static async Task<string> GlobAsync(AgentClient client, string pattern = "*") =>
		await client.CallToolAsync("Glob", $$"""{"pattern":"{{pattern}}"}""") ?? throw new InvalidOperationException("Glob is not offered");

	[Fact]
	public async Task A_small_workspace_lists_each_file_with_its_size_and_date()
	{
		var folder = NewFolder();
		try
		{
			Touch(folder, "src/a.txt", "hello");
			Touch(folder, "notes.md");
			await using var client = Client(folder);

			var text = await GlobAsync(client);

			Assert.StartsWith("2 file(s) in workspace:\n", text);
			Assert.Contains("src/a.txt · ", text);
			Assert.Matches(@"notes\.md · .+ · \d{4}-\d{2}-\d{2} \d{2}:\d{2}", text);
			Assert.DoesNotContain("not shown", text);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task The_folders_of_tools_and_builds_are_not_listed()
	{
		var folder = NewFolder();
		try
		{
			Touch(folder, "src/real.txt");
			foreach (var skipped in new[] { "node_modules/pkg", "bin/Debug", "obj/Debug", ".git/objects", "Pods/Lib", ".build/x" })
				Touch(folder, $"{skipped}/junk.txt");
			await using var client = Client(folder);

			var text = await GlobAsync(client, "*.txt");

			Assert.StartsWith("1 file(s) in workspace:\n", text);
			Assert.Contains("src/real.txt", text);
			Assert.DoesNotContain("junk.txt", text);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task A_long_list_is_cut_to_what_a_tool_result_may_hold_and_says_how_many_files_are_left()
	{
		var folder = NewFolder();
		try
		{
			for (var i = 0; i < 600; i++)
				Touch(folder, $"docs{i % 30:D2}/file-{i:D4}.md");
			await using var client = Client(folder, resultChars: 2_500);

			var text = await GlobAsync(client, "*.md");

			Assert.True(text.Length <= 2_500, $"{text.Length} chars");
			Assert.StartsWith("600 file(s) in workspace, newest first, paths only", text);
			// The answer cut itself at a name; the generic cut of a tool result did not have to.
			Assert.DoesNotContain("[truncated", text);
			var shown = Regex.Matches(text, @"file-\d{4}\.md").Count;
			var left = int.Parse(Regex.Match(text, @"…and (\d+) more file\(s\) not shown; use a narrower pattern\.").Groups[1].Value);
			Assert.InRange(shown, 1, 599);
			Assert.Equal(600, shown + left);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task One_folder_with_thousands_of_matches_stays_inside_the_budget_too()
	{
		var folder = NewFolder();
		try
		{
			for (var i = 0; i < 3_000; i++)
				Touch(folder, $"big/item-{i:D5}.txt", string.Empty);
			await using var client = Client(folder, resultChars: 2_500);

			var text = await GlobAsync(client, "*.txt");

			Assert.True(text.Length <= 2_500, $"{text.Length} chars");
			Assert.StartsWith("3000 file(s) in workspace", text);
			Assert.Matches(@"…and \d+ more file\(s\) not shown", text);
			Assert.Contains("\nbig/item-", text);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task The_answer_follows_the_budget_the_host_gives()
	{
		var folder = NewFolder();
		try
		{
			for (var i = 0; i < 400; i++)
				Touch(folder, $"docs{i % 20:D2}/file-{i:D4}.md");
			await using var small = Client(folder, resultChars: 1_000);
			await using var large = Client(folder, resultChars: 4_000);

			var shortText = await GlobAsync(small, "*.md");
			var longText = await GlobAsync(large, "*.md");

			Assert.True(shortText.Length <= 1_000, $"{shortText.Length} chars");
			Assert.True(longText.Length <= 4_000, $"{longText.Length} chars");
			Assert.True(longText.Length > shortText.Length);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task A_pattern_with_no_match_still_names_a_few_files()
	{
		var folder = NewFolder();
		try
		{
			Touch(folder, "a.md");
			Touch(folder, "b.md");
			await using var client = Client(folder);

			var text = await GlobAsync(client, "*.zzz");

			Assert.StartsWith("No files match '*.zzz'. All 2 file(s) in the workspace:", text);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public void The_workspace_listing_stops_at_the_number_of_files_the_caller_asks_for()
	{
		var folder = NewFolder();
		try
		{
			var workspace = new Workspace(Path.Combine(folder, "w"));
			for (var i = 0; i < 10; i++)
				Touch(folder, $"f{i}.txt");

			Assert.Equal(3, workspace.EnumerateAllFiles(maxFiles: 3).Count());
			Assert.Equal(10, workspace.EnumerateAllFiles().Count());
			Assert.Equal(10, workspace.EnumerateAllFiles(maxFiles: 50).Count());
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}
}
