using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
namespace BeanCode.Harness.VectorMemory;

/// <summary>Reports what the memory holds and how complete its vectors are.</summary>
internal sealed class GetMemoryStatusHandler(MemoryContext context) : MemoryCommandHandler<GetMemoryStatus, MemoryStatus>(context)
{
	/// <summary>The store name when the memory file cannot be opened.</summary>
	const string UnavailableStore = "unavailable";

	protected override Task<MemoryStatus> Handle(GetMemoryStatus command, CancellationToken ct)
	{
		var embedderModelId = Context.Embedder?.ModelId;
		var status = Context.Database.Locked(database => new MemoryStatus(
			database.Count(),
			database.GetMeta(NoteDatabase.ModelIdKey),
			embedderModelId,
			Context.Binding.StoredDimension(),
			database.CountMissing(),
			Context.VectorStoreName,
			Context.IsReindexing));
		return Task.FromResult(status);
	}

	protected override MemoryStatus Fail(string problem) =>
		new(0, null, Context.Embedder?.ModelId, null, 0, UnavailableStore, Context.IsReindexing) { Problem = problem };
}
