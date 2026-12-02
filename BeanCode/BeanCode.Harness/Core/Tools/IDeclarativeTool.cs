using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Genai;

namespace BeanCode.Harness.Core.Tools;

/// <summary>How much of an oversized tool output is kept (<c>truncateKeep</c>).</summary>
public enum TruncateKeep
{
    Head,
    Tail,
    Both,
}

/// <summary>
/// A tool that validates parameters and builds invocations (<c>ToolBuilder</c>/<c>DeclarativeTool</c>,
/// <c>tools/tools.ts:249-500</c>).
/// </summary>
public interface IDeclarativeTool
{
    /// <summary>The internal name of the tool (used for API calls).</summary>
    string Name { get; }

    string DisplayName { get; }

    string Description { get; }

    Kind Kind { get; }

    /// <summary>The JSON schema (draft-07 subset, plan A-27) of the parameters.</summary>
    JsonObject ParameterSchema { get; }

    bool IsOutputMarkdown { get; }

    bool CanUpdateOutput { get; }

    /// <summary>The function declaration sent to the model.</summary>
    FunctionDeclaration Schema { get; }

    /// <summary>
    /// Max model-facing characters for this tool's output before the scheduler spills it to disk.
    /// <c>null</c> uses the global truncation threshold; <see cref="double.PositiveInfinity"/> means the tool
    /// manages its own size (exempt from scheduler truncation).
    /// </summary>
    double? MaxOutputChars => null;

    /// <summary>Direction kept when this tool's oversized output is truncated.</summary>
    TruncateKeep TruncateKeep => TruncateKeep.Both;

    /// <summary>Validates the raw tool parameters; an error message when invalid, otherwise <c>null</c>.</summary>
    string? ValidateToolParams(JsonObject parameters);

    /// <summary>Validates the raw parameters and builds an invocation; throws when validation fails.</summary>
    IToolInvocation Build(JsonObject parameters);

    // TODO(port): S-61 IDeclarativeTool.shouldDefer/alwaysLoad/searchHint — skipped because deferred tools and tool-search are Phase 2
    // TODO(port): S-64 IDeclarativeTool.toAutoClassifierInput — skipped because the auto-mode classifier is not ported
}
