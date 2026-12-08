using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
namespace BeanCode.Sdk;

/// <summary>
/// The folder the file tools work in. On a computer the user can also allow extra folders
/// (for example a project) with /folder add; absolute paths inside those are accepted too.
/// </summary>
public sealed class Workspace
{
	const int MaxEnumerated = 5_000;
	static readonly string[] SkippedFolders = [".git", "node_modules", "bin", "obj", ".build", "Pods"];

	public Workspace(string root)
	{
		Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
		Directory.CreateDirectory(Root);
	}

	public string Root { get; }

	/// <summary>Folders outside the workspace the user allowed.</summary>
	public Func<IReadOnlyList<string>> ExtraRootsProvider { get; init; } = () => [];

	public IReadOnlyList<string> ExtraRoots => ExtraRootsProvider();

	/// <summary>Folders outside the workspace that may be read but never written: the folders of the skills that were loaded, so a skill's own files can be opened.</summary>
	public Func<IReadOnlyList<string>> ReadOnlyRootsProvider { get; init; } = () => [];

	/// <summary>
	/// Like <see cref="Resolve"/>, for a tool that only reads: an absolute path may also be inside one of the read-only folders
	/// (<see cref="ReadOnlyRootsProvider"/>).
	/// </summary>
	public string ResolveForRead(string path)
	{
		if (!string.IsNullOrWhiteSpace(path) && (Path.IsPathRooted(path.Trim()) || path.Trim().StartsWith('~')) && ResolveExternal(path.Trim().Replace('\\', '/'), read: true) is { } external)
			return external;
		return Resolve(path);
	}

	public string Resolve(string relativePath)
	{
		if (string.IsNullOrWhiteSpace(relativePath))
			throw new ToolArgumentException("'path' is required");

		var path = relativePath.Trim().Replace('\\', '/');
		if (Path.IsPathRooted(path) || path.StartsWith('~'))
		{
			if (ResolveExternal(path) is { } external)
				return external;
			throw new ToolArgumentException("absolute paths are not allowed; use a path relative to the workspace (the user can allow a folder with /folder add)");
		}
		if (path.Split('/').Contains(".."))
			throw new ToolArgumentException("'..' is not allowed; the path must stay inside the workspace");

		var full = Path.GetFullPath(Path.Combine(Root, path));
		if (!IsInside(full) || full == Root)
			throw new ToolArgumentException("the path must point to a file inside the workspace");

		// Reject symlinks anywhere along the path that point outside the workspace.
		for (var current = full; current is not null && IsInside(current) && current != Root; current = Path.GetDirectoryName(current))
		{
			FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
			if (info.Exists && info.LinkTarget is not null)
			{
				var target = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
				if (target is null || !IsInside(Path.GetFullPath(target)))
					throw new ToolArgumentException("the path leads outside the workspace");
			}
		}
		return full;
	}

	string? ResolveExternal(string path, bool read = false)
	{
		if (path.StartsWith('~'))
			path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.TrimStart('~').TrimStart('/'));
		var full = Path.GetFullPath(path);
		if (full.Split(Path.DirectorySeparatorChar).Contains(".."))
			return null;
		foreach (var root in ExtraRoots)
		{
			var trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
			if (full == trimmed || full.StartsWith(trimmed + Path.DirectorySeparatorChar, StringComparison.Ordinal))
				return full;
		}
		if (read)
			foreach (var root in ReadOnlyRootsProvider())
			{
				var trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
				if (full == trimmed || full.StartsWith(trimmed + Path.DirectorySeparatorChar, StringComparison.Ordinal))
					return full;
			}
		return IsInside(full) && full != Root ? full : null;
	}

	/// <summary>The path relative to the workspace, or the full path for a file in an allowed extra folder.</summary>
	public string Relative(string fullPath)
	{
		var relative = Path.GetRelativePath(Root, fullPath).Replace('\\', '/');
		return relative.StartsWith("../", StringComparison.Ordinal) || relative == ".." ? fullPath : relative;
	}

	/// <summary>
	/// Files under the workspace, or under <paramref name="folder"/> (relative, or inside an allowed folder), without the folders of tools and builds
	/// (<c>.git</c>, <c>node_modules</c>, <c>bin</c>, <c>obj</c>, <c>.build</c>, <c>Pods</c>).
	/// </summary>
	/// <param name="folder">A folder to start in; the workspace when null or blank.</param>
	/// <param name="maxFiles">Stops after this many files. Null is 5,000, which suits a caller that reads every file it is given; a caller that only lists names can ask for more.</param>
	public IEnumerable<string> EnumerateAllFiles(string? folder = null, int? maxFiles = null)
	{
		var limit = maxFiles ?? MaxEnumerated;
		var start = Root;
		if (!string.IsNullOrWhiteSpace(folder) && folder.Trim() is not ("." or "*"))
		{
			var path = folder.Trim().Replace('\\', '/');
			start = Path.IsPathRooted(path) || path.StartsWith('~')
				? ResolveExternal(path, read: true) ?? throw new ToolArgumentException("that folder is not allowed; the user can allow it with /folder add")
				: Resolve(path);
			if (!Directory.Exists(start))
				throw new ToolArgumentException("folder not found");
		}

		var count = 0;
		var pending = new Stack<string>([start]);
		while (pending.Count > 0)
		{
			var directory = pending.Pop();
			IEnumerable<string> files;
			try
			{
				files = Directory.EnumerateFiles(directory);
			}
			catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
			{
				continue;
			}
			foreach (var file in files)
			{
				if (Path.GetFileName(file).StartsWith(".tmp-", StringComparison.Ordinal))
					continue;
				if (++count > limit)
					yield break;
				yield return file;
			}
			IEnumerable<string> subfolders;
			try
			{
				subfolders = Directory.EnumerateDirectories(directory);
			}
			catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
			{
				continue;
			}
			foreach (var sub in subfolders)
			{
				if (!SkippedFolders.Contains(Path.GetFileName(sub)))
					pending.Push(sub);
			}
		}
	}

	bool IsInside(string fullPath) =>
		fullPath == Root || fullPath.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
}
