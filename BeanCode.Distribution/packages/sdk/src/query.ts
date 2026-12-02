import { spawn, type ChildProcessWithoutNullStreams } from "node:child_process";
import { createInterface } from "node:readline";
import { findBinary } from "./binary.js";
import type { Options, PermissionMode, PermissionResult, SDKMessage, SDKUserMessageInput } from "./types.js";

/** The running query: read it with `for await`, and steer it while it runs. */
export interface Query extends AsyncGenerator<SDKMessage, void> {
  /** Stops the current answer; the stream then ends that turn with a `result` of subtype "interrupted". */
  interrupt(): Promise<void>;
  /** Changes the permission mode for the next tool calls. */
  setPermissionMode(mode: PermissionMode): Promise<void>;
  /** Ends the session and the program at once. */
  close(): void;
}

/** The command-line arguments for the options (the prompt itself goes over stdin). */
export function buildArgs(options: Options): string[] {
  const args = ["--input-format", "stream-json", "--output-format", "stream-json"];
  const add = (flag: string, value: string | number | undefined) => {
    if (value !== undefined && value !== "") args.push(flag, String(value));
  };
  add("--model", options.model);
  add("--base-url", options.baseUrl);
  add("--workspace", options.cwd);
  add("--max-turns", options.maxTurns);
  add("--context-tokens", options.contextTokens);
  add("--resume", options.resume);
  add("--state-dir", options.stateDir);
  const modes: Record<PermissionMode, string> = { default: "default", acceptEdits: "auto-edit", plan: "plan", bypassPermissions: "yolo" };
  if (options.permissionMode) add("--approval-mode", modes[options.permissionMode]);
  for (const tool of options.allowedTools ?? []) add("--allow", tool);
  for (const tool of options.disallowedTools ?? []) add("--deny", tool);
  if (options.continue) args.push("--continue");
  if (options.forkSession) args.push("--fork-session");
  if (options.persistSession === false) args.push("--no-session-persistence");
  if (options.noShell) args.push("--no-shell");
  if (options.loadContextFiles) args.push("--load-context-files");
  if (options.includePartialMessages) args.push("--include-partial-messages");
  args.push(...(options.extraArgs ?? []));
  return args;
}

function userMessage(text: string): SDKUserMessageInput {
  return { type: "user", message: { role: "user", content: text } };
}

/**
 * Runs BeanCode on a prompt and yields its messages: `system` (init first), `assistant` (text and tool calls), `user` (tool results),
 * `stream_event` (with includePartialMessages) and a `result` that ends each turn.
 *
 * With a string prompt the session ends after that turn. With an async iterable of user messages, each one is a turn of the same
 * conversation, and the session ends when the iterable ends and every turn has its result.
 *
 * ```ts
 * for await (const message of query({ prompt: "Explain src/app.ts", options: { model: "gpt-oss:20b" } })) {
 *   if (message.type === "result") console.log(message.result);
 * }
 * ```
 */
