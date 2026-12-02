# BeanCode

A coding agent for the terminal, and the .NET library it is built on. It talks to any OpenAI-compatible chat completions API
(LM Studio, Ollama, vLLM, OpenAI) or, on macOS 26 or later, to Apple Intelligence on the Mac itself. It reads and edits files in
your project and runs shell commands, and by default asks before it changes a file or runs a command.

Architecture diagram: [.docs/architecture/BeanCode-architecture.en.html](.docs/architecture/BeanCode-architecture.en.html)

## Requirements

| To | You need |
|---|---|
| Build and test | .NET SDK 10 (see `global.json`) |
| Install the `beancode` command with npm | Node.js 18 or later, and the .NET SDK |
| Build the macOS installer | A Mac with the .NET SDK, Xcode and the .NET `macos` workload |
| Use Apple Intelligence | An Apple silicon Mac on macOS 26 or later, the .NET `macos` workload (`dotnet workload install macos`) and the Xcode version that workload asks for |

## Install the `beancode` command

There are two ways: with npm (macOS, Linux, Windows) or with a macOS installer. Use one of them, not both, so that only one
`beancode` is on your `PATH`.

### With npm

The packaging lives next to this folder, in [`../BeanCode.Distribution`](../BeanCode.Distribution/README.md):

```bash
cd ../BeanCode.Distribution
npm run setup
```

`setup` builds the program, installs it globally and checks it. If npm's global folder is not writable, it first points npm at
`~/.npm-global` and adds that to your `PATH`; open a new terminal afterwards. Do not use `sudo`.

To remove it, run `npm run try:remove` in that folder.

### With the macOS installer

[`../BeanCode.Installation`](../BeanCode.Installation/README.md) builds `out/BeanCode-<version>.pkg`, which you double-click to
install. The Mac it is installed on needs neither .NET nor Node.js.

```bash
cd ../BeanCode.Installation
dotnet run -- mac
```

The installer also makes `~/.beancode` for the person logged in. The package is unsigned unless you set up signing, and macOS
blocks an unsigned download until you allow it in System Settings → Privacy & Security.

To remove it (`~/.beancode` is kept):

```bash
sudo /usr/local/beancode/uninstall.sh
```

### From source

To run without installing:

```bash
dotnet run --project BeanCode.Cli -p:BeanCodeCliBuild=true -- --help
```

## Choose a model

Each of base URL, model and API key comes from its command line option, else its environment variable, else the settings file.

| Setting | Option | Environment variable | Settings field |
|---|---|---|---|
| Base URL (default `http://localhost:1234/v1`) | `--base-url` | `OPENAI_BASE_URL` | `baseUrl` |
| Model | `--model`, `-m` | `OPENAI_MODEL` | `model` |
| API key (not needed for a server on this machine) | `--api-key` | `OPENAI_API_KEY` | `apiKey` |

The settings file is `~/.beancode/settings.json` (`$BEANCODE_CONFIG_DIR` moves the folder). For Ollama:

```json
{ "provider": "openai-compatible", "baseUrl": "http://localhost:11434/v1", "model": "gpt-oss:20b" }
```

The file's `baseUrl` and `model` apply only when `provider` is `openai-compatible`. Its `apiKey` is stored in plain text and is
only ever sent to the file's own `baseUrl`.

**Apple Intelligence:** in the macOS build, it is used when no model is set, or with `--model apple-intelligence`. It needs no
server and no key, but its context window is small (about 4K tokens). The portable build needs a server.

## Use it

```bash
beancode                                   # interactive interface in the current folder
beancode "explain this project"            # open it and send a first prompt
beancode --print "list the TODOs"          # answer and exit
echo "summarize README.md" | beancode      # answer and exit; tools that need approval are declined
beancode --continue                        # continue this folder's last conversation
beancode --resume                          # pick one of this folder's saved conversations
```

In the interactive interface:

| Type | To |
|---|---|
| `/` | run a command or a skill (see below) |
| `@` | insert a file path |
| `!` | run a shell command yourself |
| `#` | save a note to memory |
| `Shift+Tab` | change the permission mode |
| `Esc` | interrupt the agent |
| `Ctrl+T` | hide or show the task list pinned above the input (shown by default) |
| `Ctrl+O` | show full detail: tool output, and everything a helper agent did |

Commands (`/help` lists them, and `/NAME TASK` runs an installed skill):

