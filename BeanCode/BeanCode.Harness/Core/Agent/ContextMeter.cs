using BeanCode.Sdk;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Core.Agent;

/// <summary>
/// Token estimates shared by the agent loop (to decide when to compact) and the UI (to show
/// context usage), so both always agree. Apple's OS 26 API reports no token counts, so the
/// estimate is about 1 token per 3.5 characters.
/// </summary>
internal static class ContextMeter
{
	public const double CharsPerToken = 3.5;

	public static int Estimate(string? text) => text is null ? 0 : (int)Math.Ceiling(text.Length / CharsPerToken);

	public static int Estimate(IEnumerable<ChatMessage> messages) => messages.Sum(m => 4 + m.Contents.Sum(c => c switch
	{
		TextContent t => Estimate(t.Text),
		FunctionCallContent f => Estimate(f.Name) + Estimate(f.Arguments is null ? null : JsonSerializer.Serialize(f.Arguments, AIJsonUtilities.DefaultOptions)),
		FunctionResultContent r => Estimate(ResultText(r)),
		_ => 0,
	}));

	/// <summary>Name, description and schema of every tool, which the model receives with each request.</summary>
	public static int EstimateTools(IEnumerable<AIFunction> tools) =>
		tools.Sum(t => Estimate(t.Name) + Estimate(t.Description) + Estimate(t.JsonSchema.GetRawText()));

	public static string ResultText(FunctionResultContent result) => result.Result switch
	{
		null => "",
		string s => s,
		JsonElement { ValueKind: JsonValueKind.String } e => e.GetString() ?? "",
		var other => JsonSerializer.Serialize(other, AIJsonUtilities.DefaultOptions),
	};
}
