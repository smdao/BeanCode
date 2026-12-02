using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
namespace BeanCode.Harness.VectorMemory;

/// <summary>
/// Vectors as blobs in an ordinary table, compared one by one in C#. It needs no native library, so it runs on every platform; with a
/// few thousand notes a search takes about a millisecond.
/// </summary>
internal sealed class SqliteBlobStore(NoteDatabase database) : IVectorStore
{
	/// <summary>The name the status shows.</summary>
	public const string StoreName = "blob";

	const string TableName = "note_blob";

	public string Name => StoreName;

	public bool EnsureTable(int dimension)
	{
		if (database.TableExists(TableName))
			return false;
		using var command = database.Command($"CREATE TABLE {TableName} (id INTEGER PRIMARY KEY, embedding BLOB NOT NULL)");
		command.ExecuteNonQuery();
		return true;
	}

	public void Put(long id, float[] vector)
	{
		using var command = database.Command($"INSERT OR REPLACE INTO {TableName}(id, embedding) VALUES (@id, @vector)", ("@id", id), ("@vector", NoteText.ToBytes(vector)));
		command.ExecuteNonQuery();
	}

	public void Delete(long id)
	{
		if (!database.TableExists(TableName))
			return;
		using var command = database.Command($"DELETE FROM {TableName} WHERE id = @id", ("@id", id));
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
		using var command = database.Command($"SELECT id, embedding FROM {TableName}");
		using var reader = command.ExecuteReader();
		var matches = new List<VectorMatch>();
		while (reader.Read())
		{
			// A blob of another length belongs to another model; it is never compared.
			if (NoteText.ToVector((byte[])reader.GetValue(1)) is { } stored && stored.Length == vector.Length)
				matches.Add(new VectorMatch(reader.GetInt64(0), NoteText.Cosine(vector, stored)));
		}
		return [.. matches.OrderByDescending(m => m.Similarity).ThenBy(m => m.Id).Take(count)];
	}
}
