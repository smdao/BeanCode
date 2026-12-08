using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeanCode.Sdk;

namespace BeanCode.Cli;

/// <summary>
/// The JSON shape of each message on the stream-json protocol (one object per line). It follows the Claude Agent SDK's messages:
/// <c>system</c> (init and other subtypes), <c>assistant</c>, <c>user</c> (tool results), <c>stream_event</c>, <c>tool_progress</c> and <c>result</c>.
/// The full protocol is described in BeanCode.Distribution/protocol/stream-json.md.
/// </summary>
internal static class StreamJsonMessages
{
    public static string ModeName(PermissionMode mode) => mode switch
    {
        PermissionMode.AcceptEdits => "acceptEdits",
        PermissionMode.Plan => "plan",
        PermissionMode.BypassPermissions => "bypassPermissions",
        _ => "default",
    };

    public static PermissionMode? ParseMode(string? name) => name switch
    {
        "default" => PermissionMode.Default,
        "acceptEdits" => PermissionMode.AcceptEdits,
        "plan" => PermissionMode.Plan,
        "bypassPermissions" => PermissionMode.BypassPermissions,
        _ => null,
    };

    /// <summary>The JSON object for <paramref name="message"/>, or null for a message the protocol does not carry.</summary>
    public static JsonObject? ToJson(AgentMessage message, string sessionId)
    {
        switch (message)
        {
            case SystemInitMessage init:
                return new JsonObject
                {
                    ["type"] = "system",
                    ["subtype"] = "init",
                    ["session_id"] = init.SessionId,
                    ["model"] = init.Model,
                    ["cwd"] = init.Cwd,
                    ["permission_mode"] = ModeName(init.PermissionMode),
                    ["tools"] = Array(init.Tools),
                    ["slash_commands"] = Array(init.SlashCommands ?? []),
                    ["skills"] = Array(init.Skills),
                    // The plugins that are on, like Claude Code's: name, folder, id (NAME@MARKETPLACE, or NAME@inline for --plugin-dir) and version.
                    ["plugins"] = new JsonArray([.. init.Plugins.Select(p =>
                    {
                        var plugin = new JsonObject { ["name"] = p.Name, ["path"] = p.Path, ["source"] = p.Source };
                        if (p.Version is { } version)
                            plugin["version"] = version;
                        return (JsonNode)plugin;
                    })]),
                    ["mcp_servers"] = new JsonArray([.. init.McpServers.Select(s => (JsonNode)new JsonObject
                    {
                        ["name"] = s.Name,
                        ["status"] = s.Connected ? "connected" : "failed",
                        ["tool_count"] = s.ToolCount,
                        ["error"] = s.Error,
                    })]),
                };
            case AssistantMessage assistant:
                return new JsonObject
                {
                    ["type"] = "assistant",
                    ["session_id"] = sessionId,
                    ["message"] = new JsonObject
                    {
                        ["role"] = "assistant",
                        ["model"] = assistant.Model,
                        ["content"] = new JsonArray([.. assistant.Content.Select(Block).OfType<JsonNode>()]),
                    },
                };
            case UserMessage user:
                return new JsonObject
                {
                    ["type"] = "user",
                    ["session_id"] = sessionId,
                    ["message"] = new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = new JsonArray([.. user.Content.Select(Block).OfType<JsonNode>()]),
                    },
                };
            case StreamEvent stream:
                return new JsonObject
                {
                    ["type"] = "stream_event",
                    ["session_id"] = sessionId,
                    ["event"] = new JsonObject
                    {
                        ["type"] = "content_block_delta",
                        ["delta"] = stream.IsThinking
                            ? new JsonObject { ["type"] = "thinking_delta", ["thinking"] = stream.Text }
                            : new JsonObject { ["type"] = "text_delta", ["text"] = stream.Text },
                    },
                };
            case ToolProgressMessage progress:
                return new JsonObject
                {
                    ["type"] = "tool_progress",
                    ["session_id"] = sessionId,
                    ["tool_use_id"] = progress.ToolUseId,
                    ["tool_name"] = progress.ToolName,
                    ["message"] = progress.Message,
                    ["waiting_for_user"] = progress.WaitingForUser,
                    ["elapsed_time_seconds"] = progress.ElapsedSeconds,
                };
            case PlanMessage plan:
                return System(sessionId, "plan", new JsonObject
                {
                    ["steps"] = new JsonArray([.. plan.Steps.Select(s => (JsonNode)new JsonObject
                    {
                        ["id"] = s.Id,
                        ["text"] = s.Text,
                        ["status"] = s.Status switch { PlanStatus.Done => "completed", PlanStatus.InProgress => "in_progress", _ => "pending" },
                    })]),
                });
            case ContextCompactedMessage compacted:
                return System(sessionId, "compact_boundary", new JsonObject
                {
                    ["compact_metadata"] = new JsonObject { ["pre_tokens"] = compacted.TokensBefore, ["post_tokens"] = compacted.TokensAfter },
                });
            case ModelSwitchedMessage switched:
                return System(sessionId, "model_switched", new JsonObject
                {
                    ["from"] = switched.From.Model,
                    ["to"] = switched.To.Model,
                    ["reason"] = switched.Reason,
                });
            case CommandMessage command:
                return System(sessionId, "command", new JsonObject { ["name"] = command.Name, ["output"] = command.Output });
            case AnswerResetMessage:
                return System(sessionId, "answer_reset", []);
            case ResultMessage result:
                return Result(result);
            default:
                return null; // model_call, tools: internal detail
        }
    }

    static JsonObject System(string sessionId, string subtype, JsonObject extra)
    {
        var o = new JsonObject { ["type"] = "system", ["subtype"] = subtype, ["session_id"] = sessionId };
        foreach (var (key, value) in extra.ToList())
        {
            extra.Remove(key);
            o[key] = value;
        }
        return o;
    }

    static JsonObject? Block(ContentBlock block) => block switch
    {
        TextBlock text => new JsonObject { ["type"] = "text", ["text"] = text.Text },
        ThinkingBlock thinking => new JsonObject { ["type"] = "thinking", ["thinking"] = thinking.Thinking },
        ToolUseBlock use => new JsonObject
        {
            ["type"] = "tool_use",
            ["id"] = use.Id,
            ["name"] = use.Name,
            ["input"] = use.Input.DeepClone(),
            ["description"] = use.Description,
        },
        ToolResultBlock result => new JsonObject
        {
            ["type"] = "tool_result",
            ["tool_use_id"] = result.ToolUseId,
            ["content"] = result.Content,
            ["is_error"] = result.IsError,
            ["tool_name"] = result.ToolName,
            ["error"] = result.Error,
            ["declined"] = result.Declined,
            ["duration_ms"] = (long)result.Duration.TotalMilliseconds,
        },
        _ => null,
    };

    public static JsonObject Result(ResultMessage result) => new()
    {
        ["type"] = "result",
        ["subtype"] = result.Subtype,
        ["is_error"] = result.IsError,
        ["result"] = result.Result,
        ["session_id"] = result.SessionId,
        ["num_turns"] = result.NumTurns,
        ["duration_ms"] = (long)result.Duration.TotalMilliseconds,
        ["total_cost_usd"] = result.TotalCostUsd,
        ["usage"] = result.Usage is { } u ? new JsonObject { ["input_tokens"] = u.InputTokens, ["output_tokens"] = u.OutputTokens } : null,
        ["stop_reason"] = result.StopReason,
        ["tool_calls"] = result.ToolCalls,
        ["errors"] = Array(result.Errors),
        ["permission_denials"] = new JsonArray([.. result.PermissionDenials.Select(d => (JsonNode)new JsonObject
        {
            ["tool_name"] = d.ToolName,
            ["tool_use_id"] = d.ToolUseId,
            ["tool_input"] = d.ToolInput.DeepClone(),
        })]),
    };

    static JsonArray Array(IEnumerable<string> items) => new([.. items.Select(i => (JsonNode)JsonValue.Create(i))]);
}

