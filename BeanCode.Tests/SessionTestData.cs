using BeanCode.Sdk;

namespace BeanCode.Tests;

/// <summary>Builds saved sessions for the tests of <see cref="SessionStore"/>.</summary>
static class SessionTestData
{
	/// <summary>The time of the first line a test writes; every later line is a minute after the one before.</summary>
	public static readonly DateTimeOffset Start = new(2026, 11, 23, 9, 0, 0, TimeSpan.Zero);

	public static string NewFolder() => Path.Combine(Path.GetTempPath(), "beancode-session-test-" + Guid.NewGuid().ToString("N"));

	public static DateTimeOffset Minute(int n) => Start.AddMinutes(n);

	/// <summary>Writes <paramref name="exchanges"/> exchanges ("question N", "answer N"), the first line at <see cref="Start"/>.</summary>
	public static void Exchanges(SessionStore store, string id, int exchanges, int firstMinute = 0)
	{
		var records = new List<SessionRecord>();
		for (var n = 0; n < exchanges; n++)
		{
			records.Add(new SessionRecord("user", Minute(firstMinute + 2 * n), Text: $"question {n}"));
			records.Add(new SessionRecord("assistant", Minute(firstMinute + 2 * n + 1), Text: $"answer {n}"));
		}
		store.Append(id, records);
	}

	public static string[] Roles(AgentSession session) => [.. session.Messages.Select(m => m.Role)];

	public static string[] Texts(AgentSession session) => [.. session.Messages.Select(m => m.Text)];
}
