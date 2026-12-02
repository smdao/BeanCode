using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace BeanCode.Harness.Core.Genai;

/// <summary>
/// A model-requested tool call, shaped like <c>FunctionCall</c> of <c>@google/genai</c>.
/// </summary>
/// <remarks>
/// The two <see cref="JsonIgnoreAttribute"/> properties are the C# analogue of upstream's non-enumerable
/// symbol markers (<c>PROVIDER_TOOL_CALL_ID</c>, <c>INCOMPLETE_TOOL_CALL_ARGS</c>): they never reach the wire
/// or a log. Unlike the JS object spread, a <c>with</c> copy keeps them.
/// </remarks>
public sealed record FunctionCall
{
    public string? Id { get; init; }

    public string? Name { get; init; }

    public JsonObject? Args { get; init; }

    /// <summary>The call id the provider emitted (upstream <c>getProviderToolCallId</c>).</summary>
    [JsonIgnore]
    public string? ProviderCallId { get; init; }

    /// <summary>
    /// True when the arguments arrived unterminated and were repaired into shape
    /// (upstream <c>toolCallArgumentsWereIncomplete</c>, <c>incomplete-tool-call-args.ts</c>).
    /// </summary>
    [JsonIgnore]
    public bool ArgumentsWereIncomplete { get; init; }
}
