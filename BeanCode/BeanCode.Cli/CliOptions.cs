using System.Globalization;
using System.Reflection;
using System.Text.Json;
using BeanCode.Sdk;

namespace BeanCode.Cli;

/// <summary>The exit codes listed by <c>--help</c>.</summary>
public static class CliExitCodes
{
    /// <summary>The answer was written.</summary>
    public const int Completed = 0;

    /// <summary>The request failed (the model or a server could not be reached, an exception).</summary>
    public const int Error = 1;

    /// <summary>The run stopped before the answer: --max-turns, a repeated tool call, a hook or a refusal that asked to stop.</summary>
    public const int Stopped = 2;

    /// <summary>A bad option, no model, no prompt, an unknown workspace.</summary>
    public const int Usage = 64;

    /// <summary>Ctrl+C or SIGTERM.</summary>
    public const int Cancelled = 130;
}

/// <summary>What the command line asked for.</summary>
public sealed record CliOptions
{
    public const string DefaultBaseUrl = "http://localhost:1234/v1";
    public const int DefaultMaxTurns = 100;
    public const int DefaultContextTokens = 128_000;

    /// <summary>The --model value for Apple Intelligence, the on-device model of macOS 26 (macOS build only).</summary>
    public const string AppleIntelligenceModel = "apple-intelligence";

    public static bool IsAppleIntelligence(string? model) => string.Equals(model?.Trim(), AppleIntelligenceModel, StringComparison.OrdinalIgnoreCase);

    public string? Prompt { get; init; }

    /// <summary>The prompt came from <c>--prompt</c>/<c>-p</c>: answer it and exit, as <c>--print</c> does.</summary>
    public bool PromptFromOption { get; init; }

    /// <summary><c>--print</c>: answer the prompt and exit instead of opening the interactive interface.</summary>
    public bool Print { get; init; }

    /// <summary><c>--output-format</c>: <c>text</c> (default), <c>json</c> (one result object) or <c>stream-json</c> (one JSON message per line).</summary>
    public string OutputFormat { get; init; } = "text";

    /// <summary><c>--input-format</c>: <c>text</c> (default) or <c>stream-json</c> (user messages and control requests as JSON lines on stdin; the SDK uses it).</summary>
    public string InputFormat { get; init; } = "text";

    /// <summary><c>--include-partial-messages</c>: with stream-json output, also send the answer as it is written (<c>stream_event</c>).</summary>
    public bool IncludePartialMessages { get; init; }

    public string BaseUrl { get; init; } = DefaultBaseUrl;

    public string? Model { get; init; }

    /// <summary>The API key; never printed.</summary>
    public string? ApiKey { get; init; }

    public string Workspace { get; init; } = string.Empty;

    public PermissionMode Mode { get; init; } = PermissionMode.Default;

    /// <summary>Tools that run without asking (<see cref="AgentClientOptions.AllowedTools"/>).</summary>
    public IReadOnlyList<string> Allow { get; init; } = [];

    /// <summary>Tools the agent is not offered (<see cref="AgentClientOptions.DisallowedTools"/>).</summary>
    public IReadOnlyList<string> Deny { get; init; } = [];

    public bool NonInteractive { get; init; }

    public int MaxTurns { get; init; } = DefaultMaxTurns;

    public int ContextTokens { get; init; } = DefaultContextTokens;

    public bool LoadContextFiles { get; init; }

    public bool NoShell { get; init; }

    /// <summary>Plugin folders for this run only (<c>--plugin-dir</c>, repeatable): a plugin folder or a folder of plugins. Nothing is installed.</summary>
    public IReadOnlyList<string> PluginDirs { get; init; } = [];

    /// <summary>Helper agents for this run only (<c>--agents</c>), by name; they override saved agents of the same name. Null: none.</summary>
    public IReadOnlyDictionary<string, AgentDefinition>? Agents { get; init; }

    public bool Debug { get; init; }

    /// <summary>Where notes, schedules and the session are kept; null: a folder in the temp directory for this run.</summary>
    public string? StateDir { get; init; }

    /// <summary>The id of a saved conversation of this workspace to continue (<c>--resume</c>); null: start a new one.</summary>
    public string? Resume { get; init; }

    /// <summary>Continue the most recent saved conversation of this workspace (<c>--continue</c>).</summary>
    public bool Continue { get; init; }

