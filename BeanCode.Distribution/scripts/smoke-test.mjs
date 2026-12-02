// Installs the packed packages into a fresh project, the way a user would, and checks them end to end against a fake model server:
//   1. `npx beancode --version` runs the platform program through the SDK's launcher;
//   2. `beancode --print` answers a prompt;
//   3. query() streams messages, asks canUseTool before an edit, and the edit lands.
// Needs: npm run build:sdk, build-binaries --current, pack-platforms --current.
import { execFile, execFileSync, spawnSync } from "node:child_process";
import { promisify } from "node:util";
import { mkdtempSync, readFileSync, writeFileSync } from "node:fs";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { currentPlatform, outDir, sdkDir, sdkPackage } from "./lib.mjs";

const platform = currentPlatform();
if (!platform) throw new Error(`no package for ${process.platform}-${process.arch}`);
const version = sdkPackage().version;
const npm = process.platform === "win32" ? "npm.cmd" : "npm";
const npx = process.platform === "win32" ? "npx.cmd" : "npx";
// The fake server runs in this process: anything that talks to it must not block the event loop.
const run = (file, args, options) =>
  promisify(execFile)(file, args, { encoding: "utf8", shell: process.platform === "win32", ...options }).catch((e) => e);
const check = (ok, what) => {
  if (!ok) {
    console.error(`✗ ${what}`);
    process.exit(1);
  }
  console.log(`✓ ${what}`);
};

// ---- a fake OpenAI-compatible server: an Edit call, then a text answer
let calls = 0;
const chunk = (delta, finish = null) =>
  `data: ${JSON.stringify({ id: "x", object: "chat.completion.chunk", model: "fake", choices: [{ index: 0, delta, finish_reason: finish }] })}\n\n`;
const server = createServer((req, res) => {
  req.resume();
  req.on("end", () => {
    calls++;
    res.writeHead(200, { "Content-Type": "text/event-stream" });
    const n = calls;
    const isEdit = n === 2;
    if (isEdit) {
      const args = JSON.stringify({ file_path: "notes.txt", old_string: "draft", new_string: "final" });
      res.write(chunk({ role: "assistant", tool_calls: [{ index: 0, id: "call_1", type: "function", function: { name: "Edit", arguments: args } }] }));
      res.write(chunk({}, "tool_calls"));
    } else {
      res.write(chunk({ role: "assistant", content: "" }));
      for (const piece of ["All ", "done ", "here."]) res.write(chunk({ content: piece }));
      res.write(chunk({}, "stop"));
    }
    res.end("data: [DONE]\n\n");
  });
});
await new Promise((resolve) => server.listen(0, "127.0.0.1", resolve));
const baseUrl = `http://127.0.0.1:${server.address().port}/v1`;

try {
  // ---- install the tarballs into a new project
  const work = mkdtempSync(join(tmpdir(), "beancode-smoke-"));
  const pack = (folder) => execFileSync(npm, ["pack", "--pack-destination", work], { cwd: folder, encoding: "utf8" }).trim().split("\n").pop();
  const platformTgz = join(work, pack(join(outDir, `cli-${platform.os}-${platform.cpu}`)));
  const sdkTgz = join(work, pack(sdkDir));
  const project = join(work, "app");
  execFileSync("mkdir", ["-p", project]);
  writeFileSync(join(project, "package.json"), JSON.stringify({ name: "smoke-app", private: true, type: "module" }));
  const install = spawnSync(npm, ["install", platformTgz, sdkTgz, "--no-audit", "--no-fund"], { cwd: project, encoding: "utf8" });
  check(install.status === 0, `npm install of both tarballs${install.status === 0 ? "" : ": " + install.stderr}`);

  // ---- 1. the command
  const shown = execFileSync(npx, ["beancode", "--version"], { cwd: project, encoding: "utf8" }).trim();
  check(shown === version, `npx beancode --version prints ${version} (got "${shown}")`);

  // ---- 2. a one-shot answer
  const env = { ...process.env, OPENAI_BASE_URL: baseUrl, OPENAI_MODEL: "fake", HOME: work, USERPROFILE: work };
  const printed = (await run(npx, ["beancode", "--print", "say hi"], { cwd: project, env })).stdout?.trim();
  check(printed === "All done here.", `beancode --print answers ("${printed}")`);

  // ---- 3. the SDK
  writeFileSync(join(project, "notes.txt"), "draft\n");
  writeFileSync(
    join(project, "run.mjs"),
    `import { query } from "@beancode/sdk";
const asked = [];
const types = [];
let result;
for await (const m of query({
  prompt: "finish the notes",
  options: {
    model: "fake",
    baseUrl: ${JSON.stringify(baseUrl)},
    noShell: true,
    includePartialMessages: true,
    canUseTool: async (tool, input) => { asked.push(tool + ":" + input.file_path); return { behavior: "allow" }; },
  },
})) {
  types.push(m.type);
  if (m.type === "result") result = m;
}
console.log(JSON.stringify({ asked, types: [...new Set(types)], result: result?.result, isError: result?.is_error }));
`,
  );
  const ran = await run(process.execPath, ["run.mjs"], { cwd: project, env: { ...env, OPENAI_BASE_URL: "", OPENAI_MODEL: "" } });
  if (ran.code) console.error(ran.stderr);
  const outcome = JSON.parse(ran.stdout.trim().split("\n").pop());
  check(outcome.asked.join() === "Edit:notes.txt", `canUseTool was asked for the edit (${outcome.asked.join()})`);
  check(["system", "assistant", "user", "stream_event", "result"].every((t) => outcome.types.includes(t)), `message types ${outcome.types.join(", ")}`);
  check(outcome.result === "All done here." && outcome.isError === false, `result "${outcome.result}"`);
  check(readFileSync(join(project, "notes.txt"), "utf8") === "final\n", "the edit was applied");
  console.log(`\nSmoke test passed in ${work}`);
} finally {
  server.close();
}
