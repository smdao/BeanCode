using System.Globalization;
using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Chat;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Utils;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>What reported usage says about a suspected token-limit cut (<c>TruncationUsageVerdict</c>).</summary>
public enum TruncationUsageVerdict
{
    /// <summary>Consumption reached the threshold, so a real cut is plausible.</summary>
    Corroborated,

    /// <summary>Consumption is decisively below the ceiling: not a token-limit cut.</summary>
    Disproved,

    /// <summary>No usable evidence either way; the legacy brace-depth inference stands.</summary>
    Unknown,
}

// Response side of converter.ts: convertOpenAIResponseToLlm (1463-1607), convertOpenAIChunkToLlm (1608-2219, reduced),
// the truncation heuristics (2221-2276) and the finish-reason map (2278-2294).
public static partial class OpenAIContentConverter
{
    /// <summary>
    /// Fraction of the output budget a response must have consumed before incomplete tool-call JSON may be attributed to
    /// max_tokens truncation. Deliberately conservative: genuine truncation lands at ~100% of the budget, so 50% keeps
    /// the heuristic for plausible cuts while clearing it for responses that ended far below the ceiling.
    /// </summary>
    public const double TruncationCompletionTokenRatioThreshold = 0.5;

    /// <summary>Converts a non-streamed OpenAI completion to a Gemini-style response (<c>convertOpenAIResponseToLlm</c>).</summary>
    public static GenerateContentResponse ConvertOpenAIResponseToLlm(ChatCompletion openAiResponse, RequestContext requestContext)
    {
        ArgumentNullException.ThrowIfNull(openAiResponse);
        ArgumentNullException.ThrowIfNull(requestContext);

        var choice = openAiResponse.Choices.Count > 0 ? openAiResponse.Choices[0] : null;
        var message = choice?.Message;
        var reasoningText = message?.ReasoningContent ?? message?.Reasoning;
        var response = new GenerateContentResponse();

        if (choice is not null)
        {
            var parts = new List<Part>();
            IReadOnlyList<Part> textParts = !string.IsNullOrEmpty(message?.Content)
                ? ConvertOpenAITextToParts(message.Content, requestContext, final: true)
                : [];

            // Handle reasoning content (thoughts). Tagged thinking providers may put thoughts in content, while other
            // responses still use reasoning_content. Preserve the separate reasoning channel unless content parsing
            // already produced thought parts.
            if (!string.IsNullOrEmpty(reasoningText) && !HasThoughtPart(textParts))
            {
                parts.Add(ThoughtUtils.CreateOpenAIReasoningThoughtPart(reasoningText));
            }

            // Handle text content
            parts.AddRange(textParts);

            // Handle tool calls
            foreach (var toolCall in message?.ToolCalls ?? [])
            {
                if (!toolCall.HasFunction)
                {
                    continue;
                }

                var args = new JsonObject();
                var incomplete = false;
                if (!string.IsNullOrEmpty(toolCall.FunctionArguments))
                {
                    if (SafeJson.TryParse(toolCall.FunctionArguments, out var parsed))
                    {
                        args = parsed as JsonObject ?? new JsonObject();
                    }
                    else
                    {
                        // safeJsonParse: repair, else {}. Repaired arguments were cut off or malformed: keep the
                        // data-loss guard armed for edit/write_file (T-09).
                        incomplete = JsonRepair.TryRepair(toolCall.FunctionArguments, out var repaired);
                        args = repaired as JsonObject ?? new JsonObject();
                        incomplete = incomplete && repaired is JsonObject;
                    }
                }

                // TODO(port): S-26 thoughtSignature / extra_content.google.thought_signature — skipped because they are Gemini-specific
                parts.Add(new Part
                {
                    FunctionCall = new FunctionCall
                    {
                        Id = toolCall.Id,
                        Name = toolCall.FunctionName,
                        Args = args,
                        ArgumentsWereIncomplete = incomplete,
                    },
                });
            }

            response.Candidates =
            [
                new Candidate
                {
                    Content = new Content { Role = "model", Parts = parts },
                    FinishReason = MapOpenAIFinishReasonToLlm(string.IsNullOrEmpty(choice.FinishReason) ? "stop" : choice.FinishReason),
                    Index = 0,
                },
            ];
        }
        else
        {
            response.Candidates = [];
        }

        response.ResponseId = openAiResponse.Id;
        response.CreateTime = CreateTime(openAiResponse.Created, requestContext);
        response.ModelVersion = string.IsNullOrEmpty(openAiResponse.Model) ? null : openAiResponse.Model;

        // Add usage metadata if available
        if (openAiResponse.Usage is { } usage)
        {
            var completionTokens = usage.CompletionTokens ?? 0;
            var thinkingTokens = usage.ReasoningTokens;
            if (thinkingTokens is null)
            {
                var estimatedThinkingTokens = TextTokenEstimator.EstimateTextTokens(reasoningText ?? string.Empty);
                thinkingTokens = completionTokens > 0 ? Math.Min(estimatedThinkingTokens, completionTokens) : estimatedThinkingTokens;
                if (thinkingTokens > 0)
                {
                    Logger.Debug($"convertOpenAIResponseToLlm: reasoning_tokens absent; estimated {thinkingTokens} from text");
                }
            }

            response.UsageMetadata = BuildUsageMetadata(usage, thinkingTokens.Value);
        }

        return response;
    }

