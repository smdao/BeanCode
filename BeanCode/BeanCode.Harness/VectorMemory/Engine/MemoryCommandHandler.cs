using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
namespace BeanCode.Harness.VectorMemory;

/// <summary>Does the work of one kind of command. The engine finds the handler by the command's type.</summary>
internal interface IMemoryHandler
{
	/// <summary>The command type this handler answers.</summary>
	Type CommandType { get; }

	/// <summary>Runs the command and returns its result.</summary>
	Task<MemoryResult> HandleAsync(object command, CancellationToken ct);

	/// <summary>The result to give when the memory file cannot be used: empty values and the problem text.</summary>
	MemoryResult Failure(string problem);
}

/// <summary>A handler with typed command and result.</summary>
internal abstract class MemoryCommandHandler<TCommand, TResult>(MemoryContext context) : IMemoryHandler
	where TCommand : IMemoryCommand<TResult>
	where TResult : MemoryResult
{
	protected MemoryContext Context { get; } = context;

	public Type CommandType => typeof(TCommand);

	public async Task<MemoryResult> HandleAsync(object command, CancellationToken ct) =>
		await Handle((TCommand)command, ct).ConfigureAwait(false);

	public MemoryResult Failure(string problem) => Fail(problem);

	/// <summary>Does the work.</summary>
	protected abstract Task<TResult> Handle(TCommand command, CancellationToken ct);

	/// <summary>The empty result with the problem set.</summary>
	protected abstract TResult Fail(string problem);
}
