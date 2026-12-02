using BeanCode.Harness.Core.Agent;
using BeanCode.Sdk;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// A small model copies what a list shows. Found on Apple Intelligence in a repository whose notes live in <c>.req/</c>: Glob printed the folder once and then bare names, Read was asked for the bare
/// name, answered "file not found. Use Glob", and Glob sent the model back to the same list, eleven times in a row. Glob now prints whole paths, and a tool that is given a name without its folder
/// says where a file of that name is.
/// </summary>
public class FileNotFoundToolTests
{
	static string NewFolder()
	{
		var folder = Path.Combine(Path.GetTempPath(), "beancode-notfound-test-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		return folder;
	}

	static AgentClient Client(string folder, int resultChars = 2_500) => new(new AgentClientOptions
	{
		ChatClient = new NoModelChat(),
		DataPath = Path.Combine(folder, "data"),
		WorkspacePath = Path.Combine(folder, "w"),
		Runtime = new AgentOptions { MaxToolResultChars = resultChars },
		PermissionMode = PermissionMode.AcceptEdits,
	});

	static void Touch(string folder, string relative, string text = "x")
	{
		var path = Path.Combine(folder, "w", relative);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, text);
	}

	static async Task<string> CallAsync(AgentClient client, string tool, string json) =>
		await client.CallToolAsync(tool, json) ?? throw new InvalidOperationException($"{tool} is not offered");

	[Fact]
	public async Task Every_path_a_long_glob_list_prints_can_be_read_as_it_stands()
	{
		var folder = NewFolder();
		try
		{
			// More than 20 files, in a folder that starts with a dot and in a deeper one: what the grouped list used to print without its folder.
			for (var i = 0; i < 25; i++)
				Touch(folder, $".req/{i:D3}-note.md", $"note {i}");
			for (var i = 0; i < 5; i++)
				Touch(folder, $"specs/086-x/contracts/c{i}.md", $"contract {i}");
			await using var client = Client(folder);

			var list = await CallAsync(client, "Glob", """{"pattern":"*.md"}""");

			Assert.StartsWith("30 file(s) in workspace, newest first, paths only", list);
			var paths = list.Split('\n').Skip(1).Where(l => l.EndsWith(".md", StringComparison.Ordinal)).ToList();
			Assert.NotEmpty(paths);
			Assert.Contains(paths, p => p.StartsWith(".req/", StringComparison.Ordinal));
			Assert.Contains(paths, p => p.StartsWith("specs/086-x/contracts/", StringComparison.Ordinal));
			foreach (var path in paths)
			{
				var text = await CallAsync(client, "Read", $$"""{"file_path":"{{path}}"}""");
				Assert.StartsWith($"File: {path} ", text);
			}
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task A_bare_file_name_that_exists_in_one_folder_is_answered_with_its_path()
	{
		var folder = NewFolder();
		try
		{
			Touch(folder, ".req/014-plan.md", "the plan");
			Touch(folder, "other/readme.md");
			await using var client = Client(folder);

			var text = await CallAsync(client, "Read", """{"file_path":"014-plan.md"}""");

			Assert.Equal("Error: file not found. A file with that name is at .req/014-plan.md; use that path.", text);
			Assert.StartsWith("File: .req/014-plan.md ", await CallAsync(client, "Read", """{"file_path":".req/014-plan.md"}"""));
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task The_name_is_matched_whatever_folder_or_letter_case_the_model_wrote()
	{
		var folder = NewFolder();
		try
		{
			Touch(folder, "docs/Guide.md");
			await using var client = Client(folder);

			var text = await CallAsync(client, "Read", """{"file_path":"wrong/folder/guide.MD"}""");

			Assert.Contains("A file with that name is at docs/Guide.md", text);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task Several_files_of_that_name_are_all_named_up_to_five()
	{
		var folder = NewFolder();
		try
		{
			for (var i = 0; i < 7; i++)
				Touch(folder, $"pkg{i}/README.md");
			Touch(folder, "pkg9/other.md");
			await using var client = Client(folder);

			var text = await CallAsync(client, "Read", """{"file_path":"README.md"}""");

			Assert.StartsWith("Error: file not found. Files with that name: ", text);
			Assert.Equal(5, System.Text.RegularExpressions.Regex.Matches(text, @"pkg\d/README\.md").Count);
			Assert.Contains(", …;", text);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task A_file_that_is_nowhere_keeps_the_plain_answer()
	{
		var folder = NewFolder();
		try
		{
			Touch(folder, "a.md");
			await using var client = Client(folder);

			Assert.Equal("Error: file not found. Use Glob to see available files.", await CallAsync(client, "Read", """{"file_path":"missing.md"}"""));
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task Edit_gives_the_same_help_and_changes_nothing()
	{
		var folder = NewFolder();
		try
		{
			Touch(folder, ".req/014-plan.md", "the plan");
			await using var client = Client(folder);

			var text = await CallAsync(client, "Edit", """{"file_path":"014-plan.md","old_string":"the","new_string":"a"}""");

			Assert.Equal("Error: file not found. A file with that name is at .req/014-plan.md; use that path.", text);
			Assert.Equal("the plan", await File.ReadAllTextAsync(Path.Combine(folder, "w", ".req", "014-plan.md")));
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public async Task The_folders_of_tools_and_builds_are_not_offered_as_the_place_of_a_file()
	{
		var folder = NewFolder();
		try
		{
			Touch(folder, "node_modules/pkg/index.md");
			await using var client = Client(folder);

			Assert.Equal("Error: file not found. Use Glob to see available files.", await CallAsync(client, "Read", """{"file_path":"index.md"}"""));
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}
}