    /// <summary><c>--resume</c> without an id: list this workspace's saved conversations and ask which one to continue.</summary>
    public bool ResumePicker { get; init; }

    /// <summary>With <c>--resume</c> or <c>--continue</c>: continue under a new session id and leave the saved conversation as it is (<c>--fork-session</c>).</summary>
    public bool ForkSession { get; init; }

    /// <summary>Save nothing for this run (<c>--no-session-persistence</c>).</summary>
    public bool NoSessionPersistence { get; init; }

    public bool ShowHelp { get; init; }

    public bool ShowVersion { get; init; }

    /// <summary>The options without secrets, for --debug.</summary>
    public override string ToString() =>
        $"BaseUrl = {BaseUrl}, Model = {Model}, ApiKey = {(string.IsNullOrEmpty(ApiKey) ? "none" : "[REDACTED]")}, Workspace = {Workspace}, Mode = {Mode}, MaxTurns = {MaxTurns}";
}

/// <summary>The parsed options, or why they could not be parsed.</summary>
public sealed record CliParseResult(CliOptions? Options, string? Error)
{
    public static CliParseResult Ok(CliOptions options) => new(options, null);

    public static CliParseResult Fail(string error) => new(null, error);
}

/// <summary>Parses the arguments, the OPENAI_* environment variables and the BeanCode settings file (<see cref="BeanCodeSettings"/>).</summary>
public static class CliOptionsParser
{
    public const string ApiKeyEnvironmentVariable = BeanCodeSettings.ApiKeyEnvironmentVariable;
    public const string BaseUrlEnvironmentVariable = BeanCodeSettings.BaseUrlEnvironmentVariable;
    public const string ModelEnvironmentVariable = BeanCodeSettings.ModelEnvironmentVariable;

    static readonly HashSet<string> Flags = ["--help", "-h", "--version", "--non-interactive", "--load-context-files", "--no-shell", "--debug", "--continue", "-c", "--fork-session", "--no-session-persistence", "--print", "--include-partial-messages"];

