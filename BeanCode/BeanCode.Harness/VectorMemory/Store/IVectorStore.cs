using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
namespace BeanCode.Harness.VectorMemory;

/// <summary>A note found by meaning.</summary>
/// <param name="Id">The note's record id.</param>
/// <param name="Similarity">Cosine similarity to the query vector, up to 1.</param>
internal readonly record struct VectorMatch(long Id, double Similarity);

/// <summary>
/// Where the vectors of the notes live, keyed by note id. It knows nothing of notes or models: it runs on the connection and transaction
/// of the <see cref="NoteDatabase"/> it was made for, so a note and its vector change together.
/// </summary>
internal interface IVectorStore
{
	/// <summary>The store's name as the status shows it.</summary>
	string Name { get; }

	/// <summary>Creates the table for vectors of this length if it does not exist. True when it was created now.</summary>
	bool EnsureTable(int dimension);

	/// <summary>Stores the vector of a note, replacing an earlier one. The table must exist.</summary>
	void Put(long id, float[] vector);

	/// <summary>Removes the vector of a note, if there is one.</summary>
	void Delete(long id);

	/// <summary>Removes the table and every vector in it.</summary>
	void Drop();

	/// <summary>Up to <paramref name="count"/> notes closest to the vector, most similar first. Empty when there is no table.</summary>
	IReadOnlyList<VectorMatch> Nearest(float[] vector, int count);
}
