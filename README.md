# BeanCode

A terminal coding agent and the .NET 10 library it is built on, for any OpenAI-compatible server (LM Studio, Ollama, vLLM,
OpenAI) or Apple Intelligence on macOS.

**Start with [BeanCode/README.md](BeanCode/README.md)**: installing, choosing a model, using it, and using it as a library
(including from a .NET MAUI app).

## Features

### Models

- Any OpenAI-compatible chat completions server: LM Studio, Ollama, vLLM, OpenAI and others.
- Apple Intelligence on the Mac itself (macOS 26 or later, macOS build): no server and no API key, with a small context window.
- Settings come from command line options, environment variables or `~/.beancode/settings.json`.
- Adapts to small context windows: with Apple Intelligence, tools are loaded only when needed, and `/init-compact` writes
  project instructions in a single model call.

### Terminal interface

- Interactive interface, one-shot `--print` mode, and piped input.
- `/` for commands and skills, `@` to insert a file path, `!` to run a shell command yourself.
- Tool output in full with `Ctrl+O`, a pinned task list, and `Esc` to interrupt.
- Light and dark themes that can follow the terminal's background.

### Working on your code

- Read, write and edit files; list and search them by name, text or regular expression.
- Run shell commands (turn off with `--no-shell`).
- Search the web (DuckDuckGo by default) and read web pages.
- Plan mode, a task list, and questions back to you when something important is missing.

### Permissions and safety

- Four approval modes: `default` (ask first), `auto-edit`, `plan` and `yolo`. `Shift+Tab` changes the mode.
- `--allow` and `--deny` per tool.
- Folder trust: a project's instruction files and skills are read only in a folder you trusted, or with
  `--load-context-files`.
- After content from outside (web, files, shell, MCP) is read, later actions with side effects ask again, unless you have
  already allowed them.
- Secret-looking environment variables are removed from shell commands.

