# BeanCode stream-json protocol

How `@beancode/sdk` drives `BeanCode.Cli`. The SDK starts the program with

```
beancode --input-format stream-json --output-format stream-json [--include-partial-messages] [options]
```

and both sides then exchange **one JSON object per line** (UTF-8, `\n`-terminated). The shapes follow the Claude Agent SDK's
messages, so code written against one reads naturally against the other.

The session stays open until stdin closes **and** every queued user message has its `result`. The SDK keeps stdin open until then,
because permission requests are answered over it.

## SDK → CLI (stdin)

| `type` | Meaning |
|---|---|
| `user` | `{"type":"user","message":{"role":"user","content":"…"}}`. Each one is a turn of the same conversation; they queue while one runs. `content` may also be an array of `{"type":"text","text":…}` blocks. A leading `/` runs a slash command. |
| `control_request` | `{"type":"control_request","request_id":"sdk_1","request":{…}}` with `subtype` `interrupt` (stop the current turn) or `set_permission_mode` (`mode`: `default` \| `acceptEdits` \| `plan` \| `bypassPermissions`). Answered with a `control_response`. |
| `control_response` | The answer to a CLI request: `{"type":"control_response","response":{"subtype":"success","request_id":"req_1","response":{…}}}`, or `"subtype":"error"`. |

## CLI → SDK (stdout)

| `type` | Meaning |
|---|---|
| `system` | `subtype` `init` first in each turn (session id, model, cwd, permission mode, tools, `slash_commands` (commands and the skills the user may start with `/name`), `skills` (the skills the model can start with the `Skill` tool), `plugins` (the plugins that are on: `name`, `path`, `source` as `NAME@MARKETPLACE` or `NAME@inline`, and `version` when it has one), MCP servers); then `plan`, `compact_boundary`, `model_switched`, `command`, `answer_reset`, `error`. |
| `assistant` | `message.content`: `text`, `thinking` and `tool_use` (`id`, `name`, `input`, `description`) blocks. |
| `user` | `message.content`: `tool_result` blocks (`tool_use_id`, `content` (first 600 chars), `is_error`, `tool_name`, `error`, `declined`, `duration_ms`). |
| `stream_event` | With `--include-partial-messages`: `event.delta` is `{"type":"text_delta","text"}` or `{"type":"thinking_delta","thinking"}`. |
| `tool_progress` | A running tool's progress line (`waiting_for_user` while it waits for an approval or answer). |
| `result` | Ends every turn: `subtype` (`success`, `interrupted`, `error_max_turns`, `error_during_execution`, `error_max_duration`, `error_repeated_call`), `is_error`, `result` (the whole answer), `num_turns`, `duration_ms`, `usage`, `total_cost_usd`, `stop_reason`, `tool_calls`, `errors`, `permission_denials`. |
| `control_request` | The CLI asks the SDK; see below. |
| `control_response` | The answer to an SDK `control_request`. |

### CLI requests

**`can_use_tool`**: a tool call needs approval.

```json
{"type":"control_request","request_id":"req_1","request":{"subtype":"can_use_tool","tool_name":"Edit","input":{…},
 "tool_use_id":"call_1","title":"Allow Edit?","detail":"…","reason":"tool changes things"}}
```

Answer `{"behavior":"allow"}` (optionally `"updatedInput":{…}`, `"alwaysAllow":true`) or
`{"behavior":"deny","message":"why","interrupt":false}`. Without an answer (stdin closed) the call is declined.

**`ask_user`**: the agent asks a question (AskUserQuestion): `{"subtype":"ask_user","question":"…","choices":["…"]|null}`.
Answer `{"answer":"…"}`, or `{"answer":null}` to decline.

## Other output formats

- `--output-format json`: one `result` object when the prompt is answered.
- `--output-format stream-json` with text input: the messages above for one prompt (from the arguments or stdin), then exit.
