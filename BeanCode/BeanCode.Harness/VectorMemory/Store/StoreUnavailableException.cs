using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
namespace BeanCode.Harness.VectorMemory;

/// <summary>
/// The memory file cannot be used (not a database, no access, a disk error). The engine turns it into the Problem text of the command's
/// result. Nothing was written to the file and nothing was deleted: the next command tries to open it again.
/// </summary>
internal sealed class StoreUnavailableException : Exception
{
	const string FileName = "memory.db";

	public StoreUnavailableException(string reason, Exception? inner = null)
		: base(Describe(reason), inner)
	{
	}

	/// <summary>The sentence for the user or the model.</summary>
	public static string Describe(string reason) =>
		$"Memory is unavailable: {reason.Trim().TrimEnd('.')}. The file {FileName} was left unchanged.";
}
