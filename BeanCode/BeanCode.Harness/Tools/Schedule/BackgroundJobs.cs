using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using Microsoft.Extensions.AI;
using System.Text;

namespace BeanCode.Sdk;

public enum BackgroundStatus { Running, Completed, Failed, Stopped }

/// <summary>One job running in the background: a shell command or a helper agent.</summary>
public sealed class BackgroundJob(string id, string kind, string title, CancellationTokenSource cts, string? agentId = null, string? agentType = null)
{
	const int MaxChars = 200_000;
	readonly object _gate = new();
	readonly StringBuilder _output = new();
	int _cursor;

	public string Id { get; } = id;

	public string Kind { get; } = kind;

	public string Title { get; } = title;

	/// <summary>For a helper agent: its agent id (<c>agent-1</c>), which SendMessage takes. Null for other jobs.</summary>
	public string? AgentId { get; } = agentId;

	/// <summary>For a helper agent: its subagent type. Null for other jobs.</summary>
	public string? AgentType { get; } = agentType;

	public DateTimeOffset Started { get; } = DateTimeOffset.Now;

	public BackgroundStatus Status { get; private set; } = BackgroundStatus.Running;

	public int? ExitCode { get; private set; }

	public CancellationToken Token => cts.Token;

	public void Append(string text)
	{
		lock (_gate)
		{
			_output.Append(text);
			if (_output.Length > MaxChars)
			{
				var drop = _output.Length - MaxChars;
				_output.Remove(0, drop);
				_cursor = Math.Max(0, _cursor - drop);
			}
		}
	}

	public void Finish(BackgroundStatus status, int? exitCode = null)
	{
		lock (_gate)
		{
			if (Status == BackgroundStatus.Running)
			{
				Status = status;
				ExitCode = exitCode;
			}
		}
	}

	public string AllOutput()
	{
		lock (_gate)
			return _output.ToString();
	}

	/// <summary>Output produced since the previous call.</summary>
	public string ReadNew()
	{
		lock (_gate)
		{
			var text = _output.ToString(_cursor, _output.Length - _cursor);
			_cursor = _output.Length;
			return text;
		}
	}

	public int PendingChars
	{
		get { lock (_gate) return _output.Length - _cursor; }
	}

	public void Cancel() => cts.Cancel();

	int _announced;

	/// <summary>True once, for the first caller: the end of the job is announced exactly once, whether it was stopped or ran to its end.</summary>
	internal bool TryAnnounce() => Interlocked.Exchange(ref _announced, 1) == 0;
}

/// <summary>Registry of background jobs, so the model can start work, check on it, wait for it and stop it.</summary>
public sealed class BackgroundJobs
{
	readonly object _gate = new();
	readonly Dictionary<string, BackgroundJob> _jobs = [];
	int _next = 1;

	/// <summary>Raised, on any thread, after a job has ended (completed, failed or stopped) and its output is complete.</summary>
	public event Action<BackgroundJob>? Finished;

	public BackgroundJob Start(string kind, string title, Func<BackgroundJob, Task> body, string? agentId = null, string? agentType = null)
	{
		BackgroundJob job;
		lock (_gate)
		{
			job = new BackgroundJob($"b{_next++}", kind, title, new CancellationTokenSource(), agentId, agentType);
			_jobs[job.Id] = job;
		}
		_ = Task.Run(async () =>
		{
			try
			{
				await body(job);
				job.Finish(BackgroundStatus.Completed, 0);
			}
			catch (OperationCanceledException)
			{
				job.Finish(BackgroundStatus.Stopped);
			}
			catch (Exception ex)
			{
				job.Append($"\n[failed: {ex.GetBaseException().Message}]\n");
				job.Finish(BackgroundStatus.Failed);
			}
			Announce(job);
		});
		return job;
	}

	/// <summary>Raises <see cref="Finished"/> once per job; a job that was stopped is announced when it is stopped, not when its task returns.</summary>
	void Announce(BackgroundJob job)
	{
		if (!job.TryAnnounce())
			return;
		try
		{
			Finished?.Invoke(job);
		}
		catch (Exception)
		{
			// A faulty listener must not break the job.
		}
	}

	public BackgroundJob? Get(string id)
	{
		lock (_gate)
			return _jobs.GetValueOrDefault(id.Trim());
	}

	public IReadOnlyList<BackgroundJob> List()
	{
		lock (_gate)
			return [.. _jobs.Values];
	}

	public bool Stop(string id)
	{
		var job = Get(id);
		if (job is null || job.Status != BackgroundStatus.Running)
			return false;
		job.Cancel();
		job.Finish(BackgroundStatus.Stopped);
		// The helper may be in a model call that takes a while to notice: the note does not wait for it.
		Announce(job);
		return true;
	}

	public void StopAll()
	{
		foreach (var job in List().Where(j => j.Status == BackgroundStatus.Running))
			Stop(job.Id);
	}
}
