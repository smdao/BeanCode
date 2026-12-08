using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Genai;

namespace BeanCode.Harness.Core.Chat;

/// <summary>
/// Deep copies of history entries (<c>cloneApiHistory</c>). Parts are immutable records, so only the mutable
/// <see cref="JsonObject"/> payloads (call arguments, response bodies, part metadata) need real cloning; the marker
/// properties (<c>ProviderCallId</c>, <c>ArgumentsWereIncomplete</c>, <c>IsOpenAiReasoningThought</c>) survive because the
/// copies are made with <c>with</c> (trap T-12).
/// </summary>
public static class HistoryCloning
{
    public static Content Clone(Content content) =>
        content.Parts is null ? content with { } : content with { Parts = content.Parts.Select(Clone).ToList() };

    public static Part Clone(Part part) => part with
    {
        FunctionCall = part.FunctionCall is { } call ? call with { Args = CloneObject(call.Args) } : null,
        FunctionResponse = part.FunctionResponse is { } response
            ? response with
            {
                Response = CloneObject(response.Response),
                Parts = response.Parts?.Select(Clone).ToList(),
            }
            : null,
        InlineData = part.InlineData is { } inline ? inline with { } : null,
        PartMetadata = CloneObject(part.PartMetadata),
    };

    public static List<Content> CloneAll(IEnumerable<Content> history) => [.. history.Select(Clone)];

    private static JsonObject? CloneObject(JsonObject? value) => value is null ? null : (JsonObject)value.DeepClone();
}
