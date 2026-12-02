using BeanCode.Harness.Core.Genai;

namespace BeanCode.Harness.Core.Tools;

/// <summary>
/// The tools a session can run. The concrete <c>ToolRegistry</c> lives in <c>BeanCode.Harness.Tools</c> (plan A-06);
/// the nearest-name suggestion for unknown tools belongs to the scheduler (D-06).
/// </summary>
public interface IToolRegistry
{
    void RegisterTool(IDeclarativeTool tool);

    /// <summary>The tool registered under exactly <paramref name="name"/>, or <c>null</c>.</summary>
    IDeclarativeTool? GetTool(string name);

    IReadOnlyList<IDeclarativeTool> GetAllTools();

    IReadOnlyList<string> GetAllToolNames();

    /// <summary>The function declarations of the tools that are enabled and not deferred.</summary>
    IReadOnlyList<FunctionDeclaration> GetFunctionDeclarations();
}
