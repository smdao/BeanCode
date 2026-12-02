using BeanCode.Harness.Core.Diagnostics;
using Xunit;

namespace BeanCode.Tests;

/// <summary>Every debug-log line says which session wrote it, so the lines of several sessions in one file can be told apart.</summary>
public class DebugLoggerSessionTests : IDisposable
{
	readonly string _file = Path.Combine(Path.GetTempPath(), "beancode-log-test-" + Guid.NewGuid().ToString("N") + ".log");

	public void Dispose()
	{
		if (File.Exists(_file))
			File.Delete(_file);
	}

	[Fact]
	public void A_line_carries_the_first_six_characters_of_the_session_id()
	{
		var logger = DebugLogger.CreateForFile("AGENT_LOOP", _file);
		using (DebugLogger.ForSession("21622cabcdef0123"))
			logger.Info("round 1");

		var line = File.ReadAllText(_file);

		Assert.Contains("[INFO] [AGENT_LOOP] [sess 21622c] round 1", line);
	}

	[Fact]
	public void A_line_without_a_session_has_no_mark_and_the_mark_ends_with_the_scope()
	{
		var logger = DebugLogger.CreateForFile("RETRY", _file);
		logger.Warn("before");
		using (DebugLogger.ForSession("aaaaaabbbb"))
		{
			using (DebugLogger.ForSession("ccccccdddd"))
				logger.Warn("inner");
			logger.Warn("outer");
		}
		logger.Warn("after");

		var lines = File.ReadAllLines(_file);

		Assert.DoesNotContain("[sess", lines[0]);
		Assert.Contains("[sess cccccc] inner", lines[1]);
		Assert.Contains("[sess aaaaaa] outer", lines[2]);
		Assert.DoesNotContain("[sess", lines[3]);
	}

	[Fact]
	public async Task Sessions_that_run_at_the_same_time_keep_their_own_marks()
	{
		var logger = DebugLogger.CreateForFile("AGENT_LOOP", _file);

		await Task.WhenAll(new[] { "111111", "222222", "333333" }.Select(id => Task.Run(async () =>
		{
			using (DebugLogger.ForSession(id))
			{
				for (var i = 0; i < 20; i++)
				{
					await Task.Yield();
					logger.Debug($"{id} step {i}");
				}
			}
		})));

		var lines = File.ReadAllLines(_file);
		Assert.Equal(60, lines.Length);
		Assert.All(lines, line => Assert.Contains($"[sess {line.Split("] ")[^1][..6]}]", line));
	}

	[Fact]
	public async Task A_short_id_is_used_whole_and_an_empty_one_gives_no_mark()
	{
		var logger = DebugLogger.CreateForFile("X", _file);
		using (DebugLogger.ForSession("abc"))
			logger.Info("short");
		using (DebugLogger.ForSession(""))
			logger.Info("empty");
		await Task.CompletedTask;

		var lines = File.ReadAllLines(_file);

		Assert.Contains("[sess abc] short", lines[0]);
		Assert.DoesNotContain("[sess", lines[1]);
	}
}
