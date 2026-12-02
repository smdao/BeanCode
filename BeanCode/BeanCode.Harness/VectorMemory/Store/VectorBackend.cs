using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
namespace BeanCode.Harness.VectorMemory;

/// <summary>Which vector store the memory uses. Tests pick one; the app uses <see cref="Auto"/>.</summary>
internal enum VectorBackend
{
	/// <summary>sqlite-vec when its native library loads, otherwise the managed store.</summary>
	Auto,

	/// <summary>sqlite-vec only: when the extension cannot be loaded the memory reports a problem.</summary>
	SqliteVec,

	/// <summary>The managed store (vectors as blobs, cosine in C#), whatever the platform offers.</summary>
	Blob,
}
