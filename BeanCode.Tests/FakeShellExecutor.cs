using BeanCode.Harness.Core.Tools;

namespace BeanCode.Tests;

/// <summary>A shell executor that runs nothing: it writes down each request and answers with a fixed output.</summary>
internal sealed class FakeShellExecutor(string output = "hi\n", int exitCode = 0) : IShellExecutor
{
	readonly List<ShellExecutionRequest> _requests = [];

	/// <summary>The requests received so far, in order.</summary>
	public IReadOnlyList<ShellExecutionRequest> Requests
	{
		get
		{
			lock (_requests)
				return [.. _requests];
		}
	}

	public Task<ShellExecutionResult> ExecuteAsync(ShellExecutionRequest request, CancellationToken cancellationToken, Action<string>? onOutput = null)
	{
		lock (_requests)
			_requests.Add(request);
		onOutput?.Invoke(output);
		return Task.FromResult(new ShellExecutionResult(output, exitCode, null, null, false, null));
	}
}
