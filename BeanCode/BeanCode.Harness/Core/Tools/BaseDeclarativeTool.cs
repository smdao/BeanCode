using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Genai;

namespace BeanCode.Harness.Core.Tools;

/// <summary>
/// Base class for declarative tools that separates validation from execution (<c>BaseDeclarativeTool</c>,
/// <c>tools/tools.ts:300-540</c>): <see cref="Build"/> validates parameters, then defers to
/// <see cref="CreateInvocation"/>.
/// </summary>
public abstract class BaseDeclarativeTool(
    string name,
    string displayName,
    string description,
    Kind kind,
    JsonObject parameterSchema,
    bool isOutputMarkdown = true,
    bool canUpdateOutput = false) : IDeclarativeTool
{
    public string Name { get; } = name;

    public string DisplayName { get; } = displayName;

    public string Description { get; } = description;

    public Kind Kind { get; } = kind;

    public JsonObject ParameterSchema { get; } = parameterSchema;

    public bool IsOutputMarkdown { get; } = isOutputMarkdown;

    public bool CanUpdateOutput { get; } = canUpdateOutput;

    public FunctionDeclaration Schema => new()
    {
        Name = Name,
        Description = Description,
        // JsonNode cannot be re-parented: hand out a copy.
        ParametersJsonSchema = (JsonObject)ParameterSchema.DeepClone(),
    };

    public virtual double? MaxOutputChars => null;

    public virtual TruncateKeep TruncateKeep => TruncateKeep.Both;

    /// <summary>
    /// Validates the raw parameters: first the JSON schema (<see cref="ToolSchemaValidator"/>, which coerces common LLM mistakes
    /// such as numeric strings IN PLACE — callers pass their own clone, trap T-04), then the tool-specific
    /// <see cref="ValidateToolParamValues"/>. Returns the first error message, or <c>null</c>.
    /// </summary>
    public virtual string? ValidateToolParams(JsonObject parameters)
    {
        var errors = ToolSchemaValidator.Validate(ParameterSchema, parameters);
        return errors ?? ValidateToolParamValues(parameters);
    }

    /// <summary>Tool-specific checks beyond the schema (paths, cross-field rules); a message when invalid, otherwise <c>null</c>.</summary>
    protected virtual string? ValidateToolParamValues(JsonObject parameters) => null;

    /// <summary>
    /// Validates the parameters (schema, then values) and creates the invocation.
    /// </summary>
    /// <exception cref="ToolValidationException">The parameters are invalid; the scheduler maps it to <c>INVALID_TOOL_PARAMS</c>.</exception>
    public IToolInvocation Build(JsonObject parameters)
    {
        var validationError = ValidateToolParams(parameters);
        if (!string.IsNullOrEmpty(validationError))
        {
            throw new ToolValidationException(validationError);
        }

        return CreateInvocation(parameters);
    }

    protected abstract IToolInvocation CreateInvocation(JsonObject parameters);

    /// <summary>Builds and executes the tool in one step; never throws (<c>validateBuildAndExecute</c>).</summary>
    public async Task<ToolResult> ValidateBuildAndExecuteAsync(JsonObject parameters, CancellationToken cancellationToken)
    {
        IToolInvocation invocation;
        try
        {
            invocation = Build(parameters);
        }
        catch (Exception e)
        {
            return new ToolResult
            {
                LlmContent = $"Error: Invalid parameters provided. Reason: {e.Message}",
                ReturnDisplay = e.Message,
                Error = new ToolResultError(e.Message, ToolErrorType.InvalidToolParams),
            };
        }

        try
        {
            return await invocation.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            return new ToolResult
            {
                LlmContent = $"Error: Tool call execution failed. Reason: {e.Message}",
                ReturnDisplay = e.Message,
                Error = new ToolResultError(e.Message, ToolErrorType.ExecutionFailed),
            };
        }
    }
}