/// <summary>
/// A conversation driven over stdin/stdout with JSON lines, the way the Claude Agent SDK drives Claude Code. Stdin carries <c>user</c> messages
/// (each starts a query; they queue while one runs), <c>control_request</c>s (<c>interrupt</c>, <c>set_permission_mode</c>) and the
/// <c>control_response</c>s to the CLI's own requests (<c>can_use_tool</c>, <c>ask_user</c>). Stdout carries every message as one line.
/// The session ends when stdin closes and the last query has finished.
/// </summary>
internal sealed class StreamJsonSession(TextReader stdin, TextWriter stdout)
{
    readonly object _write = new();
    readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject?>> _pending = new();
    readonly System.Threading.Channels.Channel<string> _prompts = System.Threading.Channels.Channel.CreateUnbounded<string>();
    CancellationTokenSource? _current;
    AgentClient? _agent;
    int _nextRequest;

    public void Write(JsonObject message)
    {
        var line = message.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        lock (_write)
        {
            stdout.Write(line);
            stdout.Write('\n');
            stdout.Flush();
        }
    }

    /// <summary>The permission callback: asks the SDK with a <c>can_use_tool</c> control request and waits for its answer.</summary>
    public async Task<PermissionResult> CanUseToolAsync(string tool, JsonObject input, ToolPermissionContext context, CancellationToken ct)
    {
        var response = await RequestAsync(new JsonObject
        {
            ["subtype"] = "can_use_tool",
            ["tool_name"] = tool,
            ["input"] = input.DeepClone(),
            ["tool_use_id"] = context.ToolUseId,
            ["title"] = context.Title,
            ["detail"] = context.Detail,
            ["reason"] = context.Reason,
        }, ct).ConfigureAwait(false);
        if (response?["behavior"]?.GetValue<string>() == "allow")
            return new PermissionResultAllow(response["updatedInput"] as JsonObject is { } updated ? (JsonObject)updated.DeepClone() : null,
                response["alwaysAllow"]?.GetValue<bool>() == true);
        return new PermissionResultDeny(response?["message"]?.GetValue<string>() ?? "", response?["interrupt"]?.GetValue<bool>() == true);
    }