export function query({ prompt, options = {} }: { prompt: string | AsyncIterable<SDKUserMessageInput>; options?: Options }): Query {
  // An "abort" listener never fires on a signal that is already aborted, so check before starting the program.
  if (options.abortController?.signal.aborted) return abortedQuery(options.abortController.signal.reason);
  const binary = findBinary(options.executable);
  const env: Record<string, string | undefined> = { ...process.env, ...options.env };
  if (options.apiKey) env.OPENAI_API_KEY = options.apiKey;
  // The macOS app build starts in its bundle and goes back to PWD: make PWD the folder the agent works in.
  env.PWD = options.cwd ?? process.cwd();
  const child: ChildProcessWithoutNullStreams = spawn(binary, buildArgs(options), {
    cwd: options.cwd ?? process.cwd(),
    env,
    stdio: ["pipe", "pipe", "pipe"],
    windowsHide: true,
  });

  // Messages read from the program wait here until the caller asks for them.
  const buffer: SDKMessage[] = [];
  let wake: (() => void) | null = null;
  let finished = false;
  let failure: Error | null = null;
  let killed = false; // this process stopped the program, so its exit is not a failure
  const kill = () => {
    killed = true;
    child.kill();
  };
  const notify = () => {
    const w = wake;
    wake = null;
    w?.();
  };

  let sent = 0; // user messages written
  let results = 0; // results read
  let inputDone = false; // no more user messages will come
  let stdinOpen = true;
  const abort = new AbortController();
  const pendingControl = new Map<string, (ok: boolean) => void>();
  let nextRequest = 0;
  let stderrTail = "";

  const write = (message: unknown) => {
    if (stdinOpen && !child.stdin.destroyed) child.stdin.write(JSON.stringify(message) + "\n");
  };
  // stdin stays open until every turn is answered: permission requests are answered on it.
  const maybeEnd = () => {
    if (inputDone && results >= sent && stdinOpen) {
      stdinOpen = false;
      child.stdin.end();
    }
  };

  const respond = (requestId: string, response: unknown) =>
    write({ type: "control_response", response: { subtype: "success", request_id: requestId, response } });

  const handleControl = async (requestId: string, request: Record<string, any>) => {
    try {
      if (request.subtype === "can_use_tool") {
        let result: PermissionResult;
        if (options.canUseTool) {
          result = await options.canUseTool(request.tool_name, request.input ?? {}, {
            signal: abort.signal,
            toolUseId: request.tool_use_id,
            title: request.title ?? "",
            detail: request.detail ?? "",
            reason: request.reason,
          });
        } else {
          result = { behavior: "deny", message: "No canUseTool callback was given to the BeanCode SDK, so tools that need approval are declined." };
        }
        respond(requestId, result);
      } else if (request.subtype === "ask_user") {
        const answer = options.onAskUser ? await options.onAskUser(request.question, request.choices ?? null, { signal: abort.signal }) : null;
        respond(requestId, { answer });
      } else {
        write({ type: "control_response", response: { subtype: "error", request_id: requestId, error: `unsupported request ${request.subtype}` } });
      }
    } catch (error) {
      write({ type: "control_response", response: { subtype: "error", request_id: requestId, error: String(error) } });
    }
  };

  createInterface({ input: child.stdout }).on("line", (line) => {
    if (!line.trim()) return;
    let message: any;
    try {
      message = JSON.parse(line);
    } catch {
      options.stderr?.(line + "\n");
      return;
    }
    if (message.type === "control_request") {
      void handleControl(message.request_id, message.request ?? {});
      return;
    }
    if (message.type === "control_response") {
      const id = message.response?.request_id;
      pendingControl.get(id)?.(message.response?.subtype === "success");
      pendingControl.delete(id);
      return;
    }
    buffer.push(message as SDKMessage);
    if (message.type === "result") {
      results++;
      maybeEnd();
    }
    notify();
  });

  child.stderr.setEncoding("utf8");
  child.stderr.on("data", (data: string) => {
    stderrTail = (stderrTail + data).slice(-4000);
    options.stderr?.(data);
  });
  child.on("error", (error) => {
    failure = error;
    finished = true;
    notify();
  });
  child.on("close", (code, signal) => {
    // A non-zero exit or a signal is a failure while a turn is unanswered or more turns may still come.
    const unanswered = !inputDone || results === 0 || results < sent;
    if (code !== 0 && unanswered && !killed && !failure) {
      const how = signal ? `was stopped by ${signal}` : `exited with code ${code}`;
      failure = new Error(`BeanCode ${how}${stderrTail ? ": " + stderrTail.trim() : ""}`);
    }
    finished = true;
    abort.abort();
    for (const settle of pendingControl.values()) settle(false);
    pendingControl.clear();
    notify();
  });

  // Feed the prompt.
  if (typeof prompt === "string") {
    write(userMessage(prompt));
    sent = 1;
    inputDone = true;
  } else {
    void (async () => {
      try {
        for await (const message of prompt) {
          sent++;
          write(message);
        }
      } catch (error) {
        // Hand the error to whoever is reading the query; unhandled, it would end the host process.
        failure ??= error instanceof Error ? error : new Error(String(error));
        kill();
      } finally {
        inputDone = true;
        maybeEnd();
      }
    })();
  }

  const control = (request: Record<string, unknown>) =>
    new Promise<void>((resolve, reject) => {
      if (finished) return resolve();
      const id = `sdk_${++nextRequest}`;
      pendingControl.set(id, (ok) => (ok ? resolve() : reject(new Error(`BeanCode did not accept ${String(request.subtype)}`))));
      write({ type: "control_request", request_id: id, request });
    });

  const onAbort = () => {
    void control({ subtype: "interrupt" }).catch(() => undefined);
    inputDone = true;
    setTimeout(() => {
      if (!finished) kill();
    }, 3000).unref();
  };
  options.abortController?.signal.addEventListener("abort", onAbort, { once: true });

  async function* messages(): AsyncGenerator<SDKMessage, void> {
    try {
      while (true) {
        if (buffer.length > 0) {
          yield buffer.shift()!;
          continue;
        }
        if (finished) break;
        await new Promise<void>((resolve) => (wake = resolve));
      }
      if (failure) throw failure;
    } finally {
      options.abortController?.signal.removeEventListener("abort", onAbort);
      if (!finished) kill();
    }
  }

  const generator = messages() as Query;
  generator.interrupt = () => control({ subtype: "interrupt" });
  generator.setPermissionMode = (mode) => control({ subtype: "set_permission_mode", mode });
  generator.close = () => {
    stdinOpen = false;
    kill();
  };
  return generator;
}

/** The query for a signal that was aborted before the call: nothing is started, and reading it throws the abort reason. */
function abortedQuery(reason: unknown): Query {
  async function* messages(): AsyncGenerator<SDKMessage, void> {
    throw reason;
  }
  const generator = messages() as Query;
  generator.interrupt = async () => {};
  generator.setPermissionMode = async () => {};
  generator.close = () => {};
  return generator;
}
