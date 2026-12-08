/**
 * The messages and options of the BeanCode SDK. The messages are the lines BeanCode.Cli writes with
 * `--output-format stream-json` (see protocol/stream-json.md); their shape follows the Claude Agent SDK.
 */

export type PermissionMode = "default" | "acceptEdits" | "plan" | "bypassPermissions";

// ---------------------------------------------------------------- content blocks

export interface TextBlock {
  type: "text";
  text: string;
}

export interface ThinkingBlock {
  type: "thinking";
  thinking: string;
}

export interface ToolUseBlock {
  type: "tool_use";
  id: string;
  name: string;
  input: Record<string, unknown>;
  /** One line saying what the call does, for a UI ("Reading file src/app.ts"). */
  description?: string;
}

export interface ToolResultBlock {
  type: "tool_result";
  tool_use_id: string;
  /** The result, or its first 600 characters when it is long. */
  content: string;
  is_error: boolean;
  tool_name?: string;
  error?: string | null;
  /** The user or the permission callback refused the call. */
  declined?: boolean;
  duration_ms?: number;
}

export type ContentBlock = TextBlock | ThinkingBlock | ToolUseBlock | ToolResultBlock;

// ---------------------------------------------------------------- messages

export interface SDKSystemInitMessage {
  type: "system";
  subtype: "init";
  session_id: string;
  model: string;
  cwd: string;
  permission_mode: PermissionMode;
  tools: string[];
  slash_commands: string[];
  /** Skills the model can start with the Skill tool (not the ones only the user may start with /name). */
  skills: string[];
  /** The plugins that are on: `source` is `NAME@MARKETPLACE`, or `NAME@inline` for one loaded with --plugin-dir. */
  plugins: { name: string; path: string; source: string; version?: string }[];
  mcp_servers: { name: string; status: "connected" | "failed"; tool_count: number; error?: string | null }[];
}

export interface SDKSystemOtherMessage {
  type: "system";
  subtype: "plan" | "compact_boundary" | "model_switched" | "command" | "answer_reset" | "error";
  session_id?: string;
  [key: string]: unknown;
}

export type SDKSystemMessage = SDKSystemInitMessage | SDKSystemOtherMessage;

export interface SDKAssistantMessage {
  type: "assistant";
  session_id: string;
  message: { role: "assistant"; model?: string | null; content: ContentBlock[] };
}

export interface SDKUserMessage {
  type: "user";
  session_id: string;
  message: { role: "user"; content: ToolResultBlock[] };
}

export interface SDKPartialAssistantMessage {
  type: "stream_event";
  session_id: string;
  event: {
    type: "content_block_delta";
    delta: { type: "text_delta"; text: string } | { type: "thinking_delta"; thinking: string };
  };
}

export interface SDKToolProgressMessage {
  type: "tool_progress";
  session_id: string;
  tool_use_id: string;
  tool_name: string;
  message: string;
  waiting_for_user: boolean;
  elapsed_time_seconds: number;
}

export interface SDKResultMessage {
  type: "result";
  subtype: "success" | "error_max_turns" | "error_during_execution" | "error_max_duration" | "interrupted" | "error_repeated_call";
  is_error: boolean;
  /** The whole answer (what was written so far when the query failed or stopped). */
  result: string;
  session_id: string;
  num_turns: number;
  duration_ms: number;
  total_cost_usd: number | null;
  usage: { input_tokens: number | null; output_tokens: number | null } | null;
  stop_reason: string | null;
  tool_calls: number;
  errors: string[];
  permission_denials: { tool_name: string; tool_use_id: string; tool_input: Record<string, unknown> }[];
}

export type SDKMessage =
  | SDKSystemMessage
  | SDKAssistantMessage
  | SDKUserMessage
  | SDKPartialAssistantMessage
  | SDKToolProgressMessage
  | SDKResultMessage;

/** A message the caller sends when the prompt is a stream (multi-turn input). */
export interface SDKUserMessageInput {
  type: "user";
  message: { role: "user"; content: string | { type: "text"; text: string }[] };
}

// ---------------------------------------------------------------- permissions and questions

export type PermissionResult =
  | { behavior: "allow"; updatedInput?: Record<string, unknown>; alwaysAllow?: boolean }
  | { behavior: "deny"; message?: string; interrupt?: boolean };

export interface CanUseToolContext {
  signal: AbortSignal;
  toolUseId: string;
  /** A short question for a dialog, for example "Allow Edit?". */
  title: string;
  /** The arguments as readable text. */
  detail: string;
  /** Why approval is needed, when there is a reason besides the mode's rule. */
  reason?: string | null;
}

export type CanUseTool = (toolName: string, input: Record<string, unknown>, context: CanUseToolContext) => Promise<PermissionResult>;

/** AskUserQuestion: return the answer, or null to decline. */
export type OnAskUser = (question: string, choices: string[] | null, context: { signal: AbortSignal }) => Promise<string | null>;

// ---------------------------------------------------------------- options

export interface Options {
  /** The folder the agent works in. Default: process.cwd(). */
  cwd?: string;
  /** Model id on the OpenAI-compatible server. Default: OPENAI_MODEL or ~/.beancode/settings.json. */
  model?: string;
  /** OpenAI-compatible base URL. Default: OPENAI_BASE_URL, the settings file, or http://localhost:1234/v1. */
  baseUrl?: string;
  /** API key. It is passed to the program in OPENAI_API_KEY, never on its command line. */
  apiKey?: string;
  permissionMode?: PermissionMode;
  /** Tools that run without asking: "Write", "Edit", "run_shell_command", "mcp__server__*". */
  allowedTools?: string[];
  /** Tools the agent is not offered. */
  disallowedTools?: string[];
  maxTurns?: number;
  /** The model's context window, for keeping the history inside it. */
  contextTokens?: number;
  /** Continue a saved conversation of this folder. */
  resume?: string;
  /** Continue the most recent conversation of this folder. */
  continue?: boolean;
  /** With resume/continue: keep going under a new session id. */
  forkSession?: boolean;
  /** Save nothing for this run. */
  persistSession?: boolean;
  /** Do not offer run_shell_command. */
  noShell?: boolean;
  /** Add <cwd>/BEANCODE.md to the system prompt. */
  loadContextFiles?: boolean;
  /** Where notes, schedules and the session are kept. */
  stateDir?: string;
  /** Also yield `stream_event` messages while the answer is written. */
  includePartialMessages?: boolean;
  /** Decide each tool call that needs approval. Without it such calls are declined. */
  canUseTool?: CanUseTool;
  onAskUser?: OnAskUser;
  /** Stops the query (the program is told to interrupt, then it exits). */
  abortController?: AbortController;
  /** Extra environment variables for the program. */
  env?: Record<string, string | undefined>;
  /** The program to run instead of the one installed for this platform (also BEANCODE_CLI_PATH). */
  executable?: string;
  /** Extra command-line arguments. */
  extraArgs?: string[];
  /** Receives the program's stderr. */
  stderr?: (data: string) => void;
}