    /// <summary>
    /// Converts one OpenAI stream chunk to a Gemini-style response (<c>convertOpenAIChunkToLlm</c>).
    /// <see cref="RequestContext.ToolCallParser"/> carries the tool-call parser of this stream: callers must attach a
    /// fresh parser at stream start and pass the same context for every chunk of that stream; concurrent streams must
    /// use distinct contexts or their tool-call buffers interleave (T-17).
    /// </summary>
    /// <exception cref="InvalidStreamError"><c>MALFORMED_TOOL_CALL</c> when the finished stream holds a malformed tool call.</exception>
    public static GenerateContentResponse ConvertOpenAIChunkToLlm(ChatCompletionChunk chunk, RequestContext requestContext)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        ArgumentNullException.ThrowIfNull(requestContext);

        var choice = chunk.Choices.Count > 0 ? chunk.Choices[0] : null;
        var response = new GenerateContentResponse();
        var toolCallParser = requestContext.ToolCallParser
            ?? throw new InvalidOperationException(
                "ConvertOpenAIChunkToLlm requires requestContext.ToolCallParser — attach a fresh StreamingToolCallParser at stream start.");

        if (choice is not null)
        {
            var finished = !string.IsNullOrEmpty(choice.FinishReason);
            var delta = choice.Delta;
            var parts = new List<Part>();
            List<Part> contentParts = [];

            // Handle reasoning content (thoughts).
            var reasoningText = delta?.ReasoningContent ?? delta?.Reasoning;

            // TODO(port): S-23 hasThinkingTagInReasoning detection, taggedThinkingTagsAfterReasoning, contentOnlyThinkingTagLeaks and the trailing-tag filter — skipped because they are provider-specific heuristics
            // TODO(port): S-28 normalizeStreamingTextDelta (cumulative-snapshot de-dup) — skipped because it is DashScope-only and can drop legitimately repeated text
            // Handle text content
            if (delta?.Content is { } rawContent)
            {
                // Skip empty-string push mid-stream; still call on finish_reason to flush any buffered tagged-thinking content.
                if (rawContent.Length > 0 || finished)
                {
                    contentParts = ConvertOpenAITextToParts(rawContent, requestContext, finished);
                }
            }
            else if (finished)
            {
                // Flush any buffered tagged-thinking content on stream end
                contentParts = ConvertOpenAITextToParts(string.Empty, requestContext, final: true);
            }

            if (HasThoughtPart(contentParts))
            {
                requestContext.HasTaggedThinkingThought = true;
                requestContext.PendingReasoningText = null;
                Logger.Debug("convertOpenAIChunkToLlm: tagged thinking content emitted a thought; dropping buffered reasoning");
                if (requestContext.PendingContentParts is { Count: > 0 } buffered)
                {
                    Logger.Debug($"convertOpenAIChunkToLlm: flushing {buffered.Count} buffered content part(s) before tagged content");
                    parts.AddRange(buffered);
                    requestContext.PendingContentParts = null;
                }
            }

            if (!string.IsNullOrEmpty(reasoningText) && (!requestContext.TaggedThinkingTags || !requestContext.HasTaggedThinkingThought))
            {
                requestContext.ReasoningTokenUnits += TextTokenEstimator.EstimateTextTokenUnits(reasoningText);
                if (!requestContext.TaggedThinkingTags)
                {
                    parts.Add(ThoughtUtils.CreateOpenAIReasoningThoughtPart(reasoningText));
                }
                else if (!requestContext.HasTaggedThinkingThought)
                {
                    requestContext.PendingReasoningText = (requestContext.PendingReasoningText ?? string.Empty) + reasoningText;
                    Logger.Debug(
                        $"convertOpenAIChunkToLlm: buffered reasoning text ({requestContext.PendingReasoningText.Length} chars) for tagged stream");
                }
            }

            if (requestContext.TaggedThinkingTags
                && !requestContext.HasTaggedThinkingThought
                && !string.IsNullOrEmpty(requestContext.PendingReasoningText)
                && contentParts.Count > 0)
            {
                (requestContext.PendingContentParts ??= []).AddRange(contentParts);
                Logger.Debug($"convertOpenAIChunkToLlm: buffered {contentParts.Count} content part(s) behind pending reasoning");
                contentParts = [];
            }

            if (finished
                && requestContext.TaggedThinkingTags
                && !requestContext.HasTaggedThinkingThought
                && !string.IsNullOrEmpty(requestContext.PendingReasoningText))
            {
                Logger.Debug("convertOpenAIChunkToLlm: flushing buffered reasoning for tagged stream with no tagged thought");
                parts.Add(ThoughtUtils.CreateOpenAIReasoningThoughtPart(requestContext.PendingReasoningText));
                requestContext.PendingReasoningText = null;
            }

            if (finished && requestContext.PendingContentParts is { Count: > 0 } pending)
            {
                Logger.Debug($"convertOpenAIChunkToLlm: flushing {pending.Count} buffered content part(s) on stream finish");
                parts.AddRange(pending);
                requestContext.PendingContentParts = null;
            }

            parts.AddRange(contentParts);

            // Handle tool calls using the stream-local parser
            // TODO(port): S-11 tool-call preparation metadata (setToolCallPreparations) — skipped because preparation events are not ported (spec §1.2)
            foreach (var toolCall in delta?.ToolCalls ?? [])
            {
                var index = toolCall.Index ?? 0;
                if (!string.IsNullOrEmpty(toolCall.FunctionArguments))
                {
                    toolCallParser.AddChunk(index, toolCall.FunctionArguments, toolCall.Id, toolCall.FunctionName);
                }
                else
                {
                    // Empty chunk for metadata-only updates
                    toolCallParser.AddChunk(index, string.Empty, toolCall.Id, toolCall.FunctionName);
                }
            }

            var toolCallWithoutName = toolCallParser.HasNamelessToolCall();
            var completedToolCalls = finished ? toolCallParser.GetCompletedToolCalls() : [];

            // Some providers report "stop" or "tool_calls" for JSON cut off by the token limit, so validate the parser
            // state independently of finish_reason.
            var toolCallsTruncated = finished && toolCallParser.HasIncompleteToolCalls();

            if (finished
                && (toolCallParser.HasInvalidToolCallIndex()
                    || toolCallWithoutName
                    || (choice.FinishReason == "tool_calls" && completedToolCalls.Count == 0)))
            {
                requestContext.PendingUntrustedResponseParts = null;
                throw new InvalidStreamError("Model response contained a malformed tool call.", InvalidStreamErrorType.MALFORMED_TOOL_CALL);
            }

            // While a tool call has no name yet, visible output is held: the call may turn out malformed and the turn be
            // retried, which would show the text twice. (Upstream also holds behind thinking-tag candidates: S-23.)
            var shouldHoldParts = !finished && toolCallWithoutName;
            if (shouldHoldParts)
            {
                (requestContext.PendingUntrustedResponseParts ??= []).AddRange(parts);
                parts.Clear();
            }
            else if (requestContext.PendingUntrustedResponseParts is { } held)
            {
                parts = [.. held, .. parts];
                requestContext.PendingUntrustedResponseParts = null;
            }

            // Only emit function calls when streaming is complete (finish_reason is present)
            if (finished)
            {
                foreach (var toolCall in completedToolCalls)
                {
                    if (!string.IsNullOrEmpty(toolCall.Name))
                    {
                        // TODO(port): S-26 thoughtSignature on the functionCall part — skipped because it is Gemini-specific
                        parts.Add(new Part
                        {
                            FunctionCall = new FunctionCall
                            {
                                Id = string.IsNullOrEmpty(toolCall.Id) ? NewFallbackToolCallId(requestContext) : toolCall.Id,
                                Name = toolCall.Name,
                                Args = toolCall.Args,
                            },
                        });
                    }
                }
            }

            // If tool call JSON was truncated, override to "length" so downstream (Turn) correctly sets
            // WasOutputTruncated. Brace depth alone does not prove truncation: providers can emit malformed (e.g. fused)
            // tool-call arguments that end incomplete without any token-limit cut, and the override then misdiagnoses
            // the schema-validation failure as max_tokens truncation (upstream issue 12970). Only apply it when the
            // reported usage cannot disprove truncation.
            var suspectTruncation = toolCallsTruncated && choice.FinishReason != "length";
            var usageVerdict = CorroborateTruncationFromCompletionTokens(chunk.Usage?.CompletionTokens, requestContext.MaxOutputTokens);
            if (suspectTruncation)
            {
                // The two numbers the heuristic was decided from have to be recoverable from a log.
                Logger.Debug(
                    $"Truncated tool-call finish_reason override: providerFinishReason={choice.FinishReason} "
                    + $"completionTokens={chunk.Usage?.CompletionTokens?.ToString(CultureInfo.InvariantCulture) ?? "null"} "
                    + $"maxOutputTokens={requestContext.MaxOutputTokens?.ToString(CultureInfo.InvariantCulture) ?? "null"} "
                    + $"verdict={usageVerdict} overrideApplied={usageVerdict != TruncationUsageVerdict.Disproved}");
            }

            var effectiveFinishReason = suspectTruncation && usageVerdict != TruncationUsageVerdict.Disproved
                ? "length"
                : choice.FinishReason;
            if (suspectTruncation && usageVerdict == TruncationUsageVerdict.Unknown)
            {
                // This chunk carried no usable usage, which is the normal case: the pipeline requests
                // stream_options.include_usage and under that convention the finish chunk reports no usage while the
                // totals land on a later `choices: []` chunk. Hand the provider's own reason to the pipeline so it can
                // settle the rewrite on the parked finish response, where the delayed evidence is merged in.
                requestContext.PendingTruncationOverride = MapOpenAIFinishReasonToLlm(choice.FinishReason);
            }

            if (suspectTruncation && usageVerdict == TruncationUsageVerdict.Disproved)
            {
                // The token-limit diagnosis is withdrawn, so WasOutputTruncated will not be set downstream — but the
                // arguments really did arrive unterminated and were repaired into shape. Mark them so the scheduler's
                // reject-incomplete-file-writes guard stays armed and only the wording follows the corrected diagnosis.
                parts = MarkToolCallArgumentsIncomplete(parts);
            }

            // Only include the finishReason when finish_reason is present
            var candidate = new Candidate
            {
                Content = new Content { Role = "model", Parts = parts },
                Index = 0,
            };
            if (!string.IsNullOrEmpty(effectiveFinishReason))
            {
                candidate.FinishReason = MapOpenAIFinishReasonToLlm(effectiveFinishReason);
            }

            response.Candidates = [candidate];
        }
        else
        {
            response.Candidates = [];
        }