    /// <summary>
    /// Parses the arguments. The base URL, the model and the API key each come from their option, else from their environment variable, else from
    /// the settings file (<see cref="BeanCodeSettings.Resolve"/>).
    /// </summary>
    /// <param name="settingsPath">The settings file; null is <c>~/.beancode/settings.json</c>.</param>
    public static CliParseResult Parse(IReadOnlyList<string> args, Func<string, string?> getEnvironmentVariable, string currentDirectory, string? settingsPath = null)
    {
        string? prompt = null, model = null, apiKey = null, baseUrl = null, stateDir = null, resume = null;
        var workspace = currentDirectory;
        var mode = PermissionMode.Default;
        List<string> allow = [], deny = [], words = [], pluginDirs = [];
        bool help = false, version = false, nonInteractive = false, context = false, noShell = false, debug = false, continueLast = false, fork = false, noPersist = false, pick = false, print = false, partial = false;
        string outputFormat = "text", inputFormat = "text";
        IReadOnlyDictionary<string, AgentDefinition>? agents = null;
        int maxTurns = CliOptions.DefaultMaxTurns, contextTokens = CliOptions.DefaultContextTokens;

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                words.AddRange(args.Skip(i + 1));
                break;
            }
            if (!arg.StartsWith('-') || arg == "-")
            {
                words.Add(arg);
                continue;
            }
            string name = arg, value = "";
            var eq = arg.IndexOf('=');
            var inline = arg.StartsWith("--", StringComparison.Ordinal) && eq > 0;
            if (inline)
            {
                name = arg[..eq];
                value = arg[(eq + 1)..];
            }
            if (Flags.Contains(name))
            {
                if (inline)
                    return CliParseResult.Fail($"{name} takes no value");
                switch (name)
                {
                    case "--help" or "-h": help = true; break;
                    case "--version": version = true; break;
                    case "--non-interactive": nonInteractive = true; break;
                    case "--load-context-files": context = true; break;
                    case "--no-shell": noShell = true; break;
                    case "--debug": debug = true; break;
                    case "--continue" or "-c": continueLast = true; break;
                    case "--fork-session": fork = true; break;
                    case "--no-session-persistence": noPersist = true; break;
                    case "--print": print = true; break;
                    case "--include-partial-messages": partial = true; break;
                }
                continue;
            }
            // --resume with nothing after it (or another option) has no id: it asks which conversation to continue.
            if (!inline && name is "--resume" or "-r" && (i + 1 >= args.Count || args[i + 1].StartsWith('-')))
            {
                pick = true;
                continue;
            }
            if (!inline)
            {
                if (i + 1 >= args.Count)
                    return CliParseResult.Fail($"{name} needs a value");
                value = args[++i];
            }
            string? error = null;
            switch (name)
            {
                case "--prompt" or "-p": prompt = value; break;
                case "--base-url": baseUrl = value; break;
                case "--model" or "-m": model = value; break;
                case "--api-key": apiKey = value; break;
                case "--workspace": workspace = Path.GetFullPath(value, currentDirectory); break;
                case "--state-dir": stateDir = Path.GetFullPath(value, currentDirectory); break;
                case "--resume" or "-r": resume = value; break;
                case "--allow": allow.Add(value); break;
                case "--deny": deny.Add(value); break;
                case "--agents": error = ParseAgents(value, out agents); break;
                case "--plugin-dir": pluginDirs.Add(Path.GetFullPath(value, currentDirectory)); break;
                case "--approval-mode":
                    if (ParseMode(value) is { } parsed)
                        mode = parsed;
                    else
                        error = $"--approval-mode must be default, auto-edit, plan or yolo (got '{value}')";
                    break;
                case "--max-turns": error = ParseInt(name, value, 1, out maxTurns); break;
                case "--output-format":
                    outputFormat = value.Trim().ToLowerInvariant();
                    if (outputFormat is not ("text" or "json" or "stream-json"))
                        error = $"--output-format must be text, json or stream-json (got '{value}')";
                    break;
                case "--input-format":
                    inputFormat = value.Trim().ToLowerInvariant();
                    if (inputFormat is not ("text" or "stream-json"))
                        error = $"--input-format must be text or stream-json (got '{value}')";
                    break;
                case "--context-tokens": error = ParseInt(name, value, 1_000, out contextTokens); break;
                default: error = $"unknown option {name}"; break;
            }
            if (error is not null)
                return CliParseResult.Fail(error);
        }

        var promptFromOption = prompt is not null;
        if (words.Count > 0)
        {
            if (prompt is not null)
                return CliParseResult.Fail("give the prompt either as an argument or with --prompt, not both");
            prompt = string.Join(' ', words);
        }
        if (inputFormat == "stream-json" && outputFormat != "stream-json")
            return CliParseResult.Fail("--input-format stream-json needs --output-format stream-json");
        var resuming = resume is not null || pick || continueLast;
        if ((resume is not null || pick) && continueLast || resume is not null && pick)
            return CliParseResult.Fail("use either --resume or --continue, not both");
        if (fork && !resuming)
            return CliParseResult.Fail("--fork-session needs --resume or --continue");
        if (noPersist && (resuming || fork))
            return CliParseResult.Fail("--no-session-persistence cannot be combined with --resume, --continue or --fork-session");
        if (resume is not null && string.IsNullOrWhiteSpace(resume))
            return CliParseResult.Fail("--resume needs a session id");
        if (help || version)
            return CliParseResult.Ok(new CliOptions { ShowHelp = help, ShowVersion = version });
        var resolved = BeanCodeSettings.Resolve(baseUrl, model, apiKey, getEnvironmentVariable, settingsPath);
        if (resolved.Settings is not { } connection)
            return CliParseResult.Fail(resolved.Error!);
        model = connection.Model;
        apiKey = connection.ApiKey;
        baseUrl = connection.BaseUrl ?? CliOptions.DefaultBaseUrl;
        // Like AgentClient, with no model set the on-device model is used where there is one (Apple Intelligence, macOS build on macOS 26).
        if (string.IsNullOrWhiteSpace(model) && AgentModels.AppleIntelligenceSupported)
            model = CliOptions.AppleIntelligenceModel;
        if (string.IsNullOrWhiteSpace(model))
            return CliParseResult.Fail($"no model: pass --model or set {ModelEnvironmentVariable}, or set model in {settingsPath ?? BeanCodeSettings.DefaultPath}"
                + (AgentModels.AppleIntelligenceSupported ? $" (--model {CliOptions.AppleIntelligenceModel} uses the model on this Mac)" : ""));
        if (CliOptions.IsAppleIntelligence(model))
        {
            if (!AgentModels.AppleIntelligenceSupported)
                return CliParseResult.Fail($"--model {CliOptions.AppleIntelligenceModel} needs the macOS build of BeanCode (dotnet build -p:BeanCodeMacOSBuild=true) on macOS 26 or later");
            baseUrl = "";
            apiKey = null;
        }
        if (CliOptions.IsAppleIntelligence(model))
        {
        }
        else if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return CliParseResult.Fail($"--base-url must be an http or https URL (got '{baseUrl}')");
        else if (string.IsNullOrWhiteSpace(apiKey) && !uri.IsLoopback)
            return CliParseResult.Fail($"an API key is required for {uri.Host}: pass --api-key or set {ApiKeyEnvironmentVariable}");

        return CliParseResult.Ok(new CliOptions
        {
            Prompt = prompt,
            PromptFromOption = promptFromOption,
            Print = print,
            OutputFormat = outputFormat,
            InputFormat = inputFormat,
            IncludePartialMessages = partial,
            BaseUrl = baseUrl,
            Model = model,
            ApiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey,
            Workspace = workspace,
            Mode = mode,
            Allow = allow,
            Deny = deny,
            NonInteractive = nonInteractive,
            MaxTurns = maxTurns,
            ContextTokens = contextTokens,
            LoadContextFiles = context,
            NoShell = noShell,
            Agents = agents,
            PluginDirs = pluginDirs,
            Debug = debug,
            StateDir = stateDir,
            Resume = resume,
            Continue = continueLast,
            ResumePicker = pick,
            ForkSession = fork,
            NoSessionPersistence = noPersist,
        });
    }

    /// <summary>The permission mode for an --approval-mode value (the names the command line used before are kept).</summary>
    public static PermissionMode? ParseMode(string value) => value.Trim().ToLowerInvariant() switch
    {
        "default" => PermissionMode.Default,
        "auto-edit" or "accept-edits" or "acceptedits" => PermissionMode.AcceptEdits,
        "plan" => PermissionMode.Plan,
        "yolo" or "bypass" or "bypasspermissions" => PermissionMode.BypassPermissions,
        _ => null,
    };

    /// <summary>
    /// Reads the <c>--agents</c> value: a JSON object from an agent name to <c>{"description", "prompt", "tools"?, "model"?}</c>, where tools is an array of tool names
    /// (or one text with names separated by "|"). Null on success, else what is wrong.
    /// </summary>
    static string? ParseAgents(string json, out IReadOnlyDictionary<string, AgentDefinition>? agents)
    {
        agents = null;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return "--agents must be a JSON object from agent names to {\"description\", \"prompt\"}";
            var result = new Dictionary<string, AgentDefinition>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in document.RootElement.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object)
                    return $"--agents: '{entry.Name}' must be an object with a description and a prompt";
                string? Text(string key) => entry.Value.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                var description = Text("description");
                var prompt = Text("prompt");
                if (string.IsNullOrWhiteSpace(description) || string.IsNullOrWhiteSpace(prompt))
                    return $"--agents: '{entry.Name}' needs a description and a prompt";
                IReadOnlyList<string>? tools = null;
                if (entry.Value.TryGetProperty("tools", out var list))
                {
                    if (list.ValueKind == JsonValueKind.Array && list.EnumerateArray().All(t => t.ValueKind == JsonValueKind.String))
                        tools = [.. list.EnumerateArray().Select(t => t.GetString()!.Trim()).Where(t => t.Length > 0)];
                    else if (list.ValueKind == JsonValueKind.String)
                        tools = [.. list.GetString()!.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];
                    else if (list.ValueKind != JsonValueKind.Null)
                        return $"--agents: tools of '{entry.Name}' must be an array of tool names";
                }
                var model = Text("model");
                var omit = entry.Value.TryGetProperty("omitBeancodeMd", out var o) && o.ValueKind == JsonValueKind.True;
                result[entry.Name.Trim()] = new AgentDefinition(description, prompt, tools, string.IsNullOrWhiteSpace(model) ? null : model.Trim(), omit);
            }
            agents = result;
            return null;
        }
        catch (JsonException ex)
        {
            return "--agents is not valid JSON: " + ex.Message;
        }
    }

    static string? ParseInt(string name, string value, int min, out int result) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result) && result >= min
            ? null
            : $"{name} must be a whole number of at least {min} (got '{value}')";

    public static string HelpText() => $"""
        BeanCode {Version()} - a coding agent for the terminal over an OpenAI-compatible chat completions API, built on BeanCode.Sdk.

        Usage:
          beancode [options]                              open the interactive interface
          beancode [options] <prompt>                     open it and send <prompt> first
          beancode [options] --print <prompt>             answer <prompt> and exit (also --prompt <text>, -p <text>)
          beancode plugin <command>                       add marketplaces, install and manage plugins (beancode plugin --help)
          echo <prompt> | beancode [options]              answer and exit (nobody can be asked: tools that need approval are declined)

        Connection (each value comes from its option, else its environment variable, else the settings file):
          --base-url <url>          API base URL (env {BaseUrlEnvironmentVariable}, default {CliOptions.DefaultBaseUrl})
          --model <id>, -m <id>     model id (env {ModelEnvironmentVariable}; required). In the macOS build, {CliOptions.AppleIntelligenceModel} uses
                                    Apple Intelligence on this Mac: no server and no key (a ~4K-token window).
          --api-key <key>           API key (env {ApiKeyEnvironmentVariable}). Required unless the server is on this machine.
                                    The key is never printed.
          Settings file: ~/.beancode/{BeanCodeSettings.FileName} (or $BEANCODE_CONFIG_DIR/{BeanCodeSettings.FileName}), shared with the apps that use BeanCode.
                                    JSON with the fields provider, baseUrl, model and apiKey. It gives baseUrl and model only
                                    when provider is "{BeanCodeSettings.OpenAICompatibleProvider}"; apiKey is optional for a server on this machine. The file's apiKey is
                                    used only for the file's own baseUrl: with another --base-url, give that server's key with --api-key.

        Session:
          --workspace <dir>         the folder the file tools and the shell work in (default: the current directory)
          --approval-mode <mode>    default | auto-edit | plan | yolo (default: default)
          --allow <tool>            a tool that runs without asking, repeatable: Write, Edit, run_shell_command, mcp__SERVER__*
          --deny <tool>             a tool the agent is not offered, repeatable (same names)
          --non-interactive         never ask: a tool that needs approval is declined (also when stdin is not a terminal)
          --max-turns <n>           tool rounds per prompt (default {CliOptions.DefaultMaxTurns})
          --context-tokens <n>      the model's context window, for keeping the history inside it (default {CliOptions.DefaultContextTokens})
          --load-context-files      read the project's BEANCODE.md files even when the folder is not trusted (a trusted folder's are always read)
          --no-shell                do not offer run_shell_command
          --agents <json>           helper agents for this run only: a JSON object from each agent's name to an object with
                                    description, prompt and, optionally, tools (an array of tool names) and model;
                                    they override saved agents of the same name
          --plugin-dir <dir>        load the plugin in <dir> (or each plugin folder in it) for this run only, repeatable
          --continue, -c            continue the most recent conversation of this workspace (saved in ~/.beancode/projects)
          --resume <id>, -r <id>    continue the saved conversation with this id (the file name without .jsonl)
          --resume, -r              with no id (put it last or before another option): list this workspace's conversations and pick one by number
          --fork-session            with --resume or --continue: keep going under a new id and leave the saved conversation as it is
          --no-session-persistence  save nothing for this run
          --state-dir <dir>        where notes, schedules and the session are kept (default: a new folder in the temp directory)

        Other:
          --print                   answer the prompt and exit; never open the interactive interface
          --output-format <f>       text (default) | json (one result object) | stream-json (one JSON message per line)
          --input-format <f>        text (default) | stream-json: read user messages and control requests as JSON lines on
                                    stdin and keep the conversation open until stdin closes (used by the npm SDK)
          --include-partial-messages  with stream-json output, also stream the answer as it is written
          --debug                   print the tools offered, model calls, token usage and the options (without the key) to stderr
          --help, -h                this text
          --version

        Output: the answer goes to stdout; tool calls, results, model switches and errors go to stderr.

        Exit codes:
          0    completed
          1    error (the model or a server failed)
          2    stopped before the answer (--max-turns, a repeated call, a refusal that asked to stop)
          64   usage error (bad option, no model, no prompt, unknown workspace)
          130  cancelled (Ctrl+C; a second Ctrl+C stops at once)
        """;

    public static string Version() =>
        typeof(CliOptionsParser).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
}
