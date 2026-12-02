using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
namespace BeanCode.Harness.VectorMemory;

/// <summary>Lists every note, oldest first.</summary>
internal sealed class ListMemoriesHandler(MemoryContext context) : MemoryCommandHandler<ListMemories, MemoryHits>(context)
{
	protected override Task<MemoryHits> Handle(ListMemories command, CancellationToken ct)
	{
		var notes = Context.Database.Locked(database => database.ReadAll());
		return Task.FromResult(new MemoryHits([.. notes.Select((note, index) => MemoryContext.ToHit(note, index + 1, 0))], notes.Count));
	}

	protected override MemoryHits Fail(string problem) => new([], 0) { Problem = problem };
}
