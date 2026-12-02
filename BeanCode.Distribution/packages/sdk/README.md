# @beancode/sdk

BeanCode is a coding agent for your terminal. This package gives you both:

- the **`beancode`** command: an interactive agent in your terminal, and `beancode --print "…"` for one-shot answers;
- the **TypeScript SDK**: `query()` runs the same agent from your code and streams its messages.

No .NET install is needed: npm installs a self-contained program for your platform (macOS arm64/x64, Linux x64/arm64, Windows x64).

```bash
npm install -g @beancode/sdk      # the command
npm install @beancode/sdk         # the SDK in a project
```

## Model

BeanCode talks to any OpenAI-compatible chat completions server (LM Studio, Ollama, vLLM, OpenAI, OpenRouter…). Give it with
options, the environment (`OPENAI_BASE_URL`, `OPENAI_MODEL`, `OPENAI_API_KEY`) or `~/.beancode/settings.json`:

```json
{ "provider": "openai-compatible", "baseUrl": "http://localhost:11434/v1", "model": "gpt-oss:20b" }
```

## The command

```bash
cd my-project
beancode                      # interactive: trust the folder once, then chat
beancode "fix the failing test"
beancode --print "summarize README.md"
beancode --help
```

## The SDK

```ts
import { query } from "@beancode/sdk";

for await (const message of query({
  prompt: "Add input validation to src/form.ts",
  options: {
    model: "gpt-oss:20b",
    baseUrl: "http://localhost:11434/v1",
    canUseTool: async (tool, input) => ({ behavior: "allow" }),   // or ask your user
    includePartialMessages: true,
  },
})) {
  if (message.type === "stream_event" && message.event.delta.type === "text_delta") process.stdout.write(message.event.delta.text);
  if (message.type === "result") console.log("\n", message.subtype, message.num_turns, "model calls");
}
```

- **Messages:** `system` (init), `assistant` (text, thinking, tool_use), `user` (tool_result), `stream_event`, `tool_progress` and `result` (always the last one of a turn).
- **Approvals:** tool calls that need approval go to `canUseTool`; without it they are declined. Use `permissionMode: "acceptEdits"` or `allowedTools` to let some run without asking.
- **Multi-turn:** pass an async iterable of `{ type: "user", message: { role: "user", content } }` as `prompt`.
- **Steering:** `await q.interrupt()`, `await q.setPermissionMode("plan")`, `q.close()`, or `options.abortController`.

The wire protocol is documented in `protocol/stream-json.md` of the BeanCode repository.
