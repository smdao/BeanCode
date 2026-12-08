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
| `Shift+Tab` | change the permission mode |
| `Esc` | interrupt the agent |
| `Ctrl+T` | hide or show the task list pinned above the input (shown by default) |
| `Ctrl+O` | show full detail: tool output, and everything a helper agent did |

Commands (`/help` lists them, and `/NAME TASK` runs an installed skill, see [Skills](#skills)):

| Command | To |
|---|---|
| `/status`, `/cost` | show the model, workspace, mode and MCP servers; the tokens and time used |
| `/clear` (`/new`), `/compact`, `/rewind` | start a new conversation, summarize this one, take back your last message |
| `/sessions`, `/resume`, `/save NAME`, `/export` | list, open, name or export (as markdown) conversations |
| `/init` | have the model study the project and write `BEANCODE.md` (and, if you want, `BEANCODE.local.md` and skills); it asks before writing. On a model with a small window (Apple Intelligence) it runs `/init-compact` instead |
| `/init-compact` | a short `BEANCODE.md` for small models: BeanCode gathers the facts (README, build files, CI, other AI tools' rules) and the model only writes the file, in one call; it shows the file and asks before writing |
| `/permissions` | show or set the permission mode |
| `/memory` | list the instruction files and open one in your editor; turn auto-memory on or off; see and forget its notes |
| `/tasks` | the task list |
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
| `--agents <json>` | Helper agents for this run only: `{"name": {"description": "...", "prompt": "...", "tools": ["Read"], "model": "...", "omitBeancodeMd": true}}` (`tools`, `model` and `omitBeancodeMd` optional; they override saved agents of the same name) |
| `--load-context-files` | Read the project's `BEANCODE.md` files even in a folder you have not trusted |
| `--max-turns <n>` | Tool rounds per prompt (default 100) |
| `--context-tokens <n>` | The model's context window (default 128000) |
| `--output-format <f>` | `text`, `json` or `stream-json` |
| `--state-dir <dir>` | Where notes and schedules are kept |

`beancode --help` lists everything.

Exit codes: `0` completed, `1` error, `2` stopped before the answer, `64` usage error, `130` cancelled.

## Instruction files (BEANCODE.md) and auto-memory

BeanCode reads instruction files the way Claude Code reads `CLAUDE.md`, and keeps notes between sessions with auto-memory. `/init` writes a first `BEANCODE.md` for you.

- **Where:** your own `~/.beancode/BEANCODE.md` and `~/.beancode/rules/*.md` (every project), then every folder from just below the root of the drive down to the workspace, each with `BEANCODE.md`, `.beancode/BEANCODE.md`, `.beancode/rules/*.md` and `BEANCODE.local.md` (yours, not committed; `/init` adds it to `.gitignore`). Farther folders come first.
- **Subfolders:** a `BEANCODE.md` in a folder below the workspace is read the first time the agent reads or changes a file there, and its text comes with that tool result. A rule with a `paths:` list in its front matter (globs such as `src/**/*.ts`) arrives the same way, when a matching file is touched.
- **Imports:** `@path/to/file` in an instruction file brings that file in (relative to the file, `~/` or absolute; not inside code or HTML comments), at most five files deep. A project's import of a file outside the workspace is followed only after you allow it: the interface asks once per project.
- **Trust:** the project's files are repository content that steers the agent, so they are read only in a folder you trusted in the "Accessing workspace" question (or with `--load-context-files`). Trusting a folder covers the folders inside it up to the root of their git repository. A `--print` run reads them only in a folder trusted before. Your own `~/.beancode` files are always read.
- **Helpers** get the same files (and the auto-memory notes) unless their definition sets `omitBeancodeMd: true`.
- **Size:** files over 40,000 characters (or 5% of the model's window), or 120,000 together, are still read; `/status` warns about them (stderr in `--print`).
- **Auto-memory:** in a trusted folder the agent saves what is worth keeping with `remember` (and looks it up with `recall`). The notes are kept per project in `~/.beancode/projects/<project>/memory.db` (in `--state-dir` when you pass it), so they last between runs, and the newest are read at the start of each session. `/memory` turns it on or off and lists the notes; choose one to forget it.
- **Settings** (`settings.json`): `beancodeMdExcludes` (globs of instruction files never read), `autoMemoryEnabled` (default `true`), `theme` (`auto`, the default, follows the terminal's background as Claude Code does; `dark`; `light`). Variables: `BEANCODE_DISABLE_BEANCODE_MDS=1` reads no instruction file, `BEANCODE_DISABLE_AUTO_MEMORY=1` turns auto-memory off.

## Skills

A skill is a folder with a `SKILL.md`: front matter between `---` lines, then instructions the agent follows when the skill starts. They work like Claude Code's skills, in BeanCode's own folders. Start one with `/NAME TASK`, or let the agent start it with the `Skill` tool when a request fits its description.

- **Where**, first wins on a name clash: the built-in skills; yours in `~/.beancode/skills/NAME/SKILL.md` (every project); the project's `.beancode/skills/NAME/SKILL.md` in the workspace and the folders above it up to the root of the git repository, nearest first; command files `.beancode/commands/**/*.md` (named by path, `git/tidy.md` is `/git:tidy`) and `~/.beancode/commands`; last the workspace's older `skills/` folder (a warning asks you to move them). `.claude/skills` is not read: to use a Claude Code skill, copy it or link it into `~/.beancode/skills` (`ln -s ~/.claude/skills/NAME ~/.beancode/skills/NAME`). A skill in `.beancode/skills` of a folder below the workspace becomes available once the agent works on a file there.
- **Trust:** the project's skills (and the older folder) are read only in a trusted folder (or with `--load-context-files`), like `BEANCODE.md`. Yours are always read.
- **Name:** the folder name (the file name for a command). `name:` is only shown. `/skills` lists every skill with its file, the ones hidden by a skill of the same name, and files that could not be read.
- **Front matter:** `description` (and `when_to_use`, added to it in the agent's list; without a description the first paragraph is used), `argument-hint`, `arguments` (names for `$name`), `allowed-tools`, `disallowed-tools`, `disable-model-invocation: true` (only you can start it), `user-invocable: false` (only the agent can), `paths` (globs: offered only after a matching file was touched), `context: fork` with `agent` and `model` (runs in a helper agent). BeanCode's own `steps`, `advance`, `tools` (the only tools the run gets) and `triggers` still work. Multi-line values (`>`, `|`) and YAML lists are read; front matter that cannot be read is ignored with a warning.
- **Arguments:** `$ARGUMENTS` is what you typed after the name, `$0`, `$1` or `$ARGUMENTS[1]` one word of it (quotes keep words together), `\$` a plain dollar; with no placeholder the text follows on an `ARGUMENTS:` line. `${BEANCODE_SKILL_DIR}` (or `${CLAUDE_SKILL_DIR}`) is the skill's folder; `${BEANCODE_SESSION_ID}` and `${BEANCODE_PROJECT_DIR}` work too. The agent can read the files in a skill's folder, but not write them.
- **Commands first:** `` !`git status` `` (or a ```` ```! ```` block) runs before the agent reads the skill and is replaced by its output. Each command is asked about like `run_shell_command`; a refused or failing command, or no shell, stops the skill. What you typed can never add a command.
- **Permissions:** while a skill runs, `allowed-tools` lets those calls run without asking (rules like Claude Code's: `Write`, `Bash(git status:*)`, `Read(./docs/**)`, `WebFetch(domain:example.com)`; a compound command runs without asking only when every part matches). `disallowed-tools` takes tools away. When the agent itself starts a skill that has `allowed-tools`, `disallowed-tools`, `hooks` or `shell`, you are asked "Execute skill: NAME" first. `--allow "Skill(NAME)"` skips that question, `--disallowed "Skill(NAME)"` hides the skill from the agent (you can still type `/NAME`).
- **In the conversation:** a skill's instructions stay with your message for later messages and come back after `/compact`; the transcript and saved sessions show only your words. The agent's list of skills is kept to 1% of its window; the skills you use most keep their descriptions when it does not fit.
- **Variables:** `BEANCODE_DISABLE_SKILLS=1` reads only the built-in skills; `BEANCODE_SKILL_LISTING_BUDGET` sets the size of the agent's list in characters.

## Plugins

A plugin bundles skills, commands, helper agents, hooks and MCP servers, in the format of Claude Code: a folder with `.claude-plugin/plugin.json`, `skills/`, `commands/`, `agents/`, `hooks/hooks.json` and `.mcp.json`. Plugins come from marketplaces: a repository or folder with `.claude-plugin/marketplace.json` that lists them. A plugin written for Claude Code installs and runs without changes.

```bash
beancode plugin marketplace add anthropics/claude-plugins-official   # Anthropic's catalog (not added for you)
beancode plugin install telegram@claude-plugins-official
beancode plugin list
```

- **Marketplaces:** `beancode plugin marketplace add <source>` takes `owner/repo` (GitHub), a git URL (`owner/repo#branch` or `URL#branch` for a branch or tag), an https URL of a `marketplace.json`, or a folder; `--sparse <dir>...` checks out only some folders of a large repository. `marketplace list`, `marketplace update [name]` and `marketplace remove <name>` (which also uninstalls the plugins installed from it) do the rest. Private repositories work through your own git setup (SSH keys, credential helpers); git never asks for a password.
- **Plugins:** `install <name>@<marketplace>` (the marketplace can be left out when only one lists the name), `uninstall`, `enable`, `disable` (`disable -a` turns off every plugin), `update`, `list [--available]`, `details <plugin or folder>` (what it brings, and what BeanCode does not run) and `validate <path>`. A plugin whose hooks or MCP servers run commands shows them first and asks; `-y` answers yes, and is needed when stdin or stdout is not a terminal. Every command takes `--json`. In a session, `/plugin` opens the plugin screen of Claude Code: tabs Discover (Space to pick, `i` to install, Enter for a plugin's page and the scope to install it in, Ctrl+S to filter by marketplace, `/` to search), Installed (Space turns a plugin or one of its MCP servers off or on, `f` marks a favorite, Enter for its page: disable, update, uninstall), Built-in, Marketplaces (add, update, remove), Errors and Stats (the skills loaded, what each costs the system prompt, its tokens over 7 days and when it last ran). Discover also lists the Anthropic Directory, Claude Code's public catalog (read without signing in, a page at a time); its plugins install from the exact commit the directory lists. A plugin installed there is on at once; other changes apply when the screen closes (it runs `/reload-plugins`). `/plugin install …` and the other subcommands still work as text.
- **Scopes:** `--scope user` (default: every project, `~/.beancode/settings.json`), `project` (`.beancode/settings.json`, committed with the project) or `local` (`.beancode/settings.local.json`, yours in this project; BeanCode adds it to `.git/info/exclude`). The project and local scopes count only in a trusted folder. `enabledPlugins` turns a plugin on or off; local wins over project, project over yours. A marketplace the project's settings declare (`extraKnownMarketplaces`) and this machine lacks is offered when the interface opens.
- **When:** a change applies to the next session, or at once after `/reload-plugins`. Nothing updates by itself: run `marketplace update` or `update`.
- **What runs:** skills and commands as `/PLUGIN:NAME` (the agent can start them too), agents as `PLUGIN:NAME`, MCP servers as `plugin_PLUGIN_SERVER` (tools `mcp__plugin_PLUGIN_SERVER__TOOL`, asked about like any MCP tool; servers that are programs are stopped with the session), and command hooks for `PreToolUse`, `PostToolUse`, `PostToolUseFailure`, `UserPromptSubmit`, `SubagentStart`, `SubagentStop`, `SessionStart` and `Stop`. Hooks get the event as JSON on stdin and answer as in Claude Code (exit code 2 blocks with stderr as the reason; JSON on stdout can decide). `${CLAUDE_PLUGIN_ROOT}`, `${CLAUDE_PLUGIN_DATA}` and `${CLAUDE_PROJECT_DIR}` (also spelled `${BEANCODE_…}`) are filled in, and set as environment variables. A hook matcher `Bash` matches the shell.
- **Not run by BeanCode:** language servers (`lspServers`), output styles, themes, monitors and plugin options (`userConfig`); the rest of such a plugin still loads, and `details` lists what is left out. Hook types other than `command`, other hook events, and plugin sources `npm`, `archive` and `command` are not supported.
- **One session only:** `--plugin-dir <dir>` (repeatable) loads a plugin folder, or each plugin folder in it, without installing anything.
- **Claude Code's own plugins** (`~/.claude/plugins`) are not read: add the same marketplace to BeanCode and install them again. Each plugin has its own license; check it before you share BeanCode with a plugin.
- **Files:** `~/.beancode/plugins/` (or `$BEANCODE_CONFIG_DIR/plugins/`) holds `known_marketplaces.json`, `installed_plugins.json`, `marketplaces/` (copies of the marketplaces), `cache/MARKETPLACE/PLUGIN/VERSION/` (the installed plugins) and `data/ID/` (what plugins keep). Uninstalling the last scope deletes the cached copy and the data (`--keep-data` keeps the data). `BEANCODE_DISABLE_PLUGINS=1` turns off every installed plugin; `--plugin-dir` still loads.

## Helper agents and the task list

- The model starts helpers with the `Agent` tool: types `general-purpose` (also `general`), `Explore` and `Plan` (only list, search and read files), `research`, `files`, or an agent you defined. Each helper has an id (`agent-1`...).
  `SendMessage` continues a finished helper with its earlier context (kept in memory until you quit). Helpers never start other helpers and use the permission mode of the session.
- A helper started with `run_in_background` is reported to the model when it finishes (an `<agent-notification>` in its next message). If nothing is running, BeanCode starts a turn to tell the model.
- Agents are files `NAME.md` with `name`, `description`, optional `tools` (separated by `|`; none means every tool of the session except `Agent`), optional `model` and optional `omitBeancodeMd: true` (run without the instruction files).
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
- A project's `BEANCODE.md` files are read only in a folder you trust (or with `--load-context-files`), because they are repository content that can steer the agent. See "Instruction files".
- Shell commands run with secret-looking environment variables (such as `OPENAI_*`) removed.

## Where data is kept

| Path | Content |
|---|---|
| `~/.beancode/settings.json` | Model settings |
| `~/.beancode/projects/` | Saved conversations, per workspace (`--no-session-persistence` saves none) |
| `~/.beancode/agents/` | Your helper agents for every workspace (a project's own are in `<workspace>/.beancode/agents/`) |
| `~/.beancode/history.jsonl` | Prompt history |
| `<data folder>/beancode.db` | Scheduled jobs and linked sessions (the data folder is `--state-dir`, or a new temporary folder) |
| `~/.beancode/trusted-folders.json` | Folders you have trusted, and per project whether imports from outside it are allowed |
| `~/.beancode/BEANCODE.md`, `~/.beancode/rules/` | Your instructions for every project |
| `~/.beancode/projects/<project>/memory.db` | Auto-memory: the notes saved with `remember` (in `--state-dir` when given) |
| `~/.beancode/plugins/` | Marketplaces and installed plugins (see [Plugins](#plugins)) |
| `<workspace>/.beancode/settings.json`, `settings.local.json` | The project's and your local plugin settings (`enabledPlugins`, `extraKnownMarketplaces`) |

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