| Command | To |
|---|---|
| `/status`, `/cost` | show the model, workspace, mode and MCP servers; the tokens and time used |
| `/clear` (`/new`), `/compact`, `/rewind` | start a new conversation, summarize this one, take back your last message |
| `/sessions`, `/resume`, `/save NAME`, `/export` | list, open, name or export (as markdown) conversations |
| `/permissions` | show or set the permission mode |
| `/memory`, `/tasks` | notes kept for later chats; the task list |
| `/skills`, `/agents`, `/mcp` | skills, helper agents, MCP servers |
| `/loop`, `/cron`, `/jobs` | repeat a prompt, schedule one, list or stop background jobs |
| `/tool NAME {JSON}` | call one tool without the model |
| `/exit` (`/quit`) | leave |

Common options:

| Option | Effect |
|---|---|
| `--workspace <dir>` | The folder the file tools and shell work in (default: current directory) |
| `--approval-mode <mode>` | `default`, `auto-edit`, `plan` or `yolo` |
| `--allow <tool>` / `--deny <tool>` | Run a tool without asking, or do not offer it. Repeatable: `Write`, `Edit`, `run_shell_command`, `mcp__SERVER__*` |
| `--no-shell` | Do not offer shell commands |
| `--non-interactive` | Never ask: a tool that needs approval is declined |
| `--agents <json>` | Helper agents for this run only: `{"name": {"description": "...", "prompt": "...", "tools": ["Read"], "model": "..."}}` (`tools` and `model` optional; they override saved agents of the same name) |
| `--load-context-files` | Add the workspace's `BEANCODE.md` to the system prompt |
| `--max-turns <n>` | Tool rounds per prompt (default 100) |
| `--context-tokens <n>` | The model's context window (default 128000) |
| `--output-format <f>` | `text`, `json` or `stream-json` |
| `--state-dir <dir>` | Where notes and schedules are kept |

`beancode --help` lists everything.

Exit codes: `0` completed, `1` error, `2` stopped before the answer, `64` usage error, `130` cancelled.

## Helper agents and the task list

- The model starts helpers with the `Agent` tool: types `general-purpose` (also `general`), `Explore` and `Plan` (only list, search and read files), `research`, `files`, or an agent you defined. Each helper has an id (`agent-1`...).
  `SendMessage` continues a finished helper with its earlier context (kept in memory until you quit). Helpers never start other helpers and use the permission mode of the session.
- A helper started with `run_in_background` is reported to the model when it finishes (an `<agent-notification>` in its next message). If nothing is running, BeanCode starts a turn to tell the model.
- Agents are files `NAME.md` with `name`, `description`, optional `tools` (separated by `|`; none means every tool of the session except `Agent`) and optional `model`.
  They are read from `<workspace>/.beancode/agents/` (the project), `<workspace>/agents/` (older place) and `~/.beancode/agents/` (the user); the project wins, then the older place, then the user.
  `/agents create` makes one (it asks where to save it), `/agents edit NAME` opens the file in `$VISUAL` or `$EDITOR`, `/agents show NAME` shows one and `/agents delete NAME` removes it.
- A helper without `tools` gets every tool of the session, MCP tools included, except `Agent`, `SendMessage`, `StartSession`, `AskUserQuestion`, `TodoWrite`, `ExitPlanMode` and `ScheduleWakeup`, with the same approvals as the main session. A helper that lists `TaskCreate`/`TaskUpdate`/`TaskList`/`TaskGet` shares the task list. An unknown `model` (in a call, a file, `--agents` or `create_agent`) is refused before the helper starts.
- Hooks (`AgentHooks.SubagentStart` and `SubagentStop`) get the agent id and type, and for stop the summary.
- The task list (`TaskCreate`, `TaskUpdate`, `TaskList`, `TaskGet`; `TodoWrite` still works) stays pinned above the input with the active step in the spinner; only one task is `in_progress` at a time.

## Linked sessions

