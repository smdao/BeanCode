using System.Diagnostics;
using System.Runtime.Versioning;

namespace BeanCode.Sdk;

/// <summary>The <c>git</c> program of the machine, which fetches marketplaces and plugins as Claude Code does. It never asks for a password: a private repository works through the person's own git setup (SSH keys, credential helpers).</summary>
internal static class PluginGit
{
	/// <summary>True where a program can be started: not on a phone.</summary>
	[UnsupportedOSPlatformGuard("ios")]
	[UnsupportedOSPlatformGuard("tvos")]
	[UnsupportedOSPlatformGuard("android")]
	[UnsupportedOSPlatformGuard("browser")]
	public static bool Supported => !(OperatingSystem.IsIOS() || OperatingSystem.IsTvOS() || OperatingSystem.IsAndroid() || OperatingSystem.IsBrowser());

	/// <summary>Runs <c>git</c> with the arguments; the exit code and what it printed. Throws <see cref="PluginException"/> when git cannot be started.</summary>
	public static async Task<(int Exit, string Output, string Error)> RunAsync(IEnumerable<string> arguments, string? folder, CancellationToken ct)
	{
		if (!Supported)
			throw new PluginException("Plugins cannot be installed on this platform.");
		var info = new ProcessStartInfo("git")
		{
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			RedirectStandardInput = true,
			WorkingDirectory = folder ?? Directory.GetCurrentDirectory(),
		};
		foreach (var argument in arguments)
			info.ArgumentList.Add(argument);
		// Never wait for a password on a terminal nobody is looking at.
		info.Environment["GIT_TERMINAL_PROMPT"] = "0";
		info.Environment["GCM_INTERACTIVE"] = "never";
		Process? process;
		try
		{
			process = Process.Start(info);
		}
		catch (System.ComponentModel.Win32Exception e)
		{
			throw new PluginException($"git could not be started ({e.Message}). Install git and try again.");
		}
		if (process is null)
			throw new PluginException("git could not be started. Install git and try again.");
		using (process)
		{
			process.StandardInput.Close();
			var output = process.StandardOutput.ReadToEndAsync(ct);
			var error = process.StandardError.ReadToEndAsync(ct);
			try
			{
				await process.WaitForExitAsync(ct).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				if (Supported)
					Stop(process);
				throw;
			}
			return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
		}
	}

	/// <summary>Stops git and what it started, when the operation is cancelled.</summary>
	[UnsupportedOSPlatform("ios")]
	[UnsupportedOSPlatform("tvos")]
	[UnsupportedOSPlatform("android")]
	[UnsupportedOSPlatform("browser")]
	static void Stop(Process process)
	{
		try
		{
			process.Kill(entireProcessTree: true);
		}
		catch (InvalidOperationException)
		{
		}
	}

	/// <summary>Runs git and throws <see cref="PluginException"/> with what it said when it fails; returns what it printed.</summary>
	public static async Task<string> CheckedAsync(IEnumerable<string> arguments, string? folder, string what, CancellationToken ct)
	{
		var (exit, output, error) = await RunAsync(arguments, folder, ct).ConfigureAwait(false);
		if (exit != 0)
			throw new PluginException($"{what} failed: {FirstLines(error.Length > 0 ? error : output)}");
		return output;
	}

	/// <summary>
	/// Fetches a repository into <paramref name="folder"/> (which must not exist): the newest commit of <paramref name="reference"/> (or the default branch),
	/// or the commit <paramref name="sha"/>. With <paramref name="sparse"/>, only those folders are checked out.
	/// </summary>
	public static async Task CloneAsync(string url, string folder, string? reference, string? sha, IReadOnlyList<string>? sparse, CancellationToken ct)
	{
		var sparseArgs = sparse is { Count: > 0 } ? new[] { "--filter=blob:none", "--sparse" } : [];
		if (sha is null)
		{
			var clone = new List<string> { "clone", "--depth", "1" };
			if (reference is { Length: > 0 })
				clone.AddRange(["--branch", reference]);
			clone.AddRange(sparseArgs);
			clone.AddRange(["--", url, folder]);
			await CheckedAsync(clone, null, $"git clone {url}", ct).ConfigureAwait(false);
		}
		else
		{
			Directory.CreateDirectory(folder);
			await CheckedAsync(["init", "-q"], folder, "git init", ct).ConfigureAwait(false);
			await CheckedAsync(["remote", "add", "origin", url], folder, "git remote add", ct).ConfigureAwait(false);
			if (sparse is { Count: > 0 })
				await CheckedAsync(["sparse-checkout", "init", "--cone"], folder, "git sparse-checkout", ct).ConfigureAwait(false);
			// A server may refuse to send a commit by its id alone; then everything is fetched and the commit checked out.
			var (exit, _, _) = await RunAsync(["fetch", "--depth", "1", "origin", sha], folder, ct).ConfigureAwait(false);
			if (exit != 0)
				await CheckedAsync(["fetch", "origin"], folder, $"git fetch {url}", ct).ConfigureAwait(false);
			await CheckedAsync(["checkout", "-q", "--detach", exit == 0 ? "FETCH_HEAD" : sha], folder, $"git checkout {sha}", ct).ConfigureAwait(false);
		}
		if (sparse is { Count: > 0 })
			await CheckedAsync(["sparse-checkout", "set", "--", .. sparse], folder, "git sparse-checkout set", ct).ConfigureAwait(false);
	}

	/// <summary>Brings a clone to the newest commit of <paramref name="reference"/> (or of the remote's default branch).</summary>
	public static async Task PullAsync(string folder, string? reference, CancellationToken ct)
	{
		await CheckedAsync(["fetch", "--depth", "1", "origin", reference is { Length: > 0 } r ? r : "HEAD"], folder, "git fetch", ct).ConfigureAwait(false);
		await CheckedAsync(["reset", "-q", "--hard", "FETCH_HEAD"], folder, "git reset", ct).ConfigureAwait(false);
	}

	/// <summary>The commit checked out in <paramref name="folder"/>, or null when it is not in a git repository (or git is missing).</summary>
	public static async Task<string?> HeadAsync(string folder, CancellationToken ct)
	{
		if (!Supported || !Directory.Exists(folder))
			return null;
		try
		{
			var (exit, output, _) = await RunAsync(["rev-parse", "HEAD"], folder, ct).ConfigureAwait(false);
			return exit == 0 && output.Trim() is { Length: >= 7 } sha ? sha : null;
		}
		catch (PluginException)
		{
			return null;
		}
	}

	static string FirstLines(string text)
	{
		var lines = text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(3);
		var joined = string.Join(" ", lines);
		return joined.Length == 0 ? "no details" : joined.Length > 400 ? joined[..400] + "…" : joined;
	}
}

/// <summary>A plugin or marketplace operation could not be done; the message says why, for the person.</summary>
public sealed class PluginException(string message) : Exception(message);
