using BeanCode.Harness.Core.Agent;

namespace BeanCode.Sdk;

/// <summary>
/// Which instruction files the agent reads, like Claude Code's CLAUDE.md files but named BEANCODE.md: the person's own
/// <c>BEANCODE.md</c> and <c>rules/</c> in <see cref="UserDirectory"/>, and, when <see cref="ProjectFiles"/> is on, every folder from just below the root
/// of the drive down to the workspace (<c>BEANCODE.md</c>, <c>.beancode/BEANCODE.md</c>, <c>.beancode/rules/</c>, <c>BEANCODE.local.md</c>), files in
/// folders below it when the agent works there, and <c>@path</c> imports. Set it with
/// <see cref="AgentClientOptions.InstructionFiles"/>; null reads nothing.
/// </summary>
public sealed record InstructionFilesOptions
{
	/// <summary>The folder with the person's own <c>BEANCODE.md</c> and <c>rules/</c>, normally <c>~/.beancode</c>. Null: none.</summary>
	public string? UserDirectory { get; init; }

	/// <summary>
	/// Read the files of the workspace and of the folders above and below it. They are repository content the model treats as instructions,
	/// so a host turns this on only for a folder the person trusts.
	/// </summary>
	public bool ProjectFiles { get; init; }

	/// <summary>Follow a project file's <c>@import</c> of a file outside the workspace (the person allowed it for this project).</summary>
	public bool AllowExternalImports { get; init; }

	/// <summary>Globs or absolute paths of instruction files never read (the <c>beancodeMdExcludes</c> setting).</summary>
	public IReadOnlyList<string> Excludes { get; init; } = [];

	/// <summary>The imports outside the workspace that are not followed until <see cref="AllowExternalImports"/> is on, so a host can ask the person first.</summary>
	/// <param name="workspace">The workspace folder.</param>
	public IReadOnlyList<string> FindBlockedExternalImports(string workspace) =>
		AllowExternalImports || !ProjectFiles ? [] : new InstructionLoader(ToSettings(workspace)).Load().BlockedExternalImports;

	internal InstructionSettings ToSettings(string workspace) => new()
	{
		Workspace = workspace,
		UserDirectory = UserDirectory,
		ProjectFiles = ProjectFiles,
		AllowExternalImports = AllowExternalImports,
		Excludes = Excludes,
	};
}

/// <summary>One instruction file the agent reads.</summary>
/// <param name="Path">The full path.</param>
/// <param name="Kind"><c>User</c>, <c>Project</c>, <c>Local</c> or <c>AutoMem</c>.</param>
/// <param name="Chars">Its length in characters.</param>
/// <param name="ImportedBy">The file whose <c>@import</c> brought it in; null for a file found by its location.</param>
public sealed record InstructionFileInfo(string Path, string Kind, int Chars, string? ImportedBy);
