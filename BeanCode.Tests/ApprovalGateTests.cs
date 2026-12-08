using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>An approval dialog blocks only its own client: another client asks at the same time, and one client still asks one dialog at a time.</summary>
public class ApprovalGateTests : IDisposable
{
	readonly string _folder = Path.Combine(Path.GetTempPath(), "beancode-approval-test-" + Guid.NewGuid().ToString("N"));

	public ApprovalGateTests() => Directory.CreateDirectory(_folder);

	public void Dispose() => Directory.Delete(_folder, true);

	/// <summary>A client whose model edits a file once (that asks) and then answers; <paramref name="onAsk"/> is its approval callback.</summary>
	AgentClient Client(string name, CanUseToolCallback onAsk, int edits = 1)
	{
		var folder = Path.Combine(_folder, name);
		Directory.CreateDirectory(Path.Combine(folder, "w"));
		File.WriteAllText(Path.Combine(folder, "w", "a.txt"), "o1 o2 o3");
		var calls = 0;
		var chat = new RoutedChat((messages, _, _) =>
		{
			var n = Interlocked.Increment(ref calls);
			return Task.FromResult(n <= edits ? RoutedChat.Call("Edit", new() { ["file_path"] = "a.txt", ["old_string"] = $"o{n}", ["new_string"] = $"n{n}" }) : RoutedChat.Text("done"));
		});
		return new AgentClient(new AgentClientOptions
		{
			ChatClient = chat,
			DataPath = folder,
			WorkspacePath = Path.Combine(folder, "w"),
			PersistSessions = false,
			PermissionMode = PermissionMode.Default,
			CanUseTool = onAsk,
			Runtime = AgentOptions.ForOpenAICompatible(routeToolsByRequest: false),
		});
	}

	[Fact]
	public async Task A_client_waiting_for_its_user_does_not_hold_up_the_approval_of_another_client()
	{
		var firstAsked = new TaskCompletionSource();
		var firstAnswer = new TaskCompletionSource<PermissionResult>();
		var secondAsked = new TaskCompletionSource();
		await using var first = Client("first", (_, _, _, _) =>
		{
			firstAsked.TrySetResult();
			return firstAnswer.Task;
		});
		await using var second = Client("second", (_, _, _, _) =>
		{
			secondAsked.TrySetResult();
			return Task.FromResult<PermissionResult>(new PermissionResultAllow());
		});

		var firstRun = first.AskAsync("go");
		await firstAsked.Task.WaitAsync(TimeSpan.FromSeconds(30));
		var secondRun = second.AskAsync("go");

		// The first client is still waiting; the second one's callback is invoked and its edit is made.
		await secondAsked.Task.WaitAsync(TimeSpan.FromSeconds(30));
		Assert.False((await secondRun.WaitAsync(TimeSpan.FromSeconds(30))).IsError);
		Assert.False(firstRun.IsCompleted);
		Assert.Equal("n1 o2 o3", File.ReadAllText(Path.Combine(_folder, "second", "w", "a.txt")));
		Assert.Equal("o1 o2 o3", File.ReadAllText(Path.Combine(_folder, "first", "w", "a.txt")));
		firstAnswer.SetResult(new PermissionResultAllow());
		Assert.False((await firstRun.WaitAsync(TimeSpan.FromSeconds(30))).IsError);
	}

	[Fact]
	public async Task Each_client_has_its_own_gate_and_keeps_it_when_it_is_configured_again()
	{
		await using var first = Client("first", (_, _, _, _) => Task.FromResult<PermissionResult>(new PermissionResultAllow()));
		await using var second = Client("second", (_, _, _, _) => Task.FromResult<PermissionResult>(new PermissionResultAllow()));
		var gate = first._host.ApprovalGate;

		first.Configure(new AgentClientOptions { ChatClient = new RoutedChat((_, _, _) => Task.FromResult(RoutedChat.Text("x"))), DataPath = Path.Combine(_folder, "first"), WorkspacePath = Path.Combine(_folder, "first", "w"), PersistSessions = false });

		Assert.NotSame(gate, second._host.ApprovalGate);
		Assert.Same(gate, first._host.ApprovalGate);
	}

	[Fact]
	public async Task The_asks_of_one_client_stay_one_at_a_time()
	{
		var inside = 0;
		var most = 0;
		await using var client = Client("only", async (_, _, _, ct) =>
		{
			var now = Interlocked.Increment(ref inside);
			lock (this)
				most = Math.Max(most, now);
			await Task.Delay(50, ct);
			Interlocked.Decrement(ref inside);
			return new PermissionResultAllow();
		}, edits: 3);

		var result = await client.AskAsync("go");

		Assert.False(result.IsError);
		Assert.Equal(1, most);
		Assert.Equal("n1 n2 n3", File.ReadAllText(Path.Combine(_folder, "only", "w", "a.txt")));
	}

	[Fact]
	public async Task A_linked_session_waiting_for_the_user_does_not_hold_up_its_parent()
	{
		var childAsked = new TaskCompletionSource();
		var childAnswer = new TaskCompletionSource<PermissionResult>();
		var parentAsked = 0;
		await using var rig = new SessionRig((messages, _, _) =>
		{
			var isChild = RoutedChat.ChildName(messages) is not null;
			return Task.FromResult(RoutedChat.AfterTool(messages) ? RoutedChat.Text("done")
				: RoutedChat.Call("Edit", new() { ["file_path"] = "a.txt", ["old_string"] = isChild ? "o1" : "o2", ["new_string"] = isChild ? "child" : "parent" }));
		}, configure: draft =>
		{
			draft.Mode = PermissionMode.Default;
			draft.CanUseTool = (_, _, context, _) =>
			{
				if (context.Title.StartsWith("[kid] ", StringComparison.Ordinal))
				{
					childAsked.TrySetResult();
					return childAnswer.Task;
				}
				Interlocked.Increment(ref parentAsked);
				return Task.FromResult<PermissionResult>(new PermissionResultAllow());
			};
		});
		File.WriteAllText(Path.Combine(rig.Folder, "w", "a.txt"), "o1 o2");

		await rig.Manager.StartAsync("kid", "edit", allowEdits: true);
		await childAsked.Task.WaitAsync(TimeSpan.FromSeconds(30));
		var parent = await rig.Parent.AskAsync("edit it").WaitAsync(TimeSpan.FromSeconds(30));

		Assert.False(parent.IsError);
		Assert.Equal(1, parentAsked);
		Assert.Equal(SessionStatus.WaitingUser, rig.Manager.Sessions[0].Status);
		childAnswer.SetResult(new PermissionResultAllow());
		await rig.Manager.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));
	}
}