        response.ResponseId = chunk.Id;
        response.CreateTime = CreateTime(chunk.Created, requestContext);
        response.ModelVersion = string.IsNullOrEmpty(chunk.Model) ? null : chunk.Model;

        // Add usage metadata if available in the chunk
        if (chunk.Usage is { } usage)
        {
            var completionTokens = usage.CompletionTokens ?? 0;
            var estimatedThinkingTokens = Math.Ceiling(requestContext.ReasoningTokenUnits / (double)TextTokenEstimator.TokenEstimateUnitsPerToken);
            var thinkingTokens = usage.ReasoningTokens
                ?? (completionTokens > 0 ? Math.Min(estimatedThinkingTokens, completionTokens) : estimatedThinkingTokens);
            if (usage.ReasoningTokens is null && estimatedThinkingTokens > 0)
            {
                Logger.Debug($"convertOpenAIChunkToLlm: reasoning_tokens absent; estimated {thinkingTokens} from streamed text");
            }

            response.UsageMetadata = BuildUsageMetadata(usage, thinkingTokens);
        }

        return response;
    }

    /// <summary>
    /// The truncated-tool-call finish_reason override exists for providers that report "stop"/"tool_calls" for output
    /// actually cut by the token limit (upstream issue 4964). A genuine cut means the model generated (very nearly) the
    /// full output budget, so usage reporting completion tokens well below the ceiling disproves truncation — the
    /// incomplete tool-call JSON then comes from malformed generation instead (#12970). When usage or the ceiling is
    /// unavailable the check is inconclusive and the legacy inference stands. A count that is missing, non-numeric or
    /// non-positive is <b>not</b> a disproof: providers that zero-fill usage on the finish chunk and send the real totals
    /// on a trailing <c>choices: []</c> chunk would otherwise disarm the guard on exactly the responses it exists for.
    /// </summary>
    public static TruncationUsageVerdict CorroborateTruncationFromCompletionTokens(double? completionTokens, double? maxOutputTokens)
    {
        if (completionTokens is not { } completed
            || !double.IsFinite(completed)
            || completed <= 0
            || maxOutputTokens is not { } ceiling
            || ceiling <= 0)
        {
            return TruncationUsageVerdict.Unknown;
        }

        return completed >= ceiling * TruncationCompletionTokenRatioThreshold
            ? TruncationUsageVerdict.Corroborated
            : TruncationUsageVerdict.Disproved;
    }

    /// <summary>OpenAI finish reason → Gemini finish reason (case-insensitive; anything unmapped or non-string is unspecified).</summary>
    internal static string MapOpenAIFinishReasonToLlm(string? openAiReason)
    {
        if (openAiReason is null)
        {
            return FinishReason.FINISH_REASON_UNSPECIFIED;
        }

        return openAiReason.ToLowerInvariant() switch
        {
            "stop" => FinishReason.STOP,
            "length" => FinishReason.MAX_TOKENS,
            "max_tokens" => FinishReason.MAX_TOKENS,
            "content_filter" => FinishReason.SAFETY,
            "function_call" => FinishReason.STOP,
            "tool_calls" => FinishReason.STOP,
            _ => FinishReason.FINISH_REASON_UNSPECIFIED,
        };
    }

    /// <summary>
    /// Visible text → parts. Plain text is one part; with tagged thinking enabled the text goes through the stream's
    /// <see cref="TaggedThinkingParser"/> (<paramref name="final"/> flushes it) or, with no stream parser, a one-shot parse.
    /// </summary>
    private static List<Part> ConvertOpenAITextToParts(string text, RequestContext requestContext, bool final)
    {
        // Tagged-thinking streams are out of scope for the trailing-tag filter (S-23): once a stream opens a literal
        // thinking block, the parser below owns its tags.
        if (!requestContext.TaggedThinkingTags && requestContext.TaggedThinkingParser is null)
        {
            return text.Length > 0 ? [new Part { Text = text }] : [];
        }

        if (requestContext.TaggedThinkingParser is { } parser)
        {
            return [.. parser.Parse(text, final)];
        }

        return [.. TaggedThinkingParser.ParseText(text)];
    }

    private static bool HasThoughtPart(IReadOnlyList<Part> parts) => parts.Any(part => part.Thought == true);

    /// <summary>Marks every function call in <paramref name="parts"/> as having arrived unterminated (<c>markToolCallArgumentsIncomplete</c>).</summary>
    private static List<Part> MarkToolCallArgumentsIncomplete(List<Part> parts) =>
    [
        .. parts.Select(part => part.FunctionCall is { } call
            ? part with { FunctionCall = call with { ArgumentsWereIncomplete = true } }
            : part),
    ];

    private static UsageMetadata BuildUsageMetadata(CompletionUsage usage, double thinkingTokens)
    {
        var promptTokens = usage.PromptTokens ?? 0;
        var completionTokens = usage.CompletionTokens ?? 0;
        var totalTokens = usage.TotalTokens ?? 0;

        // Support both formats: prompt_tokens_details.cached_tokens (OpenAI standard) and cached_tokens (some models
        // return it at top level)
        var cachedTokens = usage.CachedTokensInDetails ?? usage.CachedTokensTopLevel ?? 0;
        var hasTokenBreakdown = totalTokens == 0 || promptTokens != 0 || completionTokens != 0;

        return new UsageMetadata
        {
            PromptTokenCount = hasTokenBreakdown ? ToInt(promptTokens) : null,
            CandidatesTokenCount = hasTokenBreakdown ? ToInt(completionTokens) : null,
            TotalTokenCount = ToInt(totalTokens),
            CachedContentTokenCount = ToInt(cachedTokens),
            ThoughtsTokenCount = ToInt(thinkingTokens),
        };
    }

    private static int ToInt(double value) => (int)Math.Clamp(Math.Truncate(value), int.MinValue, int.MaxValue);

    private static string? CreateTime(long? created, RequestContext requestContext) =>
        (created is { } seconds and not 0 ? seconds : requestContext.TimeProvider.GetUtcNow().ToUnixTimeMilliseconds())
            .ToString(CultureInfo.InvariantCulture);

    private static string NewFallbackToolCallId(RequestContext requestContext)
    {
        if (requestContext.ToolCallIdFactory is { } factory)
        {
            return factory();
        }

        const string alphabet = "0123456789abcdefghijklmnopqrstuvwxyz";
        var suffix = string.Create(7, 0, static (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = alphabet[Random.Shared.Next(alphabet.Length)];
            }
        });
        return $"call_{requestContext.TimeProvider.GetUtcNow().ToUnixTimeMilliseconds()}_{suffix}";
    }
}
