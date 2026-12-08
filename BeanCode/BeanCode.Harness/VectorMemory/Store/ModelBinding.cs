using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
using System.Globalization;

namespace BeanCode.Harness.VectorMemory;

/// <summary>How the saved vectors relate to the embedder that is plugged in now.</summary>
internal enum BindingState
{
	/// <summary>No vector was stored yet, so no model is recorded.</summary>
	Unbound,

	/// <summary>The recorded model (and vector length) is the embedder's: vectors can be compared.</summary>
	Bound,

	/// <summary>The embedder is another model, or makes vectors of another length: the saved vectors are worthless.</summary>
	Rebind,
}

/// <summary>
/// Remembers which model the saved vectors came from (<c>model_id</c>) and how long they are (<c>dim</c>), and starts over when either
/// changes: vectors of different models are never compared. Text is never lost; only the vectors are rebuilt.
/// </summary>
internal sealed class ModelBinding(NoteDatabase database)
{
	/// <summary>Compares the recorded model with the embedder's, without changing anything. <paramref name="dimension"/> is null when no vector is at hand yet.</summary>
	public BindingState Check(string modelId, int? dimension)
	{
		if (database.GetMeta(NoteDatabase.ModelIdKey) is not { } stored)
			return BindingState.Unbound;
		if (!string.Equals(stored, modelId, StringComparison.Ordinal))
			return BindingState.Rebind;
		return dimension is { } length && StoredDimension() is { } recorded && recorded != length ? BindingState.Rebind : BindingState.Bound;
	}

	/// <summary>The length of the saved vectors, or null before the first one.</summary>
	public int? StoredDimension() =>
		int.TryParse(database.GetMeta(NoteDatabase.DimensionKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var length) ? length : null;

	/// <summary>
	/// Brings the record in line with the embedder. A first vector records the model; a changed model or length makes a copy of the file
	/// (when there are notes), drops the vector table and marks every note as having no vector. Call it inside the database lock, with
	/// no transaction open, and before the vector table is used.
	/// </summary>
	/// <returns>True when the vectors were dropped and a background rebuild has to start.</returns>
	public bool Apply(IVectorStore store, string modelId, int? dimension)
	{
		switch (Check(modelId, dimension))
		{
			case BindingState.Bound:
				return RepairMissingTable(store, dimension);
			case BindingState.Unbound:
				database.InTransaction(() => Record(modelId, dimension));
				return false;
			default:
				var hasNotes = database.Count() > 0;
				if (hasNotes)
					database.Backup();
				database.InTransaction(() =>
				{
					store.Drop();
					database.ClearEmbedded();
					database.DeleteMeta(NoteDatabase.DimensionKey);
					Record(modelId, dimension);
				});
				return hasNotes;
		}
	}

	/// <summary>
	/// A vector table that went missing (the file was used by a program with the other store) leaves notes that claim to have a vector. They are
	/// marked as having none, so the rebuild gives them one.
	/// </summary>
	bool RepairMissingTable(IVectorStore store, int? dimension)
	{
		if (dimension is not { } length)
			return false;
		return database.InTransaction(() =>
		{
			if (StoredDimension() is null)
				database.SetMeta(NoteDatabase.DimensionKey, length.ToString(CultureInfo.InvariantCulture));
			if (!store.EnsureTable(length) || !database.HasEmbedded())
				return false;
			database.ClearEmbedded();
			return true;
		});
	}

	void Record(string modelId, int? dimension)
	{
		database.SetMeta(NoteDatabase.ModelIdKey, modelId);
		if (dimension is { } length)
			database.SetMeta(NoteDatabase.DimensionKey, length.ToString(CultureInfo.InvariantCulture));
	}
}
