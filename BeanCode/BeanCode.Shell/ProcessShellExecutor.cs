using System.Diagnostics;
using System.Text;
using BeanCode.Harness.Core.Tools;

namespace BeanCode.Shell;

/// <summary>
/// Runs a shell command as a child process (<see cref="IShellExecutor"/> for desktop hosts; plan WP6d). The command goes to
/// <c>/bin/bash -c</c> (fallback <c>/bin/sh -c</c>) in the requested directory; stdin is closed immediately (a command that reads it sees EOF);
/// stdout and stderr are merged into one buffer in arrival order. The merge happens in the operating system, not in two reader tasks: the child's
/// stderr is the same pipe as its stdout (DEV-C85, tester finding V-04), so the order of the bytes is the order of the writes whatever the thread pool
/// does. The child's environment is the host's without credential-looking variables (<see cref="ChildEnvironment"/>). When the token is cancelled the
/// whole process tree is killed. Output is kept up to <see cref="MaxOutputChars"/> characters (conservative addition: bounds memory) with an
/// <see cref="OutputTruncatedMarker"/> after the cut.
/// </summary>
public sealed class ProcessShellExecutor : IShellExecutor
{
    // TODO(port): S-37 shell PTY/ANSI rendering, process-group signalling, sandbox/SSH/container environments and background execution — skipped because Phase 1 runs plain foreground child processes

    /// <summary>The in-memory output cap (characters); the rest is read and discarded so the child never blocks on a full pipe.</summary>
    public const int MaxOutputChars = 10 * 1024 * 1024;

    public const string OutputTruncatedMarker = "\n[output truncated]";

    /// <summary>How long to wait for the process to disappear after it was killed.</summary>
    private static readonly TimeSpan KillWait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long the drain of the pipe may go WITHOUT receiving a byte after the process exited (fix round 4, tester observation 4, DEV-C104): a background grandchild
    /// that holds the pipe open ends the wait after this long of silence, a pipe that is still delivering buffered output never does.
    /// </summary>
    private static readonly TimeSpan DrainIdleGrace = TimeSpan.FromSeconds(3);

    /// <summary>The longest the drain waits for the pipe after the process exited, whatever it delivers (a grandchild that keeps writing).</summary>
    private static readonly TimeSpan DrainMaxWait = TimeSpan.FromSeconds(10);

    public async Task<ShellExecutionResult> ExecuteAsync(ShellExecutionRequest request, CancellationToken cancellationToken, Action<string>? onOutput = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return new ShellExecutionResult(string.Empty, null, null, null, Aborted: true, null);
        }

        var shell = File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh";

        // One pipe for both streams: a tiny POSIX `sh` points the child's stderr at its stdout and then REPLACES itself (`exec`) with the real shell, so
        // the process id, the working directory, the process tree and the exit code are the shell's own, the command text reaches the shell untouched
        // (no wrapper text in `-c`, so line numbers, `$0` and `$LINENO` are what they were), and the bytes of stdout and stderr arrive interleaved in the
        // order they were written. Only stdout is redirected on the .NET side; stderr is the same pipe from the first instruction of the command on.
        var startInfo = new ProcessStartInfo("/bin/sh")
        {
            WorkingDirectory = request.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = false,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        ChildEnvironment.Scrub(startInfo.Environment); // no provider key or other credential for the commands the model runs (DEV-C91)
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("exec 2>&1; exec \"$@\"");
        startInfo.ArgumentList.Add(shell); // $0 of the wrapper (only seen in its own error messages)
        startInfo.ArgumentList.Add(shell);
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(request.Command);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new ShellExecutionResult(string.Empty, null, null, null, Aborted: false, e.Message);
        }

