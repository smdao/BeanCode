using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using Microsoft.Extensions.AI;

namespace BeanCode.Sdk;

/// <summary>
/// Runs scheduled prompts (see cron_create). While the app is open it checks once a minute and hands
/// due prompts to the chat. For the future it keeps one local notification per job armed for the next
/// run time, so on an iPhone, where the app cannot run in the background, a reminder still appears.
/// </summary>
public sealed class CronScheduler(CronStore store, IDeviceActions device)
{
	CancellationTokenSource? _cts;
	Func<CronJob, Task>? _runner;
	Action<CronJob>? _expired;

	/// <summary>
	/// Starts checking; <paramref name="runner"/> is called on a background thread for each due job. <paramref name="expired"/> is
	/// called for a loop that reached its time limit and was removed.
	/// </summary>
	public void Start(Func<CronJob, Task> runner, Action<CronJob>? expired = null)
	{
		_runner = runner;
		_expired = expired;
		if (_cts is not null)
			return;
		_cts = new CancellationTokenSource();
		store.Changed += () => _ = ArmNotificationsAsync();
		_ = Task.Run(() => LoopAsync(_cts.Token));
		_ = ArmNotificationsAsync();
	}

	async Task LoopAsync(CancellationToken ct)
	{
		using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
		try
		{
			do
			{
				await CheckNowAsync();
			}
			while (await timer.WaitForNextTickAsync(ct));
		}
		catch (OperationCanceledException)
		{
		}
	}

	/// <summary>Runs every job that is due now; returns how many ran.</summary>
	public async Task<int> CheckNowAsync()
	{
		foreach (var gone in store.PurgeExpired(DateTime.Now))
			_expired?.Invoke(gone);
		var due = store.Due(DateTime.Now);
		foreach (var job in due)
		{
			// Mark first, so a slow run is never started twice.
			store.MarkRun(job.Id, DateTime.Now);
			// A job of a linked session goes to it while it works; the manager answers true when it took the job.
			if (store.Router is { } route && route(job))
				continue;
			if (_runner is not null)
			{
				try
				{
					await _runner(job);
				}
				catch (Exception)
				{
					// A failed run must not stop the schedule.
				}
			}
		}
		return due.Count;
	}

	/// <summary>Schedules a notification for the next run of every job (the previous ones are replaced).</summary>
	public async Task ArmNotificationsAsync()
	{
		try
		{
			if (await device.GetNotificationPermissionAsync() != NotificationPermission.Granted)
				return;
			foreach (var job in store.All())
			{
				device.CancelNotification($"cron-{job.Id}");
				if (CronStore.NextRun(job, DateTime.Now) is { } next)
					await device.ScheduleNotificationAsync($"cron-{job.Id}", "Scheduled task", job.Prompt, next);
			}
		}
		catch (Exception)
		{
			// Notifications are a convenience; scheduling must keep working without them.
		}
	}
}
