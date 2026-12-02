using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Tools;

namespace BeanCode.Harness.Core.Events;

/// <summary>
/// Synthetic responses and the repeat circuit breaker for duplicate provider tool calls
/// (<c>core/turn.ts:348-435</c>).
/// </summary>
public static class DuplicateProviderToolCall
{
    public const string ToolLoopSkippedMetadata = Part.ToolLoopSkippedMetadata;

    public const string ToolLoopSkippedMessage = "Tool skipped because the model repeated a tool-call id.";

    private static string DuplicateProviderToolCallMessage(string providerCallId) =>
        $"Duplicate provider tool call id \"{providerCallId}\" was already handled. "
        + "The duplicate tool call was ignored and not executed again. If you "
        + "intended to run this tool again, re-issue the call with a new unique "
        + "tool-call id (or explicitly different arguments).";

    public static ToolCallResponseInfo CreateDuplicateProviderToolCallResponse(ToolCallRequestInfo request)
    {
        var providerCallId = request.ProviderCallId ?? request.CallId;
        return CreateNotStartedToolErrorResponse(request, DuplicateProviderToolCallMessage(providerCallId));
    }

    public static ToolCallResponseInfo CreateNotStartedToolErrorResponse(
        ToolCallRequestInfo request,
        string message,
        ToolErrorType errorType = ToolErrorType.ExecutionFailed) =>
        new()
        {
            CallId = request.CallId,
            ResponseParts =
            [
                new Part
                {
                    FunctionResponse = new FunctionResponse
                    {
                        Id = request.CallId,
                        Name = request.Name,
                        Response = new JsonObject { ["error"] = message },
                    },
                },
            ],
            ResultDisplay = message,
            Error = new InvalidOperationException(message),
            ErrorType = errorType,
            ExecutionStatus = ToolExecutionStatus.NotStarted,
        };

    public static void MarkDuplicateProviderToolCallResponseSent(string providerCallId, ISet<string> duplicateProviderToolCallResponseIds) =>
        duplicateProviderToolCallResponseIds.Add(providerCallId);

    /// <summary>
    /// Finds the first tool call in <paramref name="items"/> that must trip the repeated-duplicate circuit
    /// breaker. <paramref name="isReplayOfHandled"/> decides whether an item replays an already-handled call
    /// (same provider id AND same (name, args) fingerprint); an id collision with different args is not a
    /// replay and never trips the breaker. A replay trips it once a synthetic duplicate response was already
    /// sent for its provider id, or when the same handled id replays more than once within one batch.
    /// </summary>
    public static T? FindRepeatedDuplicateProviderToolCall<T>(
        IReadOnlyList<T> items,
        Func<T, string?> getProviderCallId,
        Func<T, bool> isReplayOfHandled,
        IReadOnlySet<string> duplicateProviderToolCallResponseIds)
        where T : class
    {
        var repeatedProviderIds = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var providerCallId = getProviderCallId(item);
            if (string.IsNullOrEmpty(providerCallId) || !isReplayOfHandled(item))
            {
                continue;
            }

            repeatedProviderIds[providerCallId] = repeatedProviderIds.GetValueOrDefault(providerCallId) + 1;
        }

        return items.FirstOrDefault(item =>
        {
            var providerCallId = getProviderCallId(item);
            return providerCallId is not null
                && isReplayOfHandled(item)
                && (duplicateProviderToolCallResponseIds.Contains(providerCallId)
                    || repeatedProviderIds.GetValueOrDefault(providerCallId) > 1);
        });
    }
}
