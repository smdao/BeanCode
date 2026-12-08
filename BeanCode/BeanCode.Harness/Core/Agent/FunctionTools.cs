using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Scheduling;
using BeanCode.Harness.Core.Tools;
using BeanCode.Sdk;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Core.Agent;

/// <summary>
/// One call of a gated tool, between the permission check and the run: its id for the UI, its input, whether the user must
/// approve it (and why), a result when it must not run, and what the user answered.
/// </summary>
internal sealed class GatedCall
{
	public required string CallId { get; init; }

	public required string Summary { get; init; }

	public required JsonObject Input { get; set; }

	public required AIFunctionArguments Arguments { get; set; }

	public required Stopwatch Clock { get; init; }

	/// <summary>How many times in a row this exact call was made.</summary>
	public int Repeats { get; init; }

	/// <summary>The result to return without running the tool (a hook stopped or denied it, plan mode, a failure before the run).</summary>
	public string? Blocked { get; set; }

	public bool NeedsApproval { get; set; }

	public string? Reason { get; set; }

	public string Detail { get; set; } = "";

	/// <summary>The question shown when the call needs approval; null for the usual "Allow tool?".</summary>
	public string? Title { get; set; }

	/// <summary>Set when the user declined: the result the model gets.</summary>
	public string? Declined { get; set; }

	/// <summary>The user declined and asked to stop the whole request.</summary>
	public bool Interrupt { get; set; }

	/// <summary>The arguments the user approved, when they changed them.</summary>
	public JsonObject? ApprovedInput { get; set; }

	/// <summary>The pictures the tool returned with its text (<see cref="ToolResultWithImages"/>); null when it returned none, or failed, or did not run.</summary>
	public IReadOnlyList<ToolImage>? Images { get; set; }
}

/// <summary>
/// A tool whose permission check can run apart from the tool itself (the Tools project's InstrumentedTool): the agent loop's scheduler
/// asks <see cref="PrepareAsync"/> for the permission, the user through <see cref="AskAsync"/>, then runs the call with <see cref="RunAsync"/>.
/// </summary>
internal interface IGatedTool
{
	Task<GatedCall> PrepareAsync(JsonObject input, CancellationToken cancellationToken);

	Task AskAsync(GatedCall call, CancellationToken cancellationToken);

	Task<string> RunAsync(GatedCall call, CancellationToken cancellationToken);
}

/// <summary>What the scheduler shows when a gated call needs approval; the approval handler of the run answers it.</summary>
internal sealed record GatedConfirmationDetails : ToolCallConfirmationDetails
{
	public override string Type => "info";

	public required IGatedTool Tool { get; init; }

	public required GatedCall Call { get; init; }
}

/// <summary>A Microsoft.Extensions.AI function as a tool of the agent loop's scheduler. With <paramref name="sendImages"/> the pictures a tool result carries go to the model after the result; without it the text alone does.</summary>
internal sealed class FunctionTool(AIFunction function, bool sendImages = true) : IDeclarativeTool
{
	readonly JsonObject _schema = JsonNode.Parse(function.JsonSchema.GetRawText()) as JsonObject ?? new JsonObject { ["type"] = "object" };

	public AIFunction Function => function;

	public string Name => function.Name;

	public string DisplayName => function.Name;

	public string Description => function.Description;

	public Kind Kind => Kind.Other;

	public JsonObject ParameterSchema => _schema;

	public bool IsOutputMarkdown => false;

	public bool CanUpdateOutput => false;

	public FunctionDeclaration Schema => new() { Name = Name, Description = Description, ParametersJsonSchema = (JsonObject)_schema.DeepClone() };

	/// <summary>The tools cut their own results to the model's window.</summary>
	public double? MaxOutputChars => double.PositiveInfinity;

	/// <summary>The tools check their own arguments and tell the model what is wrong.</summary>
	public string? ValidateToolParams(JsonObject parameters) => null;

	public IToolInvocation Build(JsonObject parameters) => new Invocation(function, parameters, sendImages);

	sealed class Invocation(AIFunction function, JsonObject parameters, bool sendImages) : IToolInvocation
	{
		GatedCall? _call;

		public JsonObject Params => parameters;

		public string GetDescription() => function.Name;

		public IReadOnlyList<ToolLocation> ToolLocations() => [];

		public async Task<PermissionDecision> GetDefaultPermissionAsync(CancellationToken cancellationToken)
		{
			if (function is not IGatedTool gated)
				return PermissionDecision.Allow;
			_call = await gated.PrepareAsync((JsonObject)parameters.DeepClone(), cancellationToken).ConfigureAwait(false);
			return _call.NeedsApproval ? PermissionDecision.Ask : PermissionDecision.Allow;
		}

