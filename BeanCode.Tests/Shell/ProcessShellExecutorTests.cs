using Xunit;
using System.Diagnostics;
using BeanCode.Harness.Core.Tools;
using BeanCode.Harness.Core.Utils;
using BeanCode.Shell;

namespace BeanCode.Tests;

// Spawns real processes: POSIX commands only (/bin/sh semantics, echo, sleep, cat, seq). Waits are bounded by generous 60 s guards, never asserted as durations.
public class ProcessShellExecutorTests : IDisposable
{
    private readonly TempWorkspace _ws = new();
    private readonly ProcessShellExecutor _executor = new();

    public ProcessShellExecutorTests()
    {
        Assert.False(OperatingSystem.IsWindows(), "POSIX only (plan A-26)");
    }

    public void Dispose() => _ws.Dispose();

    private static CancellationTokenSource Guard() => new(TimeSpan.FromSeconds(60));

    private Task<ShellExecutionResult> Run(string command, CancellationToken ct, Action<string>? onOutput = null) =>
        _executor.ExecuteAsync(new ShellExecutionRequest(command, _ws.Root), ct, onOutput);

    [Fact]
    public async Task Runs_a_command_and_returns_its_output_and_exit_code()
    {
        using var guard = Guard();
        var result = await Run("echo hello", guard.Token);
        Assert.Equal("hello\n", result.Output);
        Assert.Equal(0, result.ExitCode);
        Assert.False(result.Aborted);
        Assert.Null(result.Error);
        Assert.Null(result.Signal);
        Assert.True(result.Pid > 0);
    }

    [Fact]
    public async Task A_non_zero_exit_is_a_result_not_an_exception()
    {
        using var guard = Guard();
        var result = await Run("echo bad; exit 3", guard.Token);
        Assert.Equal(3, result.ExitCode);
        Assert.Equal("bad\n", result.Output);
        Assert.False(result.Aborted);
    }

    [Fact]
    public async Task ProcessShellExecutor_merges_stdout_and_stderr_and_closes_stdin()
    {
        // plan WP6d must-be-green; the gaps between the writes make the arrival order deterministic
        using var guard = Guard();
        var merged = await Run("echo one; sleep 0.3; echo two 1>&2; sleep 0.3; echo three", guard.Token);
        Assert.Equal("one\ntwo\nthree\n", merged.Output);

        // `cat` would block forever if stdin stayed open: it returns at once because stdin is closed immediately
        var cat = await Run("cat", guard.Token);
        Assert.Equal(0, cat.ExitCode);
        Assert.Equal(string.Empty, cat.Output);
        Assert.False(cat.Aborted);
    }