- The model starts a linked session with `StartSession` (`name`, `prompt`, optional `title`, `allow_edits`): another conversation, with its own client, that works on one task by itself. When its turn ends, its report (the first 400 characters, 150 on a model with a small window) comes back as a `<child-session-note>` in quoted data that the model must not obey, several reports in one message. If nothing is running, BeanCode starts a turn to tell the model; after 3 such turns in a row without a message from you, the reports wait for your next message.
- `SendMessage` reaches a session by its name or id (or a helper by `agent-N`). A session that is working reads the message when its turn ends; one that finished is started again with its earlier dialogue.
- A session has no tool that writes a file, runs a command or saves instructions (`Write`, `Edit`, `run_shell_command`, the PDF and import tools, `show_html`, `create_skill`, `create_agent`) unless it was started with `allow_edits`; it still reads, searches, recalls and may schedule (`cron_create`, `cron_delete`, `ScheduleWakeup`, with the usual approval). `StartSession` with `allow_edits` asks for approval like any change, and a session started after the parent read content from outside begins untrusted. A due job that a session made goes to that session while it works; if it is not working any more, the job runs in the parent as untrusted content. It never has `StartSession`, `remember` (it can `recall`) or `ExitPlanMode`, and it cannot change the permission mode: it takes the parent's and follows it. "Always allow" answers are shared by the parent and its sessions. Give each session that edits its own files.
- How many sessions work at once: 3 (1 with Apple Intelligence, which answers one request at a time); the others wait as `queued`. At most 8 are live. A session that fails or is stopped never ends the app: its status becomes `failed` or `stopped` and the parent gets a note.
- `/sessions` lists the saved conversations and the linked sessions with their cost and the group total; `/sessions show NAME`, `/sessions stop [NAME]`, `/sessions resume NAME`. A block above the input shows each working session; a request for approval from a session starts with `[name]` and the session shows as waiting for you. Esc on the parent's turn does not stop the sessions; closing BeanCode does (their history stays). After a restart no session is `running`; resume a stopped one with `/sessions resume`.
- A library host makes a `SessionManager` for its main `AgentClient` (see `BeanCode.Sdk`); a `CronScheduler` built on the client's `Cron` asks the manager about each due job (nothing to call). A host must run the job with the job's prompt text unchanged (`QueryAsync(job.Prompt)`, surrounding spaces aside): a job that a session wrote is recognised by its text, runs untrusted, and is sent to the model as plain text, never as a slash command or a skill. The mark is kept until a query with that text uses it (at most 64 texts are kept).
- The sessions, their reports and the scheduled jobs are tables of `beancode.db` in the data folder (`CronJob`, `LinkedSession`, `SessionNote`); an old `cron.json` is not read. With `BEANCODE_DEBUG_LOG_FILE` each line has `[sess 21622c]`, the first six characters of the session id.

## Permissions and safety

- In `default` mode, BeanCode asks before a tool changes files or runs a command. `yolo` does not ask: use it only where you can
  afford to lose the workspace.
- `BEANCODE.md` is not loaded unless you pass `--load-context-files`, because it is repository content that can steer the agent.
- Shell commands run with secret-looking environment variables (such as `OPENAI_*`) removed.

## Where data is kept

