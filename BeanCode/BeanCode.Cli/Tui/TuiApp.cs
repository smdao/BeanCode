using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using BeanCode.Sdk;

namespace BeanCode.Cli.Tui;

/// <summary>What the interactive interface needs besides the agent.</summary>
internal sealed record TuiOptions
{
    public required string Workspace { get; init; }
    public required string Model { get; init; }
    public string BaseUrl { get; init; } = "";
    public string? InitialPrompt { get; init; }
    public bool OpenResumePicker { get; init; }
    public bool BypassInCycle { get; init; }
    /// <summary>Where typed prompts are kept between runs; null keeps them for this run only.</summary>
    public string? HistoryPath { get; init; }
    public string Version { get; init; } = "";
    /// <summary>Where trusted folders are saved; null trusts every folder without asking (tests, scripted runs).</summary>
    public string? TrustStorePath { get; init; }
    /// <summary>Where the model runs, for the header: "Apple Intelligence", "localhost:1234"...</summary>
    public string Provider { get; init; } = "";
}

/// <summary>Builds the agent with the interface's permission and question callbacks.</summary>
internal delegate AgentClient AgentFactory(CanUseToolCallback canUseTool, Func<string, IReadOnlyList<string>?, CancellationToken, Task<string?>> askUser);

/// <summary>
/// The interactive command line, laid out like Claude Code: a welcome box, the transcript (your prompts, the answer as markdown, tool calls
/// with their results), a spinner while the agent works, and a rounded input box with a status line, slash-command and @file menus, bash
/// mode (!), memory mode (#), permission dialogs and the same keys (Esc to interrupt, Shift+Tab for the permission mode, Ctrl+O for details).
/// Everything that changes the screen runs on one loop; the agent, the keyboard and the timer post events to it.
/// </summary>
internal sealed class TuiApp
{
    enum InputMode { Prompt, Bash, Memory }

    sealed record KeyEvent(Key Key);
    sealed record MessageEvent(AgentMessage Message);
    sealed record QueryDone(Exception? Error);
    sealed record TickEvent;
    sealed record HelperEvent(HelperInfo Info);
    sealed record NotificationEvent;
    sealed record SessionEvent(LinkedSessionInfo Info);
    sealed record ResizeEvent;
    sealed record DialogEvent(Dialog Dialog);
    sealed record BashDone(string Command, string Output, int? ExitCode, bool Cancelled);

