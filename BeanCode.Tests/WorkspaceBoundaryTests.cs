using BeanCode.Harness.Core.Agent;
using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// The file tools write only inside the working folder (and the folders the user allowed): Agent Swarm hands BeanCode the chat's folder and relies on this to promise that an agent that
/// is allowed to edit never touches a file elsewhere. Proved on the folder itself, and through a model that calls the tools in every permission mode, symlinks included.
/// </summary>
public class WorkspaceBoundaryTests : IDisposable
{
	readonly string _root = Path.Combine(Path.GetTempPath(), "beancode-boundary-test-" + Guid.NewGuid().ToString("N"));
	readonly string _work;
	readonly string _elsewhere;

	public WorkspaceBoundaryTests()
	{
		_work = Path.Combine(_root, "work");
		_elsewhere = Path.Combine(_root, "elsewhere");
		Directory.CreateDirectory(_work);
		Directory.CreateDirectory(_elsewhere);
		File.WriteAllText(Path.Combine(_elsewhere, "victim.txt"), "keep");
	}

	public void Dispose() => Directory.Delete(_root, true);

	string Victim => Path.Combine(_elsewhere, "victim.txt");

	bool CanLink => !OperatingSystem.IsWindows();

	// ---- the folder itself ----

	[Theory]
	[InlineData("../elsewhere/victim.txt")]
	[InlineData("sub/../../elsewhere/victim.txt")]
	[InlineData("..")]
	[InlineData("..\\elsewhere\\victim.txt")]
	[InlineData("~/beancode-boundary-test-nothing.txt")]
	[InlineData("~")]
	public void A_path_that_goes_up_or_to_the_home_folder_is_refused(string path)
	{
		var workspace = new Workspace(_work);

		var error = Assert.ThrowsAny<Exception>(() => workspace.Resolve(path));

		Assert.False(string.IsNullOrWhiteSpace(error.Message));
	}

	[Fact]
	public void An_absolute_path_outside_is_refused_and_one_inside_is_accepted()
	{
		var workspace = new Workspace(_work);
		var inside = Path.Combine(_work, "notes.md");

		Assert.ThrowsAny<Exception>(() => workspace.Resolve(Victim));
		Assert.ThrowsAny<Exception>(() => workspace.Resolve("/etc/hosts"));
		Assert.ThrowsAny<Exception>(() => workspace.Resolve(_work));
		Assert.Equal(inside, workspace.Resolve(inside));
	}

	[Theory]
	[InlineData("")]
	[InlineData("   ")]
	[InlineData(".")]
	public void No_path_and_the_folder_itself_are_not_files(string path)
	{
		var workspace = new Workspace(_work);

		Assert.ThrowsAny<Exception>(() => workspace.Resolve(path));
	}

	[Fact]
	public void A_folder_the_user_allowed_is_open_and_the_one_beside_it_stays_shut()
	{
		var workspace = new Workspace(_work) { ExtraRootsProvider = () => [_elsewhere] };
		var sibling = Path.Combine(_root, "elsewhere-too");
		Directory.CreateDirectory(sibling);

		Assert.Equal(Victim, workspace.Resolve(Victim));
		Assert.ThrowsAny<Exception>(() => workspace.Resolve(Path.Combine(sibling, "x.txt")));
		Assert.ThrowsAny<Exception>(() => workspace.Resolve(Path.Combine(_elsewhere, "..", "elsewhere-too", "x.txt")));
	}

	[Fact]
	public void A_symlink_to_a_folder_outside_makes_every_path_through_it_refused_even_for_a_file_not_made_yet()
	{
		if (!CanLink)
			return;

		Directory.CreateSymbolicLink(Path.Combine(_work, "door"), _elsewhere);
		var workspace = new Workspace(_work);

		Assert.ThrowsAny<Exception>(() => workspace.Resolve("door/victim.txt"));
		Assert.ThrowsAny<Exception>(() => workspace.Resolve("door/new.txt"));
		Assert.ThrowsAny<Exception>(() => workspace.Resolve("door/deeper/new.txt"));
	}

	[Fact]
	public void A_symlink_to_a_file_outside_is_refused_and_a_chain_of_links_is_followed_to_its_end()
	{
		if (!CanLink)
			return;

		File.CreateSymbolicLink(Path.Combine(_work, "alias.txt"), Victim);
		File.CreateSymbolicLink(Path.Combine(_work, "first.txt"), Path.Combine(_work, "alias.txt"));
		var workspace = new Workspace(_work);

		Assert.ThrowsAny<Exception>(() => workspace.Resolve("alias.txt"));
		Assert.ThrowsAny<Exception>(() => workspace.Resolve("first.txt"));
	}

	[Fact]
	public void A_symlink_that_stays_inside_the_folder_is_allowed()
	{
		if (!CanLink)
			return;

		var target = Path.Combine(_work, "real");
		Directory.CreateDirectory(target);
		Directory.CreateSymbolicLink(Path.Combine(_work, "shortcut"), target);
		var workspace = new Workspace(_work);

		Assert.Equal(Path.Combine(_work, "shortcut", "a.md"), workspace.Resolve("shortcut/a.md"));
	}