| Path | Content |
|---|---|
| `~/.beancode/settings.json` | Model settings |
| `~/.beancode/projects/` | Saved conversations, per workspace (`--no-session-persistence` saves none) |
| `~/.beancode/agents/` | Your helper agents for every workspace (a project's own are in `<workspace>/.beancode/agents/`) |
| `~/.beancode/history.jsonl` | Prompt history |
| `<data folder>/beancode.db` | Scheduled jobs and linked sessions (the data folder is `--state-dir`, or a new temporary folder) |
| `~/.beancode/trusted-folders.json` | Folders you have trusted |

Notes and schedules go to a new temporary folder for each run unless you pass `--state-dir`.

## Use it as a library

Reference `BeanCode.Sdk/BeanCode.Sdk.csproj` and use `AgentClient`:

```csharp
using BeanCode.Sdk;

await using var client = new AgentClient(new AgentClientOptions
{
    ChatClient = AgentModels.OpenAICompatible("http://localhost:11434/v1", "gpt-oss:20b"),
    WorkspacePath = "path/to/project",
    DataPath = "path/to/state",
});

await foreach (var message in client.QueryAsync("Summarize this project"))
{
    if (message is AssistantMessage assistant) Console.Write(assistant.Text);
    if (message is ResultMessage result && result.IsError) Console.Error.WriteLine(result.Result);
}
```

The message stream is shaped like the Claude Agent SDK's. For TypeScript, use the npm package built by `BeanCode.Distribution`,
which runs the CLI over a [stream-json protocol](../BeanCode.Distribution/protocol/stream-json.md).

## Use it in a .NET MAUI app

A MAUI app references the SDK project, as any .NET app does:

```xml
<ProjectReference Include="path/to/BeanCode.Sdk/BeanCode.Sdk.csproj" />
```

This has not been tested in a MAUI app here, and everyday builds (`-p:BeanCodeCliBuild=true`) do not compile the phone or
Mac Catalyst code.

| App platform | Build of the library it gets | On-device model | Shell tool |
|---|---|---|---|
| iOS | `net10.0-ios` (built only on a Mac) | Apple Intelligence | No |
| Mac Catalyst | `net10.0-maccatalyst` (built only on a Mac) | Apple Intelligence | Yes |
| Android | `net10.0-android` (not built on Linux) | None: use a server | No |
| Windows | `net10.0` | None: use a server | Yes |

Building the library needs the .NET workload of every platform it targets on your operating system. Apple Intelligence also
needs version 26 or later of the system, with it turned on. It comes from `Microsoft.Maui.Essentials.AI`, a preview package.

Give the client folders inside the app's own data: without `DataPath` it creates `.crewdaemon` in the current directory.

```csharp
var workspace = Path.Combine(FileSystem.AppDataDirectory, "workspace");
Directory.CreateDirectory(workspace);

await using var client = new AgentClient(new AgentClientOptions
{
    // Apple Intelligence where there is one, else your server.
    Model = AgentModels.FirstAvailable(
        AgentModels.AppleIntelligenceModel(),
        AgentModels.OpenAICompatibleModel("https://your-server/v1", "your-model", apiKey)),
    WorkspacePath = workspace,
    DataPath = Path.Combine(FileSystem.AppDataDirectory, "agent"),
});
```

- Do not ship your own API key inside an app: anyone who has the app can read it. Ask the user for theirs, or put your server in
  between.
- On a phone, `localhost` is the phone itself, not your computer.
- Tools that use the device (sharing files, notifications, reminders, email, PDFs) are offered only when you set
  `AgentClientOptions.Device` to your `IDeviceActions`.

## Projects

| Project | What it holds |
|---|---|
| `BeanCode.Cli` | The `beancode` program: options, printing, the terminal interface. Uses the SDK only. |
| `BeanCode.Shell` | The `run_shell_command` tool. Built into computer builds only, never iOS or Android. |
| `BeanCode.Sdk` | The public API: `AgentClient`, settings, sessions, slash commands |
| `BeanCode.Harness/Core` | Agent loop, chat, permissions, prompts, scheduling |
| `BeanCode.Harness/Providers` | The OpenAI-compatible provider |
| `BeanCode.Harness/EssentialsAI` | On-device models (Apple Intelligence and other platforms') |
| `BeanCode.Harness/Tools` | Built-in tools: files, search, web, plans, helper agents, schedules |
| `BeanCode.Harness/Mcp` | Model Context Protocol servers |
| `BeanCode.Harness/Skills` | Skills, including the built-in `agent-creator`, `deep-research`, `ship`, `skill-creator` and `write-report` |
| `BeanCode.Harness/VectorMemory` | Notes with vector search (SQLite and sqlite-vec) |

Tests are in [`../BeanCode.Tests`](../BeanCode.Tests).

## Build and test

```bash
dotnet test ../BeanCode.Tests/BeanCode.Tests.csproj -p:BeanCodeCliBuild=true
```

`-p:BeanCodeCliBuild=true` builds only `net10.0`. Without it, some projects also target iOS, Mac Catalyst and Android
(depending on your operating system), which needs those .NET workloads.

The macOS build with Apple Intelligence:

```bash
dotnet build BeanCode.Cli -c Release -p:BeanCodeMacOSBuild=true
```

## Contributing

- Warnings are errors, and nullable reference types are on (`Directory.Build.props`).
- `ArchitectureTests` checks which project may reference which. `Cli` goes through the SDK only.
- The public API of the SDK is listed in `../BeanCode.Tests/PublicApi.approved.txt`. A change to it fails the tests until that
  file is updated.

## Debugging

- `--debug` prints the tools offered, model calls, token usage and options (without the key) to stderr.
- `BEANCODE_DEBUG_LOG_FILE=<path>` turns on the diagnostic log.
- The network timeout for OpenAI-compatible servers is 5 minutes; no setting changes it.
