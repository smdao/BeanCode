namespace BeanCode.Harness.Core.Tools;

/// <summary>
/// Runs a shell command (plan WP6d, spec §9). The interface lives in Core so that Core never references
/// <c>System.Diagnostics.Process</c> (MAUI/iOS cannot spawn processes); <c>ProcessShellExecutor</c> in <c>BeanCode.Harness.Tools</c> is the
/// implementation for desktop hosts.
/// </summary>
public interface IShellExecutor
{
    /// <summary>
    /// Runs <see cref="ShellExecutionRequest.Command"/> in <see cref="ShellExecutionRequest.WorkingDirectory"/> and waits for it.
    /// A non-zero exit code is a result, never an exception. When <paramref name="cancellationToken"/> fires the whole process tree is
    /// killed and the result has <see cref="ShellExecutionResult.Aborted"/> set. <paramref name="onOutput"/> receives the merged
    /// stdout/stderr text as it arrives.
    /// </summary>
    Task<ShellExecutionResult> ExecuteAsync(ShellExecutionRequest request, CancellationToken cancellationToken, Action<string>? onOutput = null);
}

/// <summary>What to run and where.</summary>
public sealed record ShellExecutionRequest(string Command, string WorkingDirectory);

/// <summary>
/// The outcome of a shell run. <paramref name="Output"/> is stdout and stderr merged in arrival order; <paramref name="ExitCode"/> is
/// <c>null</c> when the process did not exit normally (killed, never started); <paramref name="Signal"/> names the terminating signal when
/// known; <paramref name="Error"/> is a spawn failure message (the command never ran).
/// </summary>
public sealed record ShellExecutionResult(string Output, int? ExitCode, string? Signal, int? Pid, bool Aborted, string? Error);
