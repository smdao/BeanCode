using System.Text;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.Core.Tools;
using Microsoft.Extensions.AI;

namespace BeanCode.Shell;

/// <summary>
/// The <c>run_shell_command</c> tool: lets the model run a command on a computer (macOS or Linux: it needs /bin/sh), in the workspace folder. It joins the tools of
/// BeanCode.Harness.Tools when the host turns shell on (<c>AgentClientOptions.ShellCommands</c>: the command line does, BeanBot on a phone
/// does not). Commands run through <see cref="ProcessShellExecutor"/>, so variables that look like secrets (<see cref="ChildEnvironment"/>)
/// never reach them.
/// </summary>
public static class ShellTool
{
    public const string Name = "run_shell_command";

    /// <summary>The longest output given to the model; the rest is cut and the cut is said.</summary>
    public const int MaxOutputChars = 30_000;

    public const int DefaultTimeoutSeconds = 120;
    public const int MaxTimeoutSeconds = 600;

    /// <summary>The tool for <paramref name="workspace"/>; <paramref name="executor"/> replaces the process runner (tests).</summary>
    public static AIFunction Create(string workspace, IShellExecutor? executor = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        var runner = executor ?? new ProcessShellExecutor();
        return new ToolFunction(
            Name,
            "Runs a shell command in the workspace folder (bash, or sh where bash is missing) and returns its exit code and output. " +
            "Use it for builds, tests, git and other terminal work; use the file tools to read, write and search files.",
            """
            {"type":"object","properties":{
             "command":{"type":"string","description":"The command to run"},
             "timeout_seconds":{"type":"integer","description":"Seconds before the command is stopped, 1 to 600. Default 120"}},
             "required":["command"]}
            """,
            (args, ct) => RunAsync(runner, workspace, args.Required("command"), args.Int("timeout_seconds", DefaultTimeoutSeconds, 1, MaxTimeoutSeconds), ct));
    }

    /// <summary>Runs <paramref name="command"/> and describes the outcome for the model.</summary>
    public static async Task<string> RunAsync(IShellExecutor executor, string workspace, string command, int timeoutSeconds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(executor);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var result = await executor.ExecuteAsync(new ShellExecutionRequest(command, workspace), timeout.Token).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var output = result.Output.TrimEnd();
        if (output.Length > MaxOutputChars)
            output = output[..MaxOutputChars] + $"\n[output cut after {MaxOutputChars:N0} of {output.Length:N0} characters]";
        if (output.Length == 0)
            output = "(no output)";
        var text = new StringBuilder();
        if (result.Error is { } error)
            text.Append("Error: the command could not start: ").Append(error);
        else if (result.Aborted)
            text.Append($"Error: the command ran longer than {timeoutSeconds} s and was stopped.\n").Append(output);
        else
            text.Append("Exit code: ").Append(result.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? result.Signal ?? "unknown").Append('\n').Append(output);
        return text.ToString();
    }
}