[More on permissions](BeanCode/README.md#permissions-and-safety)

### Conversations

- Saved per folder: continue, resume, fork, name and export them as Markdown.
- `/compact` to summarize, `/rewind` to take back your last message, `/cost` for tokens and time.

### Project instructions and memory

- `BEANCODE.md` files for you and for each project, with rules per path and `@file` imports; `/init` writes the first one.
- Auto-memory: the agent saves notes in trusted folders and finds them again later; `/memory` shows and removes them.

[Instruction files and auto-memory](BeanCode/README.md#instruction-files-beancodemd-and-auto-memory)

### Skills and plugins

- Skills (`SKILL.md`) and custom commands, with arguments and their own tool permissions.
- Plugins and marketplaces in Claude Code's format, bringing skills, commands, agents, hooks and MCP servers.
- A plugin screen (`/plugin`) and `beancode plugin` commands to install and manage them.

A skill is a set of instructions the agent loads when a task calls for it. Start one with `/NAME TASK`, or just ask and let the
agent choose. These are built in:

| Skill | What it does |
|---|---|
| `/agent-creator` | Asks what a new helper agent should do, drafts its instructions and tools, and saves it after you approve |
| `/deep-research` | Searches the web, compares a few sources and answers with the list of URLs |
| `/ship` | Writes a one-page brief on a topic in three helper steps (research, write, check) and saves the files in `ship/` |
| `/skill-creator` | Turns a task you want to repeat into a new skill, and saves it after you approve |
| `/write-report` | Writes or revises a structured Markdown report and saves it to a file |

[Skills](BeanCode/README.md#skills) · [Plugins](BeanCode/README.md#plugins)

### Agents and automation

- Helper agents that work in their own context, in the foreground or background; you can define your own.
- Linked sessions: separate conversations that work on a task and report back.
- `/loop` to repeat a prompt and `/cron` to schedule one (pass `--state-dir` to keep schedules between runs).

[Helper agents](BeanCode/README.md#helper-agents-and-the-task-list) · [Linked sessions](BeanCode/README.md#linked-sessions)

### Scripting and embedding

- `text`, `json` and `stream-json` output, with documented exit codes.
- A .NET library (`AgentClient`) whose message stream is shaped like the Claude Agent SDK's, and a TypeScript SDK.
- Library hosts can add MCP servers (stdio, HTTP or in-process tools), hooks, their own approval callback and another search
  provider (Tavily, Brave, SearXNG). In the command line, MCP servers and hooks come from plugins.
- Apps that supply device actions can also offer PDF reading, merging and splitting, file sharing, notifications, reminders
  and email drafts.

[Use it as a library](BeanCode/README.md#use-it-as-a-library) · [In a .NET MAUI app](BeanCode/README.md#use-it-in-a-net-maui-app)

## Model providers

BeanCode works with many LLM services through one protocol, the OpenAI-compatible chat completions API. Point it at a server
with a base URL, a model name and, for a server that is not on your machine, an API key. On a Mac it can also use Apple
Intelligence.

| Provider | Base URL | API key |
|---|---|---|
| LM Studio | `http://localhost:1234/v1` (the default) | Not needed |
| Ollama | `http://localhost:11434/v1` | Not needed |
| vLLM | `http://localhost:8000/v1` | Not needed, unless your server asks for one |
| OpenAI | `https://api.openai.com/v1` | Required |
| OpenRouter | `https://openrouter.ai/api/v1` | Required |
| Apple Intelligence | None: `--model apple-intelligence` (macOS build) | Not needed |

The URLs above are each product's usual address; change the host or port if yours differs. Other services with an
OpenAI-compatible endpoint are set up the same way. The model you choose needs to support tool calling to work with files and
commands. APIs of another shape, such as the native Anthropic or Gemini APIs, are not supported by the `beancode` command.

Pick a provider for one run:

```bash
beancode --base-url http://localhost:11434/v1 --model gpt-oss:20b
```

Or with environment variables:

```bash
export OPENAI_BASE_URL=https://api.openai.com/v1
export OPENAI_MODEL=<model-name>
export OPENAI_API_KEY=<your-key>
beancode
```

`OPENAI_API_KEY` goes to whichever base URL is in use, so unset it, or pass `--api-key`, before pointing at another server.
To keep a default, put `provider`, `baseUrl` and `model` in `~/.beancode/settings.json`: see
[Choose a model](BeanCode/README.md#choose-a-model).

In the library, `AgentModels.FirstAvailable` takes several models in order of preference, and `ChatClient` accepts any
`Microsoft.Extensions.AI` `IChatClient`, so an app can bring a client for another API.

## Apple Intelligence

BeanCode can run on Apple's on-device model, so it needs no server and no API key.

**You need** an Apple silicon Mac on macOS 26 or later with Apple Intelligence turned on, and the Apple Intelligence edition of
BeanCode. The portable build uses OpenAI-compatible servers only.

**Get the edition** in one of these ways. Building it needs a Mac with Xcode and the .NET `macos` workload
(`dotnet workload install macos`).

- **macOS installer:** the `.pkg` from [`BeanCode.Installation`](BeanCode.Installation/README.md) includes it, unless it was
  built with `--skip-apple-app`.
- **npm packages:** those built on a Mac include it for Apple silicon, and `beancode` runs it on macOS 26 or later.
- **From source:**

```bash
cd BeanCode
dotnet build BeanCode.Cli -c Release -p:BeanCodeMacOSBuild=true
```

**Use it** by leaving the model unset, or by naming it:

```bash
beancode --model apple-intelligence
```

**What is different** with its small context window (about 4K tokens):

- Tools are loaded only when needed.
- `/init` runs the shorter `/init-compact`.
- One linked session works at a time, and helper agents use the same model.

Expect it to suit short, focused tasks; for larger work, use a server with a bigger context window.

Apps built on the library can use it on macOS, iOS and Mac Catalyst 26 or later. It comes from
`Microsoft.Maui.Essentials.AI`, which is a preview package.

## Commands

Type these in the interactive interface. `/help` lists them, and `/NAME TASK` runs a skill or a custom command.

| Command | What it does |
|---|---|
| `/help` | List the commands |
| `/status` | Show the model, workspace, permission mode and connected MCP servers |
| `/cost` | Show the tokens and time used in this session |
| `/exit`, `/quit` | Leave |

**Conversation**

| Command | What it does |
|---|---|
| `/clear`, `/new` | Start a new conversation |
| `/compact` | Summarize the conversation to free context |
| `/rewind` | Take back your last message and the answer to it |
| `/save NAME` | Name this conversation |
| `/resume` | Open a saved conversation |
| `/export` | Save this conversation as a Markdown file in the workspace |
| `/sessions` | List saved conversations and linked sessions; show, stop or resume a linked session |

**Project and settings**

| Command | What it does |
|---|---|
| `/init` | Study the project and write `BEANCODE.md` |
| `/init-compact` | Write a short `BEANCODE.md`, for models with a small context window |
| `/memory` | Open instruction files, turn auto-memory on or off, and see or forget its notes |
| `/permissions` | Show or set the permission mode |

**Skills, agents and plugins**

| Command | What it does |
|---|---|
| `/skills` | List skills; show, add or delete one |
| `/agents` | List helper agents; create, edit, show or delete one |
| `/mcp` | Show which MCP servers connected and what tools they give |
| `/plugin` | Open the plugin screen: discover, install and manage plugins |
| `/reload-plugins` | Apply plugin changes to the current session |

**Tasks and automation**

| Command | What it does |
|---|---|
| `/tasks` | Show or clear the task list |
| `/loop 5m PROMPT` | Repeat a prompt every 5 minutes; without an interval, the agent decides when |
| `/cron` | List, add or delete scheduled prompts |
| `/jobs` | List or stop background jobs |
| `/tool NAME {JSON}` | Call one tool directly, without the model |

From your shell, `beancode plugin` manages plugins: `marketplace add`, `list`, `update` and `remove`; `install`, `uninstall`,
`enable`, `disable`, `list`, `update`, `details` and `validate`. `beancode plugin --help` explains each, and
`beancode --help` lists the command line options.

## What is here

| Folder | What |
|---|---|
| [`BeanCode`](BeanCode/README.md) | The product (`BeanCode.sln`): command line, shell tool and harness library |
| `BeanCode.Tests` | Its xUnit tests |
| [`BeanCode.Distribution`](BeanCode.Distribution/README.md) | npm packages and the [TypeScript SDK](BeanCode.Distribution/packages/sdk/README.md) |
| [`BeanCode.Installation`](BeanCode.Installation/README.md) | The macOS `.pkg` installer |

## Build and test

You need the .NET 10 SDK. No model server is needed for the tests.

```bash
cd BeanCode
dotnet test ../BeanCode.Tests/BeanCode.Tests.csproj -p:BeanCodeCliBuild=true
```

## License

[MIT](LICENSE)
