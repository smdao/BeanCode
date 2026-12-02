using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
namespace BeanCode.Harness.VectorMemory;

/// <summary>Deletes one note, and its vector, in one transaction.</summary>
internal sealed class ForgetMemoryHandler(MemoryContext context) : MemoryCommandHandler<ForgetMemory, ForgetResult>(context)
{
	protected override Task<ForgetResult> Handle(ForgetMemory command, CancellationToken ct)
	{
		var result = Context.Database.Locked(database =>
		{
			// The store is chosen before the transaction starts: choosing may load a native library into the connection.
			var store = database.HasEmbedded() ? Context.Vectors : null;
			return database.InTransaction(() =>
			{
				if (database.IdOfNumber(command.Number) is not { } id)
					return new ForgetResult(false, database.Count());
				var note = database.Find(id);
				database.Delete(id);
				if (note is { Embedded: true })
					store!.Delete(id);
				return new ForgetResult(true, database.Count());
			});
		});
		if (result.Forgotten)
			Context.Publish(new MemoryForgotten(command.Number, result.Count));
		return Task.FromResult(result);
	}

	protected override ForgetResult Fail(string problem) => new(false, 0) { Problem = problem };
}