    // Fix round 1, tester finding V-04: the merge happens in the OS (one pipe), not in two reader tasks, so no timing can reorder it.
    [Fact]
    public async Task Interleaved_writes_to_stdout_and_stderr_keep_the_order_they_were_written_in()
    {
        using var guard = Guard();
        var result = await Run("for i in $(seq 1 400); do echo out$i; echo err$i 1>&2; done", guard.Token);
        var expected = string.Concat(Enumerable.Range(1, 400).Select(i => $"out{i}\nerr{i}\n"));
        Assert.Equal(expected, result.Output);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task The_wrapper_that_merges_the_streams_is_invisible_to_the_command()
    {
        // the shell the command sees IS the child process (exec): same pid, same $0, the command text is its own `-c` argument (a bash error names that shell,
        // not the wrapper), and its stderr is the stdout pipe
        using var guard = Guard();
        var result = await Run("echo \"$$ $0\"; echo 'to stderr' 1>&2; bad syntax here 2>&1 | cat; exit 7", guard.Token);
        var shell = File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh";
        Assert.Equal(7, result.ExitCode);
        Assert.StartsWith($"{result.Pid} {shell}\nto stderr\n", result.Output);
        Assert.Contains($"{shell}: ", result.Output.Split('\n')[2]); // "<shell>: [line N: ]bad: command not found"
        Assert.Contains("bad: command not found", result.Output);
        Assert.False(result.Aborted);
    }

    [Fact]
    public async Task A_command_that_closes_its_own_stderr_or_redirects_it_still_works()
    {
        using var guard = Guard();
        var result = await Run("echo a 1>&2; exec 2>/dev/null; echo hidden 1>&2; echo b", guard.Token);
        Assert.Equal("a\nb\n", result.Output);
        var closed = await Run("exec 2>&-; echo c", guard.Token);
        Assert.Equal("c\n", closed.Output);
        Assert.Equal(0, closed.ExitCode);
    }

    [Fact]
    public async Task Runs_in_the_requested_directory()
    {
        using var guard = Guard();
        var sub = _ws.CreateDirectory("sub dir");
        var result = await _executor.ExecuteAsync(new ShellExecutionRequest("pwd", sub), guard.Token);
        Assert.Equal(PathUtils.RealpathNearestExisting(sub), PathUtils.RealpathNearestExisting(result.Output.Trim()));
    }

    [Fact]
    public async Task A_missing_working_directory_is_reported_as_an_error_not_thrown()
    {
        using var guard = Guard();
        var result = await _executor.ExecuteAsync(new ShellExecutionRequest("echo hi", _ws.PathOf("does-not-exist")), guard.Token);
        Assert.NotNull(result.Error);
        Assert.Null(result.ExitCode);
        Assert.Equal(string.Empty, result.Output);
        Assert.False(result.Aborted);
    }

    [Fact]
    public async Task Reads_utf8_output_correctly()
    {
        using var guard = Guard();
        var result = await Run("printf 'héllo 日本語 😀'", guard.Token);
        Assert.Equal("héllo 日本語 😀", result.Output);
    }

    [Fact]
    public async Task A_lot_of_output_is_not_lost_or_reordered()
    {
        using var guard = Guard();
        var result = await Run("seq 1 20000", guard.Token);
        var lines = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(20000, lines.Length);
        Assert.Equal(Enumerable.Range(1, 20000).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)), lines);
    }

    [Fact]
    public async Task Output_beyond_the_cap_is_discarded_with_a_marker_and_the_command_still_finishes()
    {
        // plan T-19: shell output cap (10 MiB)
        using var guard = Guard();
        var result = await Run("yes 0123456789012345678901234567890123456789 | head -c 12000000; echo done-marker", guard.Token);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(ProcessShellExecutor.MaxOutputChars + ProcessShellExecutor.OutputTruncatedMarker.Length, result.Output.Length);
        Assert.EndsWith(ProcessShellExecutor.OutputTruncatedMarker, result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Streams_the_output_to_the_callback_as_it_arrives()
    {
        using var guard = Guard();
        var chunks = new List<string>();
        var result = await Run("echo first; sleep 0.2; echo second", guard.Token, chunk =>
        {
            lock (chunks)
            {
                chunks.Add(chunk);
            }
        });
        Assert.Equal("first\nsecond\n", result.Output);
        lock (chunks)
        {
            Assert.Equal(result.Output, string.Concat(chunks));
            Assert.True(chunks.Count >= 2);
        }
    }

    [Fact]
    public async Task A_token_cancelled_up_front_never_starts_the_process()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var marker = _ws.PathOf("created-by-command");
        var result = await Run($"touch '{marker}'", cts.Token);
        Assert.True(result.Aborted);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task Cancel_kills_the_command_and_reports_the_output_so_far()
    {
        using var guard = Guard();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(guard.Token);
        var result = await Run("echo started; sleep 60", cts.Token, chunk =>
        {
            if (chunk.Contains("started", StringComparison.Ordinal))
            {
                cts.Cancel();
            }
        });
        Assert.True(result.Aborted);
        Assert.Equal("started\n", result.Output);
        Assert.Null(result.ExitCode);
        Assert.Equal("SIGKILL", result.Signal);
    }

    [Fact]
    public async Task ProcessShellExecutor_kills_process_tree_on_cancel()
    {
        // plan WP6d must-be-green: `sleep 30 & wait` — the grandchild must die with the shell
        using var guard = Guard();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(guard.Token);
        var pidText = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = await Run("sleep 30 & echo $!; wait", cts.Token, chunk =>
        {
            if (int.TryParse(chunk.Trim(), out var pid))
            {
                pidText.TrySetResult(pid);
                cts.Cancel();
            }
        });
        Assert.True(result.Aborted);
        var childPid = await pidText.Task.WaitAsync(guard.Token);
        Assert.True(await WaitUntilGoneAsync(childPid, guard.Token), $"the grandchild {childPid} is still running");
        Assert.True(await WaitUntilGoneAsync(result.Pid!.Value, guard.Token), "the shell is still running");
    }

    [Fact]
    public async Task A_background_grandchild_holding_the_pipes_does_not_hold_the_call_hostage()
    {
        using var guard = Guard();
        var result = await Run("sleep 30 & echo $!; echo launched", guard.Token);
        try
        {
            Assert.Equal(0, result.ExitCode);
            Assert.EndsWith("launched\n", result.Output, StringComparison.Ordinal);
        }
        finally
        {
            if (int.TryParse(result.Output.Split('\n')[0], out var pid))
            {
                Kill(pid);
            }
        }
    }

    // ---- fix round 4 (tester observation 4, DEV-C104): the drain after the process exited waits for progress, not for one fixed second -------------------------------

    [Fact]
    public async Task Output_a_background_process_writes_after_the_shell_exited_is_kept_while_it_keeps_arriving()
    {
        using var guard = Guard();

        var result = await Run("(sleep 1.5; echo late) & echo now", guard.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("now\nlate\n", result.Output); // the old fixed 1 s grace returned before `late`
    }

    [Fact]
    public async Task A_pipe_that_a_background_process_holds_open_and_never_writes_to_is_given_up_after_the_idle_grace()
    {
        using var guard = Guard();
        var watch = Stopwatch.StartNew();

        var result = await Run("sleep 30 & echo $!; echo launched", guard.Token);

        try
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(9), "the call was held for " + watch.Elapsed);
            Assert.EndsWith("launched\n", result.Output, StringComparison.Ordinal);
        }
        finally
        {
            if (int.TryParse(result.Output.Split('\n')[0], out var pid))
            {
                Kill(pid);
            }
        }
    }

    [Fact]
    public async Task Every_line_of_a_large_output_arrives_whatever_the_machine_is_doing_in_parallel()
    {
        // the output of the whole class under 4 copies of itself (tester observation 4) is checked by the run-it-four-times evidence; this pins the shape of the test it relied on
        using var guard = Guard();
        var result = await Run("seq 1 50000", guard.Token);
        var lines = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(50000, lines.Length);
        Assert.Equal("50000", lines[^1]);
    }

    [Fact]
    public async Task Timeout_through_AbortScope_kills_the_tree_and_reports_the_reason()
    {
        // the pieces the shell tool combines: AbortScope(timeout) -> token -> executor; the manual clock makes it instant
        var clock = new ManualTimeProvider();
        using var guard = Guard();
        using var scope = AbortScope.Linked(guard.Token, TimeSpan.FromMilliseconds(1000), clock);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = Run("echo up; sleep 60", scope.Token, chunk =>
        {
            if (chunk.Contains("up", StringComparison.Ordinal))
            {
                started.TrySetResult();
            }
        });
        await started.Task.WaitAsync(guard.Token);
        clock.Advance(1000);
        var result = await running;
        Assert.True(result.Aborted);
        Assert.Equal(AbortReason.Timeout, scope.Reason);
        Assert.Equal("up\n", result.Output);
    }

    [Fact]
    public async Task Concurrent_runs_do_not_share_output()
    {
        using var guard = Guard();
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Run($"echo run-{i}; sleep 0.1; echo end-{i}", guard.Token)));
        for (var i = 0; i < 8; i++)
        {
            Assert.Equal($"run-{i}\nend-{i}\n", results[i].Output);
        }
    }

    private static async Task<bool> WaitUntilGoneAsync(int pid, CancellationToken ct)
    {
        for (var i = 0; i < 200; i++)
        {
            if (!IsRunning(pid))
            {
                return true;
            }

            await Task.Delay(50, ct);
        }

        return !IsRunning(pid);
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited)
            {
                return false;
            }

            // a zombie (killed but not yet reaped) still "exists": ask ps for its state
            using var ps = Process.Start(new ProcessStartInfo("ps", $"-o stat= -p {pid}") { RedirectStandardOutput = true, UseShellExecute = false });
            var state = ps!.StandardOutput.ReadToEnd().Trim();
            ps.WaitForExit();
            return state.Length > 0 && !state.StartsWith('Z');
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static void Kill(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill();
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            // already gone
        }
    }
}