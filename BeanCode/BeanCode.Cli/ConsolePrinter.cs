using BeanCode.Sdk;

namespace BeanCode.Cli;

/// <summary>
/// Prints the query's message stream: the answer to stdout, everything else (tool calls and results, model switches, with --debug the
/// model calls, tools offered and token usage) to stderr. Model and tool text is sanitized first, so it cannot redraw the terminal.
/// </summary>
internal sealed class ConsolePrinter(TextWriter stdout, TextWriter stderr, bool debug)
{
    bool _answerOpen;

    public void Print(AgentMessage message)
    {
        switch (message)
        {
            case AssistantMessage assistant:
                foreach (var block in assistant.Content)
                {
                    switch (block)
                    {
                        case TextBlock text when text.Text.Length > 0:
                            stdout.Write(ConsoleText.Sanitize(text.Text));
                            stdout.Flush();
                            _answerOpen = !text.Text.EndsWith('\n');
                            break;
                        case ThinkingBlock thinking when debug:
                            Err("[thinking] " + ConsoleText.TraceLine(thinking.Thinking, 300));
                            break;
                        case ToolUseBlock use:
                            Err($"> {use.Name} {ConsoleText.TraceLine(use.Input.ToJsonString(), 200)}");
                            break;
                    }
                }
                break;
            case UserMessage user:
                foreach (var result in user.Content.OfType<ToolResultBlock>())
                    Err(result.Declined ? "< declined"
                        : result.IsError ? "< error: " + ConsoleText.TraceLine(result.Error ?? result.Content, 300)
                        : debug ? "< ok: " + ConsoleText.TraceLine(result.Content, 200) : "< ok");
                break;
            case ModelSwitchedMessage switched:
                Err($"[model] {switched.From.Model} could not answer ({ConsoleText.TraceLine(switched.Reason, 200)}); using {switched.To.Model}.");
                break;
            case ModelCallMessage call when debug:
                Err($"[model call {call.Turn + 1}]");
                break;
            case ToolsMessage tools when debug:
                Err($"[tools{(tools.Lazy ? ", lazy" : "")}] {string.Join(", ", tools.Tools)}");
                break;
            case ContextCompactedMessage compacted when debug:
                Err($"[context] {compacted.TokensBefore:N0} -> {compacted.TokensAfter:N0} tokens");
                break;
            // A slash command's answer (/memory, /help…): it is what the person asked to see.
            case CommandMessage command when command.Output.Length > 0:
                Finish();
                stdout.WriteLine(ConsoleText.Sanitize(command.Output));
                stdout.Flush();
                break;
            case ResultMessage result:
                Finish();
                if (debug && result.Usage is { } usage)
                    Err($"[usage] input {usage.InputTokens?.ToString() ?? "?"} · output {usage.OutputTokens?.ToString() ?? "?"} · {result.NumTurns} model call(s) · {result.ToolCalls} tool call(s)");
                break;
        }
    }

    /// <summary>Ends the answer with a newline, so the shell prompt starts on its own line.</summary>
    public void Finish()
    {
        if (_answerOpen)
        {
            stdout.WriteLine();
            stdout.Flush();
            _answerOpen = false;
        }
    }

    void Err(string line)
    {
        Finish();
        stderr.WriteLine(line);
        stderr.Flush();
    }
}
