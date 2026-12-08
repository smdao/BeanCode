using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
using System.Globalization;

namespace BeanCode.Harness.VectorMemory;

/// <summary>Vectors in a sqlite-vec <c>vec0</c> table with cosine distance. The row id of a vector is the id of its note.</summary>
internal sealed class SqliteVecStore(NoteDatabase database) : IVectorStore
{
	/// <summary>The name the status shows.</summary>
	public const string StoreName = "sqlite-vec";

	const string TableName = "note_vec";

	/// <summary>The most neighbours vec0 returns for one query; a larger k makes the query fail.</summary>
	const int MaxNeighbours = 4_096;

	public string Name => StoreName;

	public bool EnsureTable(int dimension)
	{
		if (database.TableExists(TableName))
			return false;
		// The length comes from the first vector the embedder returned, never from a constant.
		using var command = database.Command(string.Create(CultureInfo.InvariantCulture,
			$"CREATE VIRTUAL TABLE {TableName} USING vec0(embedding float[{dimension}] distance_metric=cosine)"));
		command.ExecuteNonQuery();
		return true;
	}

	public void Put(long id, float[] vector)
	{
		Delete(id);
		using var command = database.Command($"INSERT INTO {TableName}(rowid, embedding) VALUES (@id, @vector)", ("@id", id), ("@vector", NoteText.ToBytes(vector)));
		command.ExecuteNonQuery();
	}

	public void Delete(long id)
	{
		if (!database.TableExists(TableName))
			return;
		using var command = database.Command($"DELETE FROM {TableName} WHERE rowid = @id", ("@id", id));
		command.ExecuteNonQuery();
	}

	public void Drop()
	{
		using var command = database.Command($"DROP TABLE IF EXISTS {TableName}");
		command.ExecuteNonQuery();
	}

	public IReadOnlyList<VectorMatch> Nearest(float[] vector, int count)
	{
		if (!database.TableExists(TableName))
			return [];
		using var command = database.Command($"SELECT rowid, distance FROM {TableName} WHERE embedding MATCH @vector AND k = @count ORDER BY distance",
			("@vector", NoteText.ToBytes(vector)), ("@count", (long)Math.Min(count, MaxNeighbours)));
		using var reader = command.ExecuteReader();
		var matches = new List<VectorMatch>();
		while (reader.Read())
		{
			// vec0 answers NULL for the distance to a vector of zeros: there is no cosine, so it is not a match.
			if (reader.IsDBNull(1))
				continue;
			matches.Add(new VectorMatch(reader.GetInt64(0), 1 - reader.GetDouble(1)));
		}
		return matches;
	}
}