        var pid = process.Id;
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // the child may already be gone
        }

        var buffer = new OutputBuffer(onOutput);

        // A thread of its own, not the thread pool: the pump of a pipe used to be a pool task, and a pool starved by a busy machine delayed it by seconds, which the old
        // fixed one-second drain turned into LOST OUTPUT (18,235 of 20,000 lines once, tester observation 4).
        var readers = Task.Factory.StartNew(() => Pump(process.StandardOutput, buffer), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var aborted = false;
        var abortSignalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(() =>
        {
            Volatile.Write(ref aborted, true);
            KillTree(process);
            abortSignalled.TrySetResult();
        });

        Task exited = process.WaitForExitAsync(CancellationToken.None);
        if (await Task.WhenAny(exited, abortSignalled.Task).ConfigureAwait(false) != exited)
        {
            // cancelled: the process tree was killed; give it a bounded time to disappear
            await Task.WhenAny(exited, Task.Delay(KillWait)).ConfigureAwait(false);
        }
        else
        {
            await exited.ConfigureAwait(false);
        }

        // Let the reader reach EOF; a surviving grandchild that holds the pipe open must not hold the tool call hostage. The wait is progress-based: it ends at EOF, or
        // after DrainIdleGrace without a byte, or after DrainMaxWait: the output so far is then what the command printed before it detached.
        await DrainAsync(readers, buffer).ConfigureAwait(false);

        var wasAborted = Volatile.Read(ref aborted);
        int? exitCode = null;
        string? signal = null;
        try
        {
            if (process.HasExited)
            {
                exitCode = process.ExitCode;
            }
        }
        catch (InvalidOperationException)
        {
            // no exit code available
        }

        if (wasAborted)
        {
            // killed by us: there is no meaningful exit code; .NET reports 128+signal for a signalled child
            signal = "SIGKILL";
            exitCode = null;
        }

        return new ShellExecutionResult(buffer.Snapshot(), exitCode, signal, pid, wasAborted, null);
    }

    /// <summary>Kills the process and everything it started.</summary>
    private static void KillTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // already exited
        }
    }

    private static void Pump(StreamReader reader, OutputBuffer buffer)
    {
        var chunk = new char[4096];
        try
        {
            while (true)
            {
                var read = reader.Read(chunk, 0, chunk.Length);
                if (read == 0)
                {
                    return;
                }

                buffer.Append(chunk.AsSpan(0, read));
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // the pipe was closed under us (process killed / disposed)
        }
    }

    private static async Task DrainAsync(Task readers, OutputBuffer buffer)
    {
        var started = TimeProvider.System.GetTimestamp();
        var lastProgress = started;
        var seen = buffer.Version;
        while (!readers.IsCompleted)
        {
            await Task.WhenAny(readers, Task.Delay(100)).ConfigureAwait(false);
            if (readers.IsCompleted)
            {
                return;
            }

            var now = TimeProvider.System.GetTimestamp();
            var version = buffer.Version;
            if (version != seen)
            {
                seen = version;
                lastProgress = now;
            }

            if (TimeProvider.System.GetElapsedTime(lastProgress, now) >= DrainIdleGrace || TimeProvider.System.GetElapsedTime(started, now) >= DrainMaxWait)
            {
                return;
            }
        }
    }

    /// <summary>The merged output (one pipe carries both streams, see the class summary): appended under a lock, capped.</summary>
    private sealed class OutputBuffer(Action<string>? onOutput)
    {
        private readonly Lock _gate = new();
        private readonly StringBuilder _text = new();
        private bool _capped;
        private long _version;

        /// <summary>Counts every chunk that arrived (also after the cap): the drain watches it to tell a pipe that still delivers from one that fell silent.</summary>
        public long Version => Interlocked.Read(ref _version);

        public void Append(ReadOnlySpan<char> chunk)
        {
            Interlocked.Increment(ref _version);
            string? delivered = null;
            lock (_gate)
            {
                if (_capped)
                {
                    return;
                }

                var room = MaxOutputChars - _text.Length;
                if (chunk.Length > room)
                {
                    _text.Append(chunk[..Math.Max(room, 0)]);
                    _text.Append(OutputTruncatedMarker);
                    _capped = true;
                }
                else
                {
                    _text.Append(chunk);
                }

                if (onOutput is not null)
                {
                    delivered = chunk.Length > room ? chunk[..Math.Max(room, 0)].ToString() : chunk.ToString();
                }
            }

            // never call out while holding the lock
            if (delivered is { Length: > 0 })
            {
                try
                {
                    onOutput!(delivered);
                }
                catch (Exception)
                {
                    // a faulty observer must not break the command
                }
            }
        }

        public string Snapshot()
        {
            lock (_gate)
            {
                return _text.ToString();
            }
        }
    }
}
