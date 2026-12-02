using BeanCode.Sdk;
using Microsoft.Extensions.AI;
namespace BeanCode.Harness.Core.Agent;

/// <summary>
/// The tools the model has asked for with find_tools in this conversation. They stay loaded until the chat is
/// cleared, like the tools Claude Code loads on demand.
/// </summary>
internal sealed class LoadedTools
{
	readonly object _gate = new();
	readonly HashSet<string> _names = [];
	int _version;

	/// <summary>Changes every time the set changes, so a runner can tell when to rebuild its tool list.</summary>
	public int Version
	{
		get { lock (_gate) return _version; }
	}

	public IReadOnlyList<string> Names
	{
		get { lock (_gate) return [.. _names]; }
	}

	public bool Contains(string name)
	{
		lock (_gate)
			return _names.Contains(name);
	}

	/// <summary>Adds tools; returns how many were not loaded before.</summary>
	public int Add(IEnumerable<string> names)
	{
		var added = 0;
		lock (_gate)
		{
			foreach (var name in names)
				if (_names.Add(name))
					added++;
			if (added > 0)
				_version++;
		}
		return added;
	}

	public void Clear()
	{
		lock (_gate)
		{
			if (_names.Count == 0)
				return;
			_names.Clear();
			_version++;
		}
	}
}
