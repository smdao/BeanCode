using BeanCode.Harness.Core.Diagnostics;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Tools;

namespace BeanCode.Harness.Tools;

/// <summary>
/// The tools a session can run (<c>ToolRegistry</c>, <c>tools/tool-registry.ts</c>), reduced to what Phase 1 uses: register, look up,
/// list and declare. Thread-safe. The nearest-name suggestion for an unknown tool is NOT here: it belongs to the scheduler
/// (<c>ToolSuggestion</c>, plan D-06).
/// </summary>
/// <remarks>
/// A name that is already registered is overwritten with a warning (upstream behaviour for built-in tools). A tool the host marks as
/// disabled — typically by a whole-tool deny rule, <c>PermissionManager.IsToolEnabled</c> — is skipped at registration time and not
/// retroactively removed (the upstream "next refresh" semantic). Sorting is ordinal (plan A-23), not locale-dependent.
/// </remarks>
public sealed class ToolRegistry : IToolRegistry
{
    private static readonly DebugLogger Logger = DebugLogger.Create("TOOL_REGISTRY");

    private readonly Lock _gate = new();
    private readonly Dictionary<string, IDeclarativeTool> _tools = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];
    private readonly Func<string, bool>? _isToolDisabled;

    /// <param name="isToolDisabled">
    /// Whether a tool name is disabled for this session (a whole-tool deny rule). Consulted by <see cref="RegisterTool"/>; a disabled
    /// tool is never registered.
    /// </param>
    public ToolRegistry(Func<string, bool>? isToolDisabled = null)
    {
        _isToolDisabled = isToolDisabled;
    }

    /// <summary>Registers (or replaces) a tool under its <see cref="IDeclarativeTool.Name"/>.</summary>
    public void RegisterTool(IDeclarativeTool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        // TODO(port): S-61 refusesHostTool/MCP collision renaming (asFullyQualifiedTool), app-only tools and lazy tool factories — skipped because MCP and deferred tools are Phase 2
        if (_isToolDisabled?.Invoke(tool.Name) == true)
        {
            Logger.Info($"Tool \"{tool.Name}\" skipped: disabled for this session.");
            return;
        }

        lock (_gate)
        {
            if (_tools.ContainsKey(tool.Name))
            {
                Logger.Warn($"Tool with name \"{tool.Name}\" is already registered. Overwriting.");
            }
            else
            {
                _order.Add(tool.Name);
            }

            _tools[tool.Name] = tool;
        }
    }

    /// <summary>Removes the tool registered under <paramref name="name"/>; unknown names are ignored.</summary>
    public void UnregisterTool(string name)
    {
        lock (_gate)
        {
            if (_tools.Remove(name))
            {
                _order.Remove(name);
            }
        }
    }

    /// <summary>The tool registered under exactly <paramref name="name"/> (case-sensitive), or <c>null</c>.</summary>
    public IDeclarativeTool? GetTool(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        lock (_gate)
        {
            return _tools.GetValueOrDefault(name);
        }
    }

    /// <summary>The registered tool names, in registration order.</summary>
    public IReadOnlyList<string> GetAllToolNames()
    {
        lock (_gate)
        {
            return [.. _order];
        }
    }

    /// <summary>The registered tools sorted by display name (ordinal), then by name.</summary>
    public IReadOnlyList<IDeclarativeTool> GetAllTools()
    {
        lock (_gate)
        {
            return [.. _tools.Values.OrderBy(t => t.DisplayName, StringComparer.Ordinal).ThenBy(t => t.Name, StringComparer.Ordinal)];
        }
    }

    /// <summary>The function declarations sent to the model, sorted by declared name (ordinal), then display name.</summary>
    public IReadOnlyList<FunctionDeclaration> GetFunctionDeclarations()
    {
        IDeclarativeTool[] tools;
        lock (_gate)
        {
            tools = [.. _tools.Values];
        }

        return [.. tools
            .OrderBy(t => t.Schema.Name, StringComparer.Ordinal)
            .ThenBy(t => t.DisplayName, StringComparer.Ordinal)
            .Select(t => t.Schema)];
    }
}
