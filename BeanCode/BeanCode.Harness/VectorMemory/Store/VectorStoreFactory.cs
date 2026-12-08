using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

namespace BeanCode.Harness.VectorMemory;

/// <summary>
/// Picks the vector store for a database. The sqlite-vec extension is loaded only when the first vector is stored or searched, never when the
/// file is opened, so a program without an embedder (the command line) never needs the native library. Where the library is missing or
/// cannot load, the managed store takes over. What was found is remembered for the whole process.
/// </summary>
internal static class VectorStoreFactory
{
	const string ExtensionName = "vec0";
	const string VersionQuery = "select vec_version()";
	const string InMemoryDatabase = "Data Source=:memory:";

	static readonly object s_gate = new();

	// Null until the first attempt. An ExtensionPath of null means the extension is not available here.
	static LoadOutcome? s_outcome;

	sealed record LoadOutcome(string? ExtensionPath);

	/// <summary>The store for this database. Call it inside the database lock, with no transaction open.</summary>
	/// <exception cref="StoreUnavailableException"><paramref name="backend"/> asks for sqlite-vec and it cannot be loaded.</exception>
	public static IVectorStore Create(NoteDatabase database, VectorBackend backend)
	{
		if (backend == VectorBackend.Blob)
			return new SqliteBlobStore(database);
		lock (s_gate)
		{
			if (Resolve(path => TryLoad(database.Connection, path, () => database.Command(VersionQuery))))
				return new SqliteVecStore(database);
		}
		return backend == VectorBackend.SqliteVec
			? throw new StoreUnavailableException("the sqlite-vec extension could not be loaded")
			: new SqliteBlobStore(database);
	}

	/// <summary>True when the sqlite-vec library loads on this machine. Tests use it to skip the checks that need the real extension.</summary>
	public static bool IsSqliteVecAvailable()
	{
		lock (s_gate)
		{
			if (s_outcome is null)
			{
				using var probe = new SqliteConnection(InMemoryDatabase);
				probe.Open();
				Resolve(path => TryLoad(probe, path, () => NewVersionQuery(probe)));
			}
			return s_outcome!.ExtensionPath is not null;
		}
	}

	/// <summary>Loads the extension with the remembered path, or finds a path that works the first time. Call it inside the lock.</summary>
	static bool Resolve(Func<string, bool> load)
	{
		if (s_outcome is { } known)
			return known.ExtensionPath is { } path && load(path);
		foreach (var candidate in Candidates())
		{
			if (load(candidate))
			{
				s_outcome = new LoadOutcome(candidate);
				return true;
			}
		}
		s_outcome = new LoadOutcome(null);
		return false;
	}

	/// <summary>
	/// The paths to try: where the NuGet package puts the library, then next to the program, and only last the bare name, which the operating
	/// system looks up on its own search path (a library of that name found there must not win over the one that ships with the program).
	/// </summary>
	static IEnumerable<string> Candidates()
	{
		var file = ExtensionName + LibraryExtension();
		var packaged = Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", file);
		if (File.Exists(packaged))
			yield return packaged;
		var beside = Path.Combine(AppContext.BaseDirectory, file);
		if (File.Exists(beside))
			yield return beside;
		yield return ExtensionName;
	}

	static string LibraryExtension() =>
		OperatingSystem.IsWindows() ? ".dll" : OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst() || OperatingSystem.IsIOS() ? ".dylib" : ".so";

	static SqliteCommand NewVersionQuery(SqliteConnection connection)
	{
		var command = connection.CreateCommand();
		command.CommandText = VersionQuery;
		return command;
	}

	/// <summary>Loads the extension into the connection and checks that it answers. Any failure means "not available".</summary>
	static bool TryLoad(SqliteConnection connection, string path, Func<SqliteCommand> versionQuery)
	{
		try
		{
			connection.EnableExtensions(true);
			try
			{
				connection.LoadExtension(path);
			}
			finally
			{
				// Loaded functions stay; what is switched off again is the SQL function load_extension().
				connection.EnableExtensions(false);
			}
			using var command = versionQuery();
			return command.ExecuteScalar() is string;
		}
		catch (Exception)
		{
			return false;
		}
	}
}
