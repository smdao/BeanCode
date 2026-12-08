using System.ComponentModel;
using System.Diagnostics;

namespace BeanCode.Installation.Builders;

/// <summary>Runs the programs the build is made of (dotnet, pkgbuild, codesign, …).</summary>
public static class Shell
{
    /// <summary>Runs a program with this terminal attached; throws when it fails. <paramref name="quiet"/> hides its output.</summary>
    public static void Run(string file, IEnumerable<string> args, string? workingDirectory = null, bool quiet = false)
    {
        var argList = args.ToList();
        using var process = Start(file, argList, workingDirectory, redirect: quiet);
        if (quiet)
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            if (process.ExitCode != 0) Console.Error.Write(output.Result + errors.Result);
        }
        else
        {
            process.WaitForExit();
        }
        if (process.ExitCode != 0) throw new BuildException($"{Describe(file, argList)} failed (exit {process.ExitCode})");
    }

    /// <summary>Runs a program and returns what it printed; throws with its error output when it fails.</summary>
    public static string Capture(string file, params string[] args)
    {
        using var process = Start(file, args, workingDirectory: null, redirect: true);
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new BuildException($"{Describe(file, args)} failed:\n{errors.Result}");
        return output.Result;
    }

    private static Process Start(string file, IReadOnlyList<string> args, string? workingDirectory, bool redirect)
    {
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        if (workingDirectory is not null) info.WorkingDirectory = workingDirectory;
        try
        {
            return Process.Start(info) ?? throw new BuildException($"could not start {file}");
        }
        catch (Win32Exception error)
        {
            throw new BuildException($"could not start {file}: {error.Message}");
        }
    }

    private static string Describe(string file, IReadOnlyList<string> args) =>
        $"{file} {string.Join(' ', args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a))}";
}