    /// <summary>AskUserQuestion: an <c>ask_user</c> control request; a null answer declines.</summary>
    public async Task<string?> AskUserAsync(string question, IReadOnlyList<string>? choices, CancellationToken ct)
    {
        var response = await RequestAsync(new JsonObject
        {
            ["subtype"] = "ask_user",
            ["question"] = question,
            ["choices"] = choices is null ? null : new JsonArray([.. choices.Select(c => (JsonNode)JsonValue.Create(c))]),
        }, ct).ConfigureAwait(false);
        return response?["answer"] is JsonValue v && v.TryGetValue<string>(out var answer) ? answer : null;
    }

    async Task<JsonObject?> RequestAsync(JsonObject request, CancellationToken ct)
    {
        var id = "req_" + Interlocked.Increment(ref _nextRequest).ToString(CultureInfo.InvariantCulture);
        var tcs = new TaskCompletionSource<JsonObject?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        Write(new JsonObject { ["type"] = "control_request", ["request_id"] = id, ["request"] = request });
        using (ct.Register(() => tcs.TrySetResult(null)))
            return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>Runs until stdin closes and the queued prompts are answered; <paramref name="firstPrompt"/> (from the arguments) goes first.</summary>
    public async Task<int> RunAsync(AgentClient agent, string? firstPrompt, CancellationToken cancellationToken)
    {
        _agent = agent;
        if (!string.IsNullOrWhiteSpace(firstPrompt))
            _prompts.Writer.TryWrite(firstPrompt);
        var reader = Task.Run(() => ReadLoopAsync(cancellationToken), CancellationToken.None);
        var failed = false;
        await foreach (var prompt in _prompts.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _current = cts;
            await foreach (var message in agent.QueryAsync(prompt, cancellationToken: cts.Token).ConfigureAwait(false))
            {
                if (StreamJsonMessages.ToJson(message, agent.SessionId) is { } json)
                    Write(json);
                if (message is ResultMessage { IsError: true } result && result.Subtype != ResultSubtype.Interrupted)
                    failed = true;
            }
            _current = null;
        }
        await reader.ConfigureAwait(false);
        return failed ? CliExitCodes.Error : CliExitCodes.Completed;
    }

    async Task ReadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (await stdin.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (line.Trim().Length == 0)
                    continue;
                JsonObject? message;
                try
                {
                    message = JsonNode.Parse(line) as JsonObject;
                }
                catch (JsonException e)
                {
                    WriteError("invalid JSON on stdin: " + e.Message);
                    continue;
                }
                if (message is not null)
                    Handle(message);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _prompts.Writer.TryComplete();
            // Nobody is left to answer: decline what is still waiting.
            foreach (var pending in _pending.Values)
                pending.TrySetResult(null);
        }
    }

    void Handle(JsonObject message)
    {
        switch (message["type"]?.GetValue<string>())
        {
            case "user":
                if (Text(message["message"]?["content"]) is { Length: > 0 } text)
                    _prompts.Writer.TryWrite(text);
                break;
            case "control_response":
                {
                    var response = message["response"] as JsonObject;
                    var id = response?["request_id"]?.GetValue<string>();
                    if (id is not null && _pending.TryRemove(id, out var tcs))
                        tcs.TrySetResult(response?["subtype"]?.GetValue<string>() == "error" ? null : response?["response"] as JsonObject);
                    break;
                }
            case "control_request":
                {
                    var id = message["request_id"]?.GetValue<string>() ?? "";
                    var request = message["request"] as JsonObject;
                    switch (request?["subtype"]?.GetValue<string>())
                    {
                        case "interrupt":
                            _current?.Cancel();
                            Respond(id, null);
                            break;
                        case "set_permission_mode" when StreamJsonMessages.ParseMode(request["mode"]?.GetValue<string>()) is { } mode && _agent is not null:
                            _agent.PermissionMode = mode;
                            Respond(id, null);
                            break;
                        default:
                            Write(new JsonObject
                            {
                                ["type"] = "control_response",
                                ["response"] = new JsonObject { ["subtype"] = "error", ["request_id"] = id, ["error"] = "unsupported control request" },
                            });
                            break;
                    }
                    break;
                }
            default:
                WriteError("unknown message type on stdin");
                break;
        }
    }

    void Respond(string id, JsonObject? response) => Write(new JsonObject
    {
        ["type"] = "control_response",
        ["response"] = new JsonObject { ["subtype"] = "success", ["request_id"] = id, ["response"] = response ?? [] },
    });

    void WriteError(string error) => Write(new JsonObject { ["type"] = "system", ["subtype"] = "error", ["error"] = error });

    /// <summary>A user message's content: a string, or an array of <c>{"type":"text","text":...}</c> blocks.</summary>
    static string? Text(JsonNode? content) => content switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonArray blocks => string.Join("\n", blocks.OfType<JsonObject>().Where(b => b["type"]?.GetValue<string>() == "text").Select(b => b["text"]?.GetValue<string>() ?? "")),
        _ => null,
    };
}