    sealed class RunningTool(string id, string name, JsonObject input)
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public JsonObject Input { get; } = input;
        public string? Progress { get; set; }
    }

    sealed record Suggestion(string Insert, string Label, string Description, bool RunsAlone);

    static readonly string[] SpinnerFrames = ["·", "✢", "✳", "∗", "✻", "✽", "✻", "∗", "✳", "✢"];
    static readonly string[] Verbs =
    [
        "Brewing", "Roasting", "Grinding", "Percolating", "Steeping", "Simmering", "Pondering", "Mulling", "Tinkering", "Crafting", "Computing",
        "Sprouting", "Distilling", "Noodling", "Churning", "Musing", "Whisking", "Frothing", "Germinating", "Cogitating",
    ];
    static readonly string[] Placeholders =
    [
        "Try \"how does <filepath> work?\"", "Try \"fix lint errors\"", "Try \"write a test for <filepath>\"", "Try \"refactor <filepath>\"",
        "Try \"explain this codebase\"", "Try \"add error handling to <function>\"",
    ];

    readonly ITerminal _terminal;
    readonly Screen _screen;
    readonly TuiOptions _options;
    readonly AgentFactory _factory;
    readonly Channel<object> _events = Channel.CreateUnbounded<object>(new UnboundedChannelOptions { SingleReader = true });
    readonly ToolView _tools;
    readonly FileIndex _files;
    readonly PromptEditor _editor;
    readonly Random _random = new();
    readonly string _placeholder;
    AgentClient _agent = null!;

    InputMode _mode = InputMode.Prompt;
    bool _running;
    CancellationTokenSource? _queryCts;
    Task? _queryTask;
    CancellationTokenSource? _bashCts;
    Stopwatch _clock = new();
    long _streamChars;
    string _verb = "Brewing";
    int _tick;
    readonly StringBuilder _stream = new();
    readonly StringBuilder _thinking = new();
    readonly List<RunningTool> _runningTools = [];
    readonly HelperBlocks _helpers = new();
    readonly SessionBlocks _sessionBlocks = new();
    readonly Dictionary<string, JsonObject> _inputs = [];
    readonly List<Dialog> _dialogs = [];
    readonly List<string> _queue = [];
    readonly Dictionary<string, string> _pastes = [];
    IReadOnlyList<PlanStep> _plan = [];
    bool _verbose, _showShortcuts, _showTodos = true;
    DateTime _ctrlCUntil, _escUntil;
    List<Suggestion> _suggestions = [];
    int _selected;
    string? _dismissedFor;
    PermissionMode? _modeAfterPlan;
    string? _bashContext;
    long _inputTokens, _outputTokens;
    double _cost;
    TimeSpan _apiTime;
    bool _exit;
    bool _stoppedByUser;

    public TuiApp(ITerminal terminal, TuiOptions options, AgentFactory factory)
    {
        _terminal = terminal;
        _screen = new Screen(terminal);
        _options = options;
        _factory = factory;
        _tools = new ToolView(options.Workspace);
        _files = new FileIndex(options.Workspace);
        _editor = new PromptEditor(LoadHistory());
        _placeholder = Placeholders[_random.Next(Placeholders.Length)];
    }

    int Width => _screen.Width - 1;

    void Post(object e) => _events.Writer.TryWrite(e);

    // ---------------------------------------------------------------- lifecycle

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        _terminal.KeyPressed += key => Post(new KeyEvent(key));
        _terminal.Resized += () => Post(new ResizeEvent());
        _terminal.Start();

        // Step 1: nothing in an untrusted folder is read until the user says they trust it.
        if (!await AskTrustAsync().ConfigureAwait(false))
        {
            _screen.SetLive([]);
            _screen.Close();
            _terminal.Dispose();
            return CliExitCodes.Completed;
        }

        await using var agent = _factory(AskPermissionAsync, AskUserAsync);
        _agent = agent;
        agent.HelperChanged += info => Post(new HelperEvent(info));
        agent.NotificationsReady += () => Post(new NotificationEvent());
        // The linked sessions of this conversation: the model starts them with StartSession, /sessions lists them, and each has a block above the input.
        await using var sessions = new SessionManager(agent);
        sessions.Changed += info => Post(new SessionEvent(info));
        await sessions.RecoverAsync().ConfigureAwait(false);
        using var timer = new Timer(_ => Post(new TickEvent()), null, 80, 80);
        using var stop = cancellationToken.Register(() => Post(new KeyEvent(new Key(KeyKind.CtrlD))));
        try
        {
            _files.Warm();
            _screen.Print(Welcome());
            if (_agent.MessageCount > 0)
                PrintTranscript();
            Render();

            if (_options.OpenResumePicker)
                OpenResumePicker();
            else if (!string.IsNullOrWhiteSpace(_options.InitialPrompt))
                Submit(_options.InitialPrompt!);
            Render();

            while (!_exit && await _events.Reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                var dirty = false;
                while (_events.Reader.TryRead(out var e))
                    dirty |= Handle(e);
                if (dirty && !_exit)
                    Render();
            }
        }
        finally
        {
            _queryCts?.Cancel();
            _bashCts?.Cancel();
            foreach (var dialog in _dialogs)
                dialog.Cancel();
            // Let a stopped query wind down before the agent (and its memory) is disposed.
            if (_queryTask is { IsCompleted: false } running)
                await Task.WhenAny(running, Task.Delay(3000)).ConfigureAwait(false);
            _screen.SetLive([]);
            var goodbye = new List<string>();
            if (_agent.MessageCount > 0)
                goodbye.AddRange(["", Ansi.Dim("Resume this session with:"), Ansi.Dim("beancode --resume " + _agent.SessionId)]);
            _screen.Close(goodbye);
            _terminal.Dispose();
            SaveHistory();
        }
        return CliExitCodes.Completed;
    }

    /// <summary>The "Accessing workspace" question; true when the folder is (or now is) trusted.</summary>
    async Task<bool> AskTrustAsync()
    {
        if (_options.TrustStorePath is not { } path)
            return true;
        var store = new TrustStore(path);
        if (store.IsTrusted(_options.Workspace))
            return true;
        var dialog = new TrustDialog(_options.Workspace, TrustStore.IsSessionOnly(_options.Workspace));
        void Draw()
        {
            _screen.SetLive(["", .. dialog.Render(Width)]);
            _screen.Render();
        }
        Draw();
        while (!dialog.Done && await _events.Reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
        {
            while (_events.Reader.TryRead(out var e))
            {
                if (e is KeyEvent k)
                {
                    _terminal.Reassert();
                    if (k.Key.Kind == KeyKind.CtrlC)
                        dialog.Cancel();
                    else
                        dialog.Handle(k.Key);
                }
            }
            Draw();
        }
        var trusted = await dialog.Answer.ConfigureAwait(false);
        if (trusted)
            store.Trust(_options.Workspace);
        _screen.SetLive([]);
        _screen.Render();
        return trusted;
    }

    bool Handle(object e)
    {
        switch (e)
        {
            case KeyEvent k:
                _terminal.Reassert();
                OnKey(k.Key);
                return true;
            case MessageEvent m:
                OnMessage(m.Message);
                return true;
            case QueryDone d:
                OnQueryDone(d.Error);
                return true;
            case HelperEvent h:
                // A helper that finished leaves the live area and stays in the history as one or two lines.
                if (_helpers.Update(h.Info))
                    PrintBlock(HelperBlocks.FinishedLines(h.Info, _verbose, Width));
                return true;
            case NotificationEvent:
                StartNotificationTurn();
                return true;
            case SessionEvent session:
                // A session that ended its turn leaves the live area and stays in the history as one or two lines.
                if (_sessionBlocks.Update(session.Info))
                    PrintBlock(SessionBlocks.FinishedLines(session.Info, Width));
                return true;
            case DialogEvent d:
                _dialogs.Add(d.Dialog);
                return true;
            case BashDone b:
                OnBashDone(b);
                return true;
            case ResizeEvent:
                return true;
            case TickEvent:
                _tick++;
                _dialogs.RemoveAll(d => d.Done);
                // Animate only while something moves; an idle prompt stays still.
                var expired = (_ctrlCUntil != default && DateTime.UtcNow > _ctrlCUntil) || (_escUntil != default && DateTime.UtcNow > _escUntil);
                if (expired)
                {
                    if (DateTime.UtcNow > _ctrlCUntil)
                        _ctrlCUntil = default;
                    if (DateTime.UtcNow > _escUntil)
                        _escUntil = default;
                }
                if (_running && _tick % 8 == 0)
                    _terminal.Reassert();
                return _running || _bashCts is not null || expired;
        }
        return false;
    }

    // ---------------------------------------------------------------- input

    void OnKey(Key key)
    {
        _dialogs.RemoveAll(d => d.Done);
        if (_dialogs.Count > 0)
        {
            if (key.Kind == KeyKind.CtrlC)
                _dialogs[0].Cancel();
            else if (key.Kind == KeyKind.ShiftTab)
                CycleMode();
            else
                _dialogs[0].Handle(key);
            _dialogs.RemoveAll(d => d.Done);
            return;
        }

        if (key.Kind != KeyKind.CtrlC)
            _ctrlCUntil = default;
        if (key.Kind != KeyKind.Escape)
            _escUntil = default;

        switch (key.Kind)
        {
            case KeyKind.Char:
                if (_editor.Text.Length == 0 && _mode == InputMode.Prompt)
                {
                    if (key.Text == "?")
                    {
                        _showShortcuts = !_showShortcuts;
                        return;
                    }
                    if (key.Text == "!")
                    {
                        _mode = InputMode.Bash;
                        return;
                    }
                    if (key.Text == "#")
                    {
                        _mode = InputMode.Memory;
                        return;
                    }
                }
                _showShortcuts = false;
                _editor.Insert(key.Text);
                break;
            case KeyKind.Paste:
                _showShortcuts = false;
                InsertPaste(key.Text);
                break;
            case KeyKind.Enter:
                if (_suggestions.Count > 0 && AcceptSuggestion(submit: true))
                    break;
                // A line ending in a backslash continues on the next line.
                if (_editor.Cursor > 0 && _editor.Text[_editor.Cursor - 1] == '\\')
                {
                    _editor.Backspace();
                    _editor.Insert("\n");
                    break;
                }
                var text = _editor.Text;
                if (text.Trim().Length == 0)
                    break;
                _editor.Remember(ExpandPastes(text));
                _editor.Clear();
                _dismissedFor = null;
                Submit(ExpandPastes(text));
                break;
            case KeyKind.NewLine:
                _editor.Insert("\n");
                break;
            case KeyKind.Tab:
                if (_suggestions.Count > 0)
                    AcceptSuggestion(submit: false);
                break;
            case KeyKind.ShiftTab:
                CycleMode();
                break;
            case KeyKind.Backspace:
                if (_editor.Text.Length == 0 && _mode != InputMode.Prompt)
                    _mode = InputMode.Prompt;
                else
                    _editor.Backspace();
                break;
            case KeyKind.Delete: _editor.Delete(); break;
            case KeyKind.Left: _editor.Left(); break;
            case KeyKind.Right: _editor.Right(); break;
            case KeyKind.Home or KeyKind.CtrlA: _editor.Home(); break;
            case KeyKind.End or KeyKind.CtrlE: _editor.End(); break;
            case KeyKind.WordLeft: _editor.WordLeft(); break;
            case KeyKind.WordRight: _editor.WordRight(); break;
            case KeyKind.CtrlW or KeyKind.DeleteWordBack: _editor.DeleteWordBack(); break;
            case KeyKind.CtrlK: _editor.KillToEnd(); break;
            case KeyKind.CtrlU: _editor.KillToStart(); break;
            case KeyKind.Up:
                if (_suggestions.Count > 0)
                    _selected = (_selected + _suggestions.Count - 1) % _suggestions.Count;
                else if (!_editor.Up())
                {
                    // Up on an empty box while messages wait: take the queued ones back to edit them.
                    if (_editor.Text.Length == 0 && _queue.Count > 0)
                    {
                        _editor.Set(string.Join("\n", _queue));
                        _queue.Clear();
                    }
                    else
                        _editor.HistoryPrevious();
                }
                break;
            case KeyKind.Down:
                if (_suggestions.Count > 0)
                    _selected = (_selected + 1) % _suggestions.Count;
                else if (!_editor.Down())
                    _editor.HistoryNext();
                break;
            case KeyKind.Escape:
                OnEscape();
                break;
            case KeyKind.CtrlC:
                OnCtrlC();
                break;
            case KeyKind.CtrlD:
                if (_editor.Text.Length == 0)
                    _exit = true;
                else
                    _editor.Delete();
                break;
            case KeyKind.CtrlL:
                _screen.Clear();
                break;
            case KeyKind.CtrlO:
                _verbose = !_verbose;
                break;
            case KeyKind.CtrlT:
                _showTodos = !_showTodos;
                break;
        }
        UpdateSuggestions();
    }

    void OnEscape()
    {
        if (_suggestions.Count > 0)
        {
            _dismissedFor = _editor.Text;
            _suggestions = [];
            return;
        }
        if (_showShortcuts)
        {
            _showShortcuts = false;
            return;
        }
        if (_running)
        {
            Interrupt();
            return;
        }
        if (_bashCts is not null)
        {
            _bashCts.Cancel();
            return;
        }
        if (_editor.Text.Length == 0 && _mode != InputMode.Prompt)
        {
            _mode = InputMode.Prompt;
            return;
        }
        if (_escUntil != default && DateTime.UtcNow <= _escUntil)
        {
            _escUntil = default;
            if (_editor.Text.Length > 0)
                _editor.Clear();
            else
                RewindLast();
            return;
        }
        _escUntil = DateTime.UtcNow.AddSeconds(1);
    }

    void OnCtrlC()
    {
        if (_running)
        {
            Interrupt();
            return;
        }
        if (_bashCts is not null)
        {
            _bashCts.Cancel();
            return;
        }
        if (_editor.Text.Length > 0)
        {
            _editor.Clear();
            return;
        }
        if (_ctrlCUntil != default && DateTime.UtcNow <= _ctrlCUntil)
        {
            _exit = true;
            return;
        }
        _ctrlCUntil = DateTime.UtcNow.AddSeconds(1.5);
    }

    void Interrupt()
    {
        _stoppedByUser = true;
        _queryCts?.Cancel();
    }

    void CycleMode()
    {
        PermissionMode[] cycle = _options.BypassInCycle
            ? [PermissionMode.Default, PermissionMode.AcceptEdits, PermissionMode.Plan, PermissionMode.BypassPermissions]
            : [PermissionMode.Default, PermissionMode.AcceptEdits, PermissionMode.Plan];
        var at = Array.IndexOf(cycle, _agent.PermissionMode);
        _agent.PermissionMode = cycle[(at + 1) % cycle.Length];
    }

    void InsertPaste(string text)
    {
        var lines = text.Split('\n').Length;
        if (text.Length > 800 || lines > 10)
        {
            var label = $"[Pasted text #{_pastes.Count + 1} +{lines} lines]";
            _pastes[label] = text;
            _editor.Insert(label);
        }
        else
        {
            _editor.Insert(text);
        }
    }

    string ExpandPastes(string text)
    {
        foreach (var (label, content) in _pastes)
            text = text.Replace(label, content, StringComparison.Ordinal);
        return text;
    }

    void RewindLast()
    {
        if (_running)
            return;
        var text = _agent.Rewind(quiet: true);
        if (text is null)
            return;
        PrintBlock(ToolView.Elbowed([Ansi.Dim("Rewound the last exchange; your message is back in the input.")]));
        _editor.Set(text);
    }

    // ---------------------------------------------------------------- suggestions

    void UpdateSuggestions()
    {
        var text = _editor.Text;
        if (_dismissedFor is not null && _dismissedFor == text)
            return;
        _dismissedFor = null;
        var previous = _suggestions.Count > 0 ? _suggestions[Math.Min(_selected, _suggestions.Count - 1)].Label : null;
        _suggestions = [];
        if (_mode == InputMode.Prompt && text.StartsWith('/') && !text.Contains(' ') && !text.Contains('\n') && _editor.Cursor == text.Length)
            _suggestions = CommandSuggestions(text[1..]);
        else if (_mode is InputMode.Prompt or InputMode.Bash)
        {
            var (_, word) = _editor.CurrentWord();
            if (word.StartsWith('@'))
                _suggestions = [.. _files.Find(word[1..]).Select(f => new Suggestion("@" + f + " ", "+ " + f, "", false))];
        }
        var keep = previous is null ? -1 : _suggestions.FindIndex(s => s.Label == previous);
        _selected = keep >= 0 ? keep : 0;
    }

    List<Suggestion> CommandSuggestions(string typed)
    {
        var all = new List<Suggestion>
        {
            new("/exit", "/exit", "Exit the REPL", true),
            new("/status", "/status", "Show model, workspace, permission mode and connected MCP servers", true),
            new("/cost", "/cost", "Show the total tokens and time of this session", true),
            new("/resume", "/resume", "Resume a conversation", true),
        };
        foreach (var command in _agent.Commands)
        {
            if (all.Any(s => s.Label == "/" + command.Name))
                continue;
            var aliases = command.Aliases is { Count: > 0 } a ? $" ({string.Join(", ", a.Select(x => "/" + x))})" : "";
            all.Add(new Suggestion("/" + command.Name, "/" + command.Name + aliases, command.Description, command.Usage.Length == 0));
        }
        try
        {
            foreach (var skill in _agent.Skills.List())
                if (!all.Any(s => s.Insert == "/" + skill.Name))
                    all.Add(new Suggestion("/" + skill.Name, "/" + skill.Name, skill.Description + Ansi.Dim(" (skill)"), false));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
        }
        var starts = all.Where(s => s.Insert[1..].StartsWith(typed, StringComparison.OrdinalIgnoreCase));
        var contains = all.Where(s => !s.Insert[1..].StartsWith(typed, StringComparison.OrdinalIgnoreCase) && s.Insert.Contains(typed, StringComparison.OrdinalIgnoreCase));
        return [.. starts.OrderBy(s => s.Insert, StringComparer.OrdinalIgnoreCase).Concat(contains.OrderBy(s => s.Insert, StringComparer.OrdinalIgnoreCase))];
    }

    /// <summary>Puts the selected suggestion in the box; with <paramref name="submit"/> a command that needs nothing else runs at once.</summary>
    bool AcceptSuggestion(bool submit)
    {
        var s = _suggestions[Math.Min(_selected, _suggestions.Count - 1)];
        _suggestions = [];
        if (s.Insert.StartsWith('/'))
        {
            if (submit && (s.RunsAlone || _editor.Text == s.Insert))
            {
                _editor.Remember(s.Insert);
                _editor.Clear();
                Submit(s.Insert);
                return true;
            }
            _editor.Set(s.Insert + " ");
            _dismissedFor = _editor.Text;
            return true;
        }
        var (start, _) = _editor.CurrentWord();
        _editor.ReplaceRange(start, _editor.Cursor, s.Insert);
        _dismissedFor = _editor.Text;
        return true;
    }

    // ---------------------------------------------------------------- submitting

    void Submit(string text)
    {
        _showShortcuts = false;
        var mode = _mode;
        _mode = InputMode.Prompt;

        if (mode == InputMode.Bash)
        {
            RunBash(text.Trim());
            return;
        }
        if (mode == InputMode.Memory)
        {
            EchoPrompt("# " + text.Trim(), Theme.MemoryBorder);
            StartQuery("/memory add " + text.Trim());
            return;
        }
        if (_running)
        {
            _queue.Add(text);
            return;
        }

        var trimmed = text.Trim();
        var command = trimmed.Split(' ', 2)[0].ToLowerInvariant();
        switch (command)
        {
            case "/exit" or "/quit":
                _exit = true;
                return;
            case "/status":
                EchoPrompt(trimmed);
                PrintBlock(ToolView.Elbowed(Status()));
                return;
            case "/cost":
                EchoPrompt(trimmed);
                PrintBlock(ToolView.Elbowed(Cost()));
                return;
            case "/resume" when trimmed.Length == "/resume".Length:
                OpenResumePicker();
                return;
            case "/clear" or "/reset" or "/new":
                _screen.Clear();
                StartQuery("/clear");
                _screen.Print(Welcome());
                return;
        }

        EchoPrompt(trimmed);
        var sent = AttachMentionedFiles(text);
        if (_bashContext is not null)
        {
            sent = "Before this message I ran these commands in my shell (for context; do not run them again):\n" + _bashContext + "\n" + sent;
            _bashContext = null;
        }
        StartQuery(sent);
    }

    void StartQuery(string prompt)
    {
        _running = true;
        _stoppedByUser = false;
        _stream.Clear();
        _thinking.Clear();
        _streamChars = 0;
        _verb = Verbs[_random.Next(Verbs.Length)];
        _clock = Stopwatch.StartNew();
        var cts = new CancellationTokenSource();
        _queryCts = cts;
        _queryTask = Task.Run(async () =>
        {
            Exception? error = null;
            try
            {
                await foreach (var message in _agent.QueryAsync(prompt, cancellationToken: cts.Token).ConfigureAwait(false))
                    Post(new MessageEvent(message));
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                error = e;
            }
            Post(new QueryDone(error));
        });
    }

    /// <summary>Adds the content of small files mentioned with @path, so the model has them without reading them first.</summary>
    string AttachMentionedFiles(string text)
    {
        var sb = new StringBuilder(text);
        var total = 0;
        foreach (var word in text.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries).Where(w => w.StartsWith('@') && w.Length > 1).Distinct())
        {
            var path = word[1..].TrimEnd(',', '.', ';', ':', ')');
            try
            {
                var full = Path.GetFullPath(path, _options.Workspace);
                if (!File.Exists(full) || !full.StartsWith(_options.Workspace, StringComparison.Ordinal))
                    continue;
                var info = new FileInfo(full);
                if (info.Length > 100_000 || total + info.Length > 200_000)
                    continue;
                var content = File.ReadAllText(full);
                if (content.Contains('\0'))
                    continue;
                total += (int)info.Length;
                sb.Append("\n\n<file path=\"").Append(path).Append("\">\n").Append(content).Append("\n</file>");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }
        return sb.ToString();
    }

    // ---------------------------------------------------------------- agent messages

    void OnMessage(AgentMessage message)
    {
        switch (message)
        {
            case StreamEvent s:
                if (s.IsThinking)
                    _thinking.Append(s.Text);
                else
                {
                    _stream.Append(s.Text);
                    _streamChars += s.Text.Length;
                }
                break;
            case AnswerResetMessage:
                _stream.Clear();
                _thinking.Clear();
                break;
            case AssistantMessage assistant:
                foreach (var block in assistant.Content)
                {
                    switch (block)
                    {
                        case ThinkingBlock thinking:
                            PrintThinking(thinking.Thinking);
                            _thinking.Clear();
                            break;
                        case TextBlock text when text.Text.Trim().Length > 0:
                            PrintAnswer(text.Text);
                            _stream.Clear();
                            break;
                        case ToolUseBlock use:
                            _inputs[use.Id] = use.Input;
                            _runningTools.Add(new RunningTool(use.Id, use.Name, use.Input));
                            break;
                    }
                }
                break;
            case ToolProgressMessage progress:
                if (_runningTools.FirstOrDefault(t => t.Id == progress.ToolUseId) is { } running)
                    running.Progress = progress.Message;
                break;
            case UserMessage user:
                foreach (var result in user.ToolResults)
                    PrintToolResult(result);
                break;
            case PlanMessage plan:
                _plan = plan.Steps;
                break;
            case CommandMessage command:
                if (command.Name != "clear" && command.Output.Trim().Length > 0)
                    PrintBlock(ToolView.Elbowed(Draw.Paragraphs(command.Output.TrimEnd(), Width - 5).Select(Ansi.Dim).ToList()));
                break;
            case ModelSwitchedMessage switched:
                PrintBlock(ToolView.Elbowed([Ansi.Fg(Theme.Warning, $"{switched.From.Model} could not answer ({ConsoleText.FirstLine(switched.Reason, 120)}); switched to {switched.To.Model}")]));
                break;
            case ContextCompactedMessage compacted:
                PrintBlock([Ansi.Dim($"✻ Conversation compacted ({Draw.Tokens(compacted.TokensBefore)} → {Draw.Tokens(compacted.TokensAfter)} tokens)")]);
                break;
            case ResultMessage result:
                OnResult(result);
                break;
            case ResumeRequest resume:
                if (!_running && _agent.Resume(resume.Id))
                {
                    _screen.Clear();
                    _screen.Print(Welcome());
                    PrintTranscript();
                }
                break;
        }
    }

    void OnResult(ResultMessage result)
    {
        if (_stream.ToString().Trim().Length > 0)
            PrintAnswer(_stream.ToString());
        _stream.Clear();
        PrintUnfinishedTools();
        if (result.Usage is { } usage)
        {
            _inputTokens += usage.InputTokens ?? 0;
            _outputTokens += usage.OutputTokens ?? 0;
        }
        else
        {
            _outputTokens += _streamChars / 4;
        }
        _cost += result.TotalCostUsd ?? 0;
        _apiTime += result.Duration;

        if (result.Subtype == ResultSubtype.Interrupted || _stoppedByUser)
            PrintBlock(ToolView.Elbowed([Ansi.Fg(Theme.Error, "Interrupted by user")]));
        else if (result.IsError)
            PrintBlock(ToolView.Elbowed(Draw.Paragraphs("Error: " + (result.Error ?? "the request failed"), Width - 5).Select(l => Ansi.Fg(Theme.Error, l)).ToList()));
        else if (result.StopReason is { } stop)
            PrintBlock(ToolView.Elbowed([Ansi.Fg(Theme.Warning, ConsoleText.FirstLine(stop, 300))]));
    }

    void PrintUnfinishedTools()
    {
        foreach (var tool in _runningTools)
            PrintBlock([ToolLine(tool.Name, tool.Input, Theme.Error), .. ToolView.Elbowed([Ansi.Fg(Theme.Error, "Interrupted")])]);
        _runningTools.Clear();
    }

    void OnQueryDone(Exception? error)
    {
        PrintUnfinishedTools();
        if (error is not null)
            PrintBlock(ToolView.Elbowed([Ansi.Fg(Theme.Error, "Error: " + ConsoleText.FirstLine(error.Message, 300))]));
        _running = false;
        _queryCts?.Dispose();
        _queryCts = null;
        if (_queue.Count > 0)
        {
            var next = string.Join("\n", _queue);
            _queue.Clear();
            Submit(next);
        }
        else
        {
            StartNotificationTurn();
        }
    }

    /// <summary>A background helper finished while nothing runs: tell the model with a turn of its own (one per finished helper; the turn itself starts nothing more unless the model asks for it).</summary>
    void StartNotificationTurn()
    {
        if (_running || _bashCts is not null || _dialogs.Count > 0 || !_agent.HasAutoNotifications || _agent.TakeNotifications() is not { } notes)
            return;
        PrintBlock([Ansi.Dim($"{ToolView.Bullet} A background helper or a linked session finished. Telling the model.")]);
        StartQuery(notes);
    }

    void PrintThinking(string thinking)
    {
        if (thinking.Trim().Length == 0)
            return;
        if (!_verbose)
        {
            PrintBlock([Ansi.Dim(Ansi.Italic("✻ Thinking…"))]);
            return;
        }
        var lines = Draw.Paragraphs(thinking.Trim(), Width - 2).Select(l => "  " + Ansi.Dim(Ansi.Italic(l))).ToList();
        PrintBlock([Ansi.Dim(Ansi.Italic("✻ Thinking…")), .. lines]);
    }

    void PrintAnswer(string text)
    {
        var lines = Markdown.Render(text.Trim('\n'), Width - 2);
        PrintBlock(lines.Select((l, i) => (i == 0 ? ToolView.Bullet + " " : "  ") + l).ToList());
    }

    void PrintToolResult(ToolResultBlock result)
    {
        var index = _runningTools.FindIndex(t => t.Id == result.ToolUseId);
        var input = _inputs.GetValueOrDefault(result.ToolUseId) ?? new JsonObject();
        if (index >= 0)
            _runningTools.RemoveAt(index);
        var name = result.ToolName;
        if (name == "find_tools")
            return;
        var color = result.IsError || result.Declined ? Theme.Error : Theme.Success;
        var lines = new List<string> { ToolLine(name, input, color) };
        if (name == "TodoWrite")
        {
            if (PrintsTodos(_showTodos))
                lines.AddRange(ToolView.Elbowed(TodoLines(_agent.Plan)));
        }
        else
            lines.AddRange(_tools.Summary(result, input, _verbose, Width));
        PrintBlock(lines);

        if (name == "ExitPlanMode" && !result.IsError && !result.Declined && _modeAfterPlan is { } after)
            _agent.PermissionMode = after;
        if (name == "ExitPlanMode")
            _modeAfterPlan = null;
    }

    /// <summary>The pinned task pane already shows the list, so TodoWrite prints it into the history only while the pane is hidden (Ctrl+T).</summary>
    internal static bool PrintsTodos(bool paneVisible) => !paneVisible;

    string ToolLine(string name, JsonObject input, Rgb bullet) => Ansi.Fg(bullet, ToolView.Bullet) + " " + _tools.TitleLine(name, input, Width - 2);

    static List<string> TodoLines(IReadOnlyList<PlanStep> steps)
    {
        if (steps.Count == 0)
            return [Ansi.Dim("(no todos)")];
        return steps.Select(s => s.Status switch
        {
            PlanStatus.Done => Ansi.Fg(Theme.Success, "☒ ") + Ansi.Strike(Ansi.Dim(ConsoleText.Sanitize(s.Text))),
            PlanStatus.InProgress => Ansi.Bold("☐ " + ConsoleText.Sanitize(s.Text)),
            _ => "☐ " + ConsoleText.Sanitize(s.Text),
        }).ToList();
    }

    void EchoPrompt(string text, Rgb? color = null)
    {
        var lines = Draw.Paragraphs(text, Width - 2);
        PrintBlock(lines.Select((l, i) =>
        {
            var line = (i == 0 ? "> " : "  ") + l;
            return color is { } c ? Ansi.Fg(c, line) : Ansi.Fg(Theme.Secondary, line);
        }).ToList());
    }

    void PrintBlock(List<string> lines, bool blankBefore = true)
    {
        if (blankBefore)
            _screen.Print([""]);
        _screen.Print(lines);
    }

    void PrintTranscript()
    {
        foreach (var message in _agent.Transcript)
        {
            if (message.Role == "user")
                EchoPrompt(message.Text);
            else
                PrintAnswer(message.Text);
        }
    }

    // ---------------------------------------------------------------- permission and questions (called from the agent's threads)

    async Task<PermissionResult> AskPermissionAsync(string tool, JsonObject input, ToolPermissionContext context, CancellationToken ct)
    {
        string S(string key) => input[key] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        var width = Math.Max(30, Width);
        var inner = width - 6;
        var body = new List<string>();
        string title, question;
        List<string> options;
        var kind = tool switch
        {
            "run_shell_command" => "bash",
            "Edit" or "Write" => "edit",
            "ExitPlanMode" => "plan",
            _ => "tool",
        };

        switch (kind)
        {
            case "bash":
                title = "Bash command";
                body.AddRange(Draw.Paragraphs(S("command"), inner).Select(l => "  " + l));
                if (S("description") is { Length: > 0 } description)
                    body.AddRange(Draw.Paragraphs(description, inner).Select(l => "  " + Ansi.Dim(l)));
                question = "Do you want to proceed?";
                options = ["Yes", "Yes, and don't ask again for bash commands in this session", "No, and tell BeanCode what to do differently (esc)"];
                break;
            case "edit":
                {
                    var path = S("file_path");
                    var full = Path.GetFullPath(path, _options.Workspace);
                    var exists = File.Exists(full);
                    var appends = exists && S("mode").Trim().Equals("append", StringComparison.OrdinalIgnoreCase);
                    title = tool == "Edit" ? "Edit file" : !exists ? "Create file" : appends ? "Append to file" : "Overwrite file";
                    var diff = tool == "Edit"
                        ? Diff.Render(Diff.Lines(S("old_string"), S("new_string")), Diff.FindLine(full, S("old_string")), inner - 2, 30)
                        : Diff.Render(Diff.Lines("", S("content")), 1, inner - 2, 30);
                    body.AddRange(Draw.Box([Ansi.Bold(_tools.Relative(path)), .. diff], inner + 2, Theme.Subtle, round: false));
                    question = tool == "Edit" ? $"Do you want to make this edit to {Ansi.Bold(Path.GetFileName(path))}?"
                        : $"Do you want to {(!exists ? "create" : appends ? "append to" : "overwrite")} {Ansi.Bold(Path.GetFileName(path))}?";
                    options = ["Yes", "Yes, allow all edits during this session (shift+tab)", "No, and tell BeanCode what to do differently (esc)"];
                    break;
                }
            case "plan":
                title = "Ready to code?";
                body.Add("Here is BeanCode's plan:");
                body.AddRange(Draw.Box(Markdown.Render(S("plan").Length > 0 ? S("plan") : context.Detail, inner - 4), inner + 2, Theme.Subtle));
                question = "Would you like to proceed?";
                options = ["Yes, and auto-accept edits", "Yes, and manually approve edits", "No, keep planning"];
                break;
            default:
                {
                    var (name, args) = _tools.Title(tool, input);
                    title = tool.StartsWith("mcp__", StringComparison.Ordinal) ? "Tool use" : name;
                    body.AddRange(TextWidth.Wrap("  " + Ansi.Bold(name) + (args.Length > 0 ? "(" + ConsoleText.Sanitize(args) + ")" : ""), inner));
                    if (context.Detail.Trim().Length > 0)
                        body.AddRange(Draw.Paragraphs(context.Detail, inner - 2).Take(12).Select(l => "  " + Ansi.Dim(l)));
                    question = "Do you want to proceed?";
                    options = ["Yes", $"Yes, and don't ask again for {name} in this session", "No, and tell BeanCode what to do differently (esc)"];
                    break;
                }
        }
        if (context.Reason is { Length: > 0 } reason && kind != "plan")
            body.Add("  " + Ansi.Fg(Theme.Warning, ConsoleText.FirstLine(reason, 200)));

        // A linked session asks: the title the library gives starts with its name in brackets, and the dialog says whose request it is.
        if (System.Text.RegularExpressions.Regex.Match(context.Title, @"^\[([^\]]+)\] ") is { Success: true } owner)
        {
            title = $"[{owner.Groups[1].Value}] {title}";
            body.Insert(0, "  " + Ansi.Fg(Theme.Warning, $"[{owner.Groups[1].Value}] wants to run {tool}"));
        }

        var dialog = new ChoiceDialog(title, body, question, options, 2, Theme.Permission);
        Post(new DialogEvent(dialog));
        int choice;
        using (ct.Register(dialog.Abandon))
            choice = await dialog.Answer.ConfigureAwait(false);
        Post(new TickEvent());

        if (kind == "plan")
        {
            switch (choice)
            {
                case 0:
                    _modeAfterPlan = PermissionMode.AcceptEdits;
                    return new PermissionResultAllow();
                case 1:
                    _modeAfterPlan = PermissionMode.Default;
                    return new PermissionResultAllow();
                default:
                    return new PermissionResultDeny("The user wants to keep planning. Ask what to change.");
            }
        }
        switch (choice)
        {
            case 0:
                return new PermissionResultAllow();
            case 1 when kind == "edit":
                _agent.PermissionMode = PermissionMode.AcceptEdits;
                return new PermissionResultAllow();
            case 1:
                return new PermissionResultAllow(AlwaysAllow: true);
            case 2:
                _stoppedByUser = true;
                return new PermissionResultDeny("The user doesn't want to proceed with this tool use. The tool use was rejected. STOP what you are doing and wait for the user to tell you how to proceed.", Interrupt: true);
            default:
                return new PermissionResultDeny("The request was cancelled.");
        }
    }

    async Task<string?> AskUserAsync(string question, IReadOnlyList<string>? choices, CancellationToken ct)
    {
        var dialog = new QuestionDialog(question, choices);
        Post(new DialogEvent(dialog));
        string? answer;
        using (ct.Register(dialog.Cancel))
            answer = await dialog.Answer.ConfigureAwait(false);
        Post(new TickEvent());
        return answer;
    }

    void OpenResumePicker()
    {
        var sessions = _agent.ListSessions().Where(s => s.Id != _agent.SessionId && s.Messages > 0).Take(50).ToList();
        if (sessions.Count == 0)
        {
            PrintBlock(ToolView.Elbowed([Ansi.Dim("No conversations found to resume")]));
            return;
        }
        var items = sessions.Select(s => (s.Title ?? s.Preview ?? "(untitled)", $"{Draw.Ago(s.Saved),-16} {Draw.Count(s.Messages, "message", "messages")}")).ToList();
        var picker = new PickerDialog("Resume a conversation", items);
        _dialogs.Add(picker);
        picker.Answer.ContinueWith(t =>
        {
            if (t.Result >= 0)
                Post(new MessageEvent(new ResumeRequest(sessions[t.Result].Id)));
            Post(new TickEvent());
        }, TaskScheduler.Default);
    }

    /// <summary>Not a real agent message: the resume picker's answer, handled on the loop.</summary>
    sealed record ResumeRequest(string Id) : AgentMessage;

    // ---------------------------------------------------------------- bash mode

    void RunBash(string command)
    {
        if (command.Length == 0)
            return;
        PrintBlock([Ansi.Fg(Theme.BashBorder, "! ") + Ansi.Fg(Theme.Secondary, ConsoleText.Sanitize(command))]);
        var cts = new CancellationTokenSource();
        _bashCts = cts;
        _clock = Stopwatch.StartNew();
        _ = Task.Run(async () =>
        {
            var output = new StringBuilder();
            int? code = null;
            var cancelled = false;
            try
            {
                var psi = OperatingSystem.IsWindows() ? new ProcessStartInfo("cmd.exe") : new ProcessStartInfo("/bin/sh");
                psi.ArgumentList.Add(OperatingSystem.IsWindows() ? "/c" : "-c");
                psi.ArgumentList.Add(command);
                psi.WorkingDirectory = _options.Workspace;
                psi.RedirectStandardInput = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.UseShellExecute = false;
                using var process = new Process { StartInfo = psi };
                process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
                process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
                process.Start();
                process.StandardInput.Close();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                timeout.CancelAfter(TimeSpan.FromMinutes(10));
                try
                {
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                    code = process.ExitCode;
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
            {
                lock (output)
                    output.Append(e.Message);
            }
            string text;
            lock (output)
                text = output.ToString();
            Post(new BashDone(command, text, code, cancelled));
        });
    }

    void OnBashDone(BashDone done)
    {
        _bashCts?.Dispose();
        _bashCts = null;
        var lines = ConsoleText.Sanitize(done.Output).TrimEnd('\n').Split('\n');
        var shown = lines.Where((_, i) => i < 30).Select(l => TextWidth.Truncate(l.Replace("\t", "    "), Width - 6)).ToList();
        if (done.Output.Trim().Length == 0)
            shown = [Ansi.Dim("(No content)")];
        if (lines.Length > 30)
            shown.Add(Ansi.Dim($"… +{lines.Length - 30} lines"));
        if (done.Cancelled)
            shown.Add(Ansi.Fg(Theme.Error, "Interrupted by user"));
        else if (done.ExitCode is { } code && code != 0)
            shown.Add(Ansi.Fg(Theme.Error, $"Exit code {code}"));
        _screen.Print(ToolView.Elbowed(shown));
        var output = done.Output.Length > 20_000 ? done.Output[..20_000] + "\n[output truncated]" : done.Output;
        _bashContext += $"<bash-input>{done.Command}</bash-input>\n<bash-stdout>{output}</bash-stdout>\n";
    }

    // ---------------------------------------------------------------- drawing

    /// <summary>
    /// The header: BeanCode's mascot, a roasted coffee bean drawn in block characters, beside the version, the model and the folder.
    /// </summary>
    List<string> Welcome()
    {
        var bean = Theme.Brand;
        var crease = new Rgb(120, 70, 35);
        string[] mascot =
        [
            Ansi.Fg(bean, " ▄████▄ "),
            Ansi.Fg(bean, "███") + Ansi.Bg(bean, Ansi.Fg(crease, "▀▄")) + Ansi.Fg(bean, "███"),
            Ansi.Fg(bean, " ▀████▀ "),
        ];
        var model = _options.Provider.Length > 0 ? $"{_options.Model} · {_options.Provider}" : _options.Model;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folder = _options.Workspace.StartsWith(home, StringComparison.Ordinal) && _options.Workspace.Length > home.Length
            ? "~" + _options.Workspace[home.Length..]
            : _options.Workspace;
        string[] text =
        [
            Ansi.Bold("BeanCode") + " " + Ansi.Dim("v" + _options.Version),
            Ansi.Dim(model),
            Ansi.Dim(folder),
        ];
        var lines = new List<string> { "" };
        for (var i = 0; i < 3; i++)
            lines.Add(" " + mascot[i] + "   " + TextWidth.Truncate(text[i], Math.Max(10, Width - 14)));
        lines.Add("");
        return lines;
    }

    void Render()
    {
        _dialogs.RemoveAll(d => d.Done);
        var width = Width;
        var live = new List<string>();

        // The answer being written.
        if (_stream.ToString().Trim().Length > 0)
        {
            var md = Markdown.Render(_stream.ToString().Trim('\n'), width - 2);
            var max = Math.Max(4, _screen.Height - 14);
            if (md.Count > max)
                md = md.Skip(md.Count - max).ToList();
            live.Add("");
            live.AddRange(md.Select((l, i) => (i == 0 ? ToolView.Bullet + " " : "  ") + l));
        }

        // Running tools, their bullet blinking.
        foreach (var tool in _runningTools)
        {
            var on = _tick / 5 % 2 == 0;
            live.Add("");
            live.Add((on ? Ansi.Fg(Theme.Secondary, ToolView.Bullet) : " ") + " " + _tools.TitleLine(tool.Name, tool.Input, width - 2));
            if (tool.Progress is { Length: > 0 } progress)
                live.AddRange(ToolView.Elbowed([Ansi.Dim(TextWidth.Truncate(ConsoleText.Sanitize(progress), width - 6))]));
            else
                live.AddRange(ToolView.Elbowed([Ansi.Dim("Running…")]));
        }

        // One block for each linked session that is queued, working or waiting for you.
        foreach (var session in _sessionBlocks.Live)
        {
            live.Add("");
            live.AddRange(SessionBlocks.LiveLines(session, width));
        }

        // One block for each helper agent that is working.
        foreach (var helper in _helpers.Running)
        {
            live.Add("");
            live.AddRange(HelperBlocks.RunningLines(helper, _verbose, width));
        }

        var dialog = _dialogs.FirstOrDefault();

        // The spinner.
        if ((_running || _bashCts is not null) && dialog is null)
        {
            live.Add("");
            live.Add(Spinner());
        }

        if (_showTodos && _plan.Count > 0)
        {
            live.Add("");
            live.AddRange(ToolView.Elbowed(TodoLines(_plan)));
        }

        foreach (var queued in _queue)
            live.Add(Ansi.Dim("> " + TextWidth.Truncate(ConsoleText.Sanitize(queued.Split('\n')[0]), width - 4)));

        live.Add("");
        if (dialog is not null)
        {
            live.AddRange(dialog.Render(width));
        }
        else
        {
            live.AddRange(InputBox(width));
            live.AddRange(BelowInput(width));
        }
        _screen.SetLive(live);
        _screen.Render();
    }

    /// <summary>What the spinner says while a task is in progress: the active form of the first in-progress step, or null when it has none.</summary>
    internal static string? ActiveForm(IReadOnlyList<PlanStep> plan) =>
        plan.FirstOrDefault(s => s.Status == PlanStatus.InProgress)?.ActiveForm is { } form && form.Trim().Length > 0 ? ConsoleText.Sanitize(form).Trim() : null;

    string Spinner()
    {
        var frame = SpinnerFrames[_tick / 2 % SpinnerFrames.Length];
        var seconds = (int)_clock.Elapsed.TotalSeconds;
        string verb;
        if (_bashCts is not null)
            verb = "Running";
        else if (_thinking.Length > 0 && _stream.Length == 0 && _runningTools.Count == 0)
            verb = "Thinking";
        else if (ActiveForm(_plan) is { } activeForm)
            verb = activeForm;
        else
            verb = _verb;
        // A brighter spot moves along the verb.
        var shimmer = new StringBuilder();
        var text = verb + "…";
        var spot = _tick % (text.Length + 8);
        for (var i = 0; i < text.Length; i++)
            shimmer.Append(Ansi.Fg(Math.Abs(i - spot) <= 1 ? Theme.BrandShimmer : Theme.Brand, text[i].ToString()));
        var details = new List<string> { $"{seconds}s" };
        if (_streamChars > 0)
            details.Add($"↓ {Draw.Tokens(_streamChars / 4)} tokens");
        details.Add(_bashCts is not null ? "esc to interrupt" : "esc to interrupt");
        return Ansi.Fg(Theme.Brand, frame) + " " + shimmer + " " + Ansi.Dim("(" + string.Join(" · ", details) + ")");
    }

    /// <summary>The input between two rules, as the current Claude Code draws it, with the model and /status on the right above it.</summary>
    List<string> InputBox(int width)
    {
        var (rule, prompt) = _mode switch
        {
            InputMode.Bash => (Theme.BashBorder, Ansi.Fg(Theme.BashBorder, "!")),
            InputMode.Memory => (Theme.MemoryBorder, Ansi.Fg(Theme.MemoryBorder, "#")),
            _ => (Theme.Subtle, "❯"),
        };
        var inner = width - 3;
        List<string> rows;
        if (_editor.Text.Length == 0)
        {
            var hint = _mode switch
            {
                InputMode.Bash => "Run a shell command",
                InputMode.Memory => "Add to memory. Try \"Always use tabs in this project\"",
                _ => _running ? "" : _placeholder,
            };
            rows = [Ansi.Inverse(hint.Length > 0 ? hint[..1] : " ") + Ansi.Dim(hint.Length > 1 ? hint[1..] : "")];
        }
        else
        {
            rows = _editor.Render(inner, showCursor: true);
        }
        var info = Ansi.Dim("◐ " + _options.Model + " · /status");
        var lines = new List<string> { new string(' ', Math.Max(0, width - TextWidth.Of(info))) + info };
        lines.Add(Ansi.Fg(rule, new string('─', width)));
        lines.AddRange(rows.Select((r, i) => (i == 0 ? prompt + " " : "  ") + r));
        lines.Add(Ansi.Fg(rule, new string('─', width)));
        return lines;
    }

    List<string> BelowInput(int width)
    {
        if (_suggestions.Count > 0)
            return SuggestionRows(width);
        if (_showShortcuts)
            return Shortcuts(width);

        var modeText = _agent.PermissionMode switch
        {
            PermissionMode.AcceptEdits => Ansi.Fg(Theme.AcceptEdits, "⏵⏵ accept edits on") + Ansi.Dim(" (shift+tab to cycle)"),
            PermissionMode.Plan => Ansi.Fg(Theme.PlanMode, "⏸ plan mode on") + Ansi.Dim(" (shift+tab to cycle)"),
            PermissionMode.BypassPermissions => Ansi.Fg(Theme.Bypass, "⏵⏵ bypass permissions on") + Ansi.Dim(" (shift+tab to cycle)"),
            _ => "",
        };
        string left;
        if (_ctrlCUntil != default)
            left = Ansi.Dim("Press Ctrl-C again to exit");
        else if (_escUntil != default)
            left = Ansi.Dim(_editor.Text.Length > 0 ? "Press Esc again to clear" : "Press Esc again to rewind the last message");
        else if (_mode == InputMode.Bash)
            left = Ansi.Fg(Theme.BashBorder, "! for bash mode");
        else if (_mode == InputMode.Memory)
            left = Ansi.Fg(Theme.MemoryBorder, "# to memorize");
        else if (_verbose)
            left = Ansi.Dim("Showing details · ctrl+o to hide");
        else if (modeText.Length > 0)
            left = modeText + (_editor.Text.Length == 0 ? Ansi.Dim(" · ? for shortcuts") : "");
        else if (_editor.Text.Length == 0)
            left = Ansi.Dim("? for shortcuts");
        else
            left = "";

        var right = ContextWarning();
        var gap = width - 2 - TextWidth.Of(left) - TextWidth.Of(right);
        return ["  " + left + new string(' ', Math.Max(1, gap)) + right];
    }

    string ContextWarning()
    {
        try
        {
            var usage = _agent.GetContextUsage();
            if (usage.Fraction < 0.7)
                return "";
            var left = (int)Math.Round((1 - usage.Fraction) * 100);
            return Ansi.Fg(usage.Fraction > 0.9 ? Theme.Error : Theme.Warning, $"Context left until auto-compact: {left}%");
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return "";
        }
    }

    List<string> SuggestionRows(int width)
    {
        const int Visible = 8;
        var first = Math.Clamp(_selected - Visible + 1, 0, Math.Max(0, _suggestions.Count - Visible));
        var nameWidth = Math.Min(30, _suggestions.Max(s => TextWidth.Of(s.Label)) + 3);
        var rows = new List<string>();
        for (var i = first; i < Math.Min(_suggestions.Count, first + Visible); i++)
        {
            var s = _suggestions[i];
            var name = TextWidth.Pad(s.Label, nameWidth);
            var row = "  " + name + (s.Description.Length > 0 ? s.Description : "");
            row = TextWidth.Truncate(row, width - 1);
            rows.Add(i == _selected ? Ansi.Fg(Theme.Suggestion, row) : Ansi.Dim(row));
        }
        return rows;
    }

    static List<string> Shortcuts(int width)
    {
        string[][] columns =
        [
            ["! for bash mode", "/ for commands", "@ for file paths", "# to memorize"],
            ["double tap esc to clear input", "shift + tab to cycle modes", "ctrl + o for details", "ctrl + t for todos"],
            ["\\⏎ or option + ⏎ for newline", "ctrl + l to clear screen", "ctrl + c to exit", "esc to interrupt"],
        ];
        var columnWidth = Math.Max(20, (width - 2) / 3);
        var rows = new List<string>();
        for (var r = 0; r < 4; r++)
        {
            var row = new StringBuilder("  ");
            foreach (var column in columns)
                row.Append(TextWidth.Pad(column[r], columnWidth));
            rows.Add(Ansi.Dim(TextWidth.Truncate(row.ToString(), width - 1)));
        }
        return rows;
    }

    List<string> Status()
    {
        var mcp = _agent.McpStatus.Count == 0 ? "none" : string.Join(", ", _agent.McpStatus.Select(s => $"{s.Name} ({(s.Connected ? Draw.Count(s.ToolCount, "tool", "tools") : "failed")})"));
        return
        [
            Ansi.Bold("BeanCode") + " v" + _options.Version,
            "",
            Ansi.Bold("Working directory"),
            "  " + _options.Workspace,
            "",
            Ansi.Bold("Model"),
            "  " + _options.Model + (_options.BaseUrl.Length > 0 ? Ansi.Dim(" · " + _options.BaseUrl) : ""),
            "",
            Ansi.Bold("Permission mode"),
            "  " + _agent.PermissionMode + Ansi.Dim(" · " + PermissionModeText.Describe(_agent.PermissionMode)),
            "",
            Ansi.Bold("Session"),
            "  " + _agent.SessionId,
            "",
            Ansi.Bold("MCP servers"),
            "  " + mcp,
        ];
    }

    List<string> Cost()
    {
        var lines = new List<string>
        {
            $"Total cost:            {(_cost > 0 ? "$" + _cost.ToString("0.0000", CultureInfo.InvariantCulture) : "n/a (the model reports no price)")}",
            string.Create(CultureInfo.InvariantCulture, $"Total duration (API):  {_apiTime.TotalSeconds:0.0}s"),
            $"Total tokens:          {Draw.Tokens(_inputTokens)} input, {Draw.Tokens(_outputTokens)} output",
        };
        return lines;
    }

    // ---------------------------------------------------------------- history

    List<string> LoadHistory()
    {
        if (_options.HistoryPath is not { } path || !File.Exists(path))
            return [];
        try
        {
            var entries = new List<string>();
            foreach (var line in File.ReadLines(path))
            {
                var node = JsonNode.Parse(line);
                if (node?["project"]?.GetValue<string>() == _options.Workspace && node["text"]?.GetValue<string>() is { } text)
                    entries.Add(text);
            }
            return entries.TakeLast(200).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return [];
        }
    }

    void SaveHistory()
    {
        if (_options.HistoryPath is not { } path)
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var mine = _editor.History.TakeLast(200).Select(t => new JsonObject { ["project"] = _options.Workspace, ["text"] = t }.ToJsonString());
            var others = File.Exists(path)
                ? File.ReadLines(path).Where(l => JsonNode.Parse(l)?["project"]?.GetValue<string>() != _options.Workspace).TakeLast(2000).ToList()
                : [];
            File.WriteAllLines(path, others.Concat(mine));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
        }
    }
}