		/// <summary>A call the gate wants approved is always asked: no approval mode can answer for the user.</summary>
		public bool RequiresUserInteraction() => _call?.NeedsApproval == true;

		public Task<ToolCallConfirmationDetails> GetConfirmationDetailsAsync(CancellationToken cancellationToken) =>
			Task.FromResult<ToolCallConfirmationDetails>(new GatedConfirmationDetails
			{
				Title = $"Allow {function.Name}?",
				Tool = (IGatedTool)function,
				Call = _call!,
				OnConfirm = static (_, _) => Task.CompletedTask,
			});

		public async Task<ToolResult> ExecuteAsync(CancellationToken cancellationToken, Action<ToolResultDisplay>? updateOutput = null)
		{
			string text;
			IReadOnlyList<ToolImage>? images = null;
			if (function is IGatedTool gated)
			{
				var call = _call ?? await gated.PrepareAsync((JsonObject)parameters.DeepClone(), cancellationToken).ConfigureAwait(false);
				text = await gated.RunAsync(call, cancellationToken).ConfigureAwait(false);
				images = call.Images;
			}
			else
			{
				var value = await function.InvokeAsync(ToArguments(parameters), cancellationToken).ConfigureAwait(false);
				if (value is ToolResultWithImages withImages)
				{
					text = withImages.Text;
					images = withImages.Images;
				}
				else
					text = value as string ?? JsonSerializer.Serialize(value, AIJsonUtilities.DefaultOptions);
			}
			// The pictures travel with the text as media parts of the result; the loop turns them into a user message after the tool results (ChatMessageMapper).
			PartListUnion content = sendImages && images is { Count: > 0 } ? PartListUnion.From([Part.FromText(text), .. images.Select(ImagePart)]) : text;
			return new ToolResult { LlmContent = content, ReturnDisplay = new TextDisplay(text) };
		}

		static Part ImagePart(ToolImage image)
		{
			var marker = new JsonObject { [Part.ToolImageMetadata] = image.Description };
			if (image.EstimatedTokens is { } tokens)
				marker[Part.ToolImageTokensMetadata] = tokens;
			return new Part { InlineData = new InlineData { MimeType = image.MediaType, Data = Convert.ToBase64String(image.Data.Span) }, PartMetadata = marker };
		}
	}

	internal static AIFunctionArguments ToArguments(JsonObject input)
	{
		var values = new Dictionary<string, object?>();
		foreach (var (key, value) in input)
			values[key] = value is null ? null : JsonSerializer.Deserialize<JsonElement>(value.ToJsonString());
		return new AIFunctionArguments(values);
	}
}

/// <summary>The tools of one agent run, as the scheduler finds them.</summary>
internal sealed class FunctionToolRegistry : IToolRegistry
{
	readonly Dictionary<string, IDeclarativeTool> _tools = new(StringComparer.Ordinal);

	/// <summary>Whether the pictures a tool result carries go to the model (<c>AgentClientOptions.ToolImages</c>); read when the tools are set.</summary>
	public bool SendImages { get; set; } = true;

	/// <summary>Replaces the tools with <paramref name="functions"/>.</summary>
	public void Set(IEnumerable<AIFunction> functions)
	{
		_tools.Clear();
		foreach (var function in functions)
			_tools[function.Name] = new FunctionTool(function, SendImages);
	}

	/// <summary>The function behind a tool name, or null.</summary>
	public AIFunction? Function(string name) => _tools.GetValueOrDefault(name) is FunctionTool tool ? tool.Function : null;

	public void RegisterTool(IDeclarativeTool tool) => _tools[tool.Name] = tool;

	public IDeclarativeTool? GetTool(string name) => _tools.GetValueOrDefault(name);

	public IReadOnlyList<IDeclarativeTool> GetAllTools() => [.. _tools.Values];

	public IReadOnlyList<string> GetAllToolNames() => [.. _tools.Keys];

	public IReadOnlyList<FunctionDeclaration> GetFunctionDeclarations() => [.. _tools.Values.Select(t => t.Schema)];
}

/// <summary>The approval handler of a run: a gated call asks the user through its tool (the dialog the host shows), then always proceeds,
/// so a refusal reaches the model as the tool's own "User declined" result.</summary>
internal static class GatedApproval
{
	public static ApprovalHandler Handler { get; } = async (request, cancellationToken) =>
	{
		if (request.Details is not GatedConfirmationDetails gated)
			return new ToolApprovalResponse(ToolConfirmationOutcome.Cancel);
		await gated.Tool.AskAsync(gated.Call, cancellationToken).ConfigureAwait(false);
		return new ToolApprovalResponse(ToolConfirmationOutcome.ProceedOnce);
	};
}