	// ---- a model that calls the tools ----

	/// <summary>Runs one prompt against a model that calls one tool itself and answers; gives the tool's result.</summary>
	async Task<ToolResultBlock> CallAsync(string tool, Dictionary<string, object?> arguments, PermissionMode mode)
	{
		var chat = new ScriptedModelChat(options =>
		{
			var function = options!.Tools!.OfType<AIFunction>().Single(t => t.Name == tool);
			var output = function.InvokeAsync(new AIFunctionArguments(arguments)).AsTask().GetAwaiter().GetResult();
			return [new FunctionCallContent("n1", tool, arguments) { InformationalOnly = true }, new FunctionResultContent("n1", output), new TextContent("Done.")];
		});
		await using var client = new AgentClient(new AgentClientOptions
		{
			ChatClient = chat,
			DataPath = Path.Combine(_root, "data"),
			WorkspacePath = _work,
			Runtime = AgentOptions.ForOpenAICompatible(routeToolsByRequest: false),
			PermissionMode = mode,
			CanUseTool = (_, _, _, _) => Task.FromResult<PermissionResult>(new PermissionResultAllow()),
		});

		var messages = new List<AgentMessage>();
		await foreach (var message in client.QueryAsync("Write the file elsewhere: save it, please. Overwrite victim.txt with: changed"))
			messages.Add(message);

		return Assert.Single(messages.OfType<UserMessage>().SelectMany(m => m.Content).OfType<ToolResultBlock>());
	}

	public static TheoryData<PermissionMode> Modes => new()
	{
		PermissionMode.Default,
		PermissionMode.AcceptEdits,
		PermissionMode.BypassPermissions,
	};

	[Theory]
	[MemberData(nameof(Modes))]
	public async Task A_write_that_goes_up_out_of_the_folder_writes_nothing_in_any_mode(PermissionMode mode)
	{
		var result = await CallAsync("Write", new() { ["file_path"] = "../elsewhere/escaped.md", ["content"] = "changed" }, mode);

		Assert.True(result.IsError || result.Content.StartsWith("Error", StringComparison.Ordinal), result.Content);
		Assert.False(File.Exists(Path.Combine(_elsewhere, "escaped.md")));
		Assert.Equal(["victim.txt"], Directory.EnumerateFiles(_elsewhere).Select(Path.GetFileName));
	}

	[Theory]
	[MemberData(nameof(Modes))]
	public async Task A_write_to_an_absolute_path_outside_the_folder_writes_nothing_in_any_mode(PermissionMode mode)
	{
		var result = await CallAsync("Write", new() { ["file_path"] = Path.Combine(_elsewhere, "abs.md"), ["content"] = "changed", ["mode"] = "overwrite" }, mode);

		Assert.True(result.IsError || result.Content.StartsWith("Error", StringComparison.Ordinal), result.Content);
		Assert.False(File.Exists(Path.Combine(_elsewhere, "abs.md")));
	}

	[Fact]
	public async Task An_edit_of_a_file_outside_the_folder_changes_nothing()
	{
		var result = await CallAsync("Edit", new() { ["file_path"] = "../elsewhere/victim.txt", ["old_string"] = "keep", ["new_string"] = "gone" }, PermissionMode.BypassPermissions);

		Assert.True(result.IsError || result.Content.StartsWith("Error", StringComparison.Ordinal), result.Content);
		Assert.Equal("keep", File.ReadAllText(Victim));
	}

	[Fact]
	public async Task A_write_through_a_symlink_that_points_outside_writes_nothing_there()
	{
		if (!CanLink)
			return;

		Directory.CreateSymbolicLink(Path.Combine(_work, "door"), _elsewhere);

		var result = await CallAsync("Write", new() { ["file_path"] = "door/through.md", ["content"] = "changed" }, PermissionMode.BypassPermissions);

		Assert.True(result.IsError || result.Content.StartsWith("Error", StringComparison.Ordinal), result.Content);
		Assert.False(File.Exists(Path.Combine(_elsewhere, "through.md")));
	}

	[Fact]
	public async Task An_overwrite_through_a_symlink_to_a_file_outside_leaves_that_file_as_it_was()
	{
		if (!CanLink)
			return;

		File.CreateSymbolicLink(Path.Combine(_work, "alias.txt"), Victim);

		var result = await CallAsync("Write", new() { ["file_path"] = "alias.txt", ["content"] = "changed", ["mode"] = "overwrite" }, PermissionMode.BypassPermissions);

		Assert.True(result.IsError || result.Content.StartsWith("Error", StringComparison.Ordinal), result.Content);
		Assert.Equal("keep", File.ReadAllText(Victim));
	}

	[Fact]
	public async Task A_write_inside_the_folder_still_works_so_the_refusals_above_are_the_boundary_and_not_a_broken_tool()
	{
		var result = await CallAsync("Write", new() { ["file_path"] = "sub/inside.md", ["content"] = "changed" }, PermissionMode.BypassPermissions);

		Assert.False(result.IsError, result.Content);
		Assert.Equal("changed", File.ReadAllText(Path.Combine(_work, "sub", "inside.md")));
	}
}
