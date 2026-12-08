#!/usr/bin/env node
// BeanCode test kit: installs BeanCode on this machine from the .tgz files next to this script (no npm publish needed) and checks it.
//
//   node install.mjs              install globally, then check `beancode` against a built-in fake model (no real model needed)
//   node install.mjs --no-check   install only
//   node install.mjs --check      check an existing install only
//   node install.mjs --uninstall  remove it
//
// Needs Node.js 18+ and npm. Nothing else (no .NET).
import { execFile } from "node:child_process";
import { existsSync, mkdtempSync, readdirSync, readFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { createServer } from "node:http";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";

const args = process.argv.slice(2);
// The tarballs: next to this script, or in the folder given with --from.
const here = args.includes("--from") ? args[args.indexOf("--from") + 1] : dirname(fileURLToPath(import.meta.url));
const win = process.platform === "win32";
const npm = win ? "npm.cmd" : "npm";
const sh = (file, argv, options = {}) =>
  promisify(execFile)(file, argv, { encoding: "utf8", shell: win, maxBuffer: 1 << 24, ...options });
const ok = (text) => console.log(`\x1b[32m✓\x1b[0m ${text}`);
const fail = (text) => {
  console.error(`\x1b[31m✗ ${text}\x1b[0m`);
  process.exit(1);
};

// npm's global folder. Read from the config npm itself uses; npm's own output hides path parts that look like secrets (UUIDs).
async function globalPrefix() {
  const fromEnv = process.env.npm_config_prefix || process.env.NPM_CONFIG_PREFIX;
  if (fromEnv) return fromEnv;
  const { stdout } = await sh(npm, ["prefix", "-g"]);
  const prefix = stdout.trim();
  return prefix.includes("***") ? (win ? dirname(process.execPath) : dirname(dirname(process.execPath))) : prefix;
}

async function globalBin() {
  const prefix = await globalPrefix();
  return win ? join(prefix, "beancode.cmd") : join(prefix, "bin", "beancode");
}

async function uninstall() {
  const { stdout } = await sh(npm, ["ls", "-g", "--depth=0", "--json"]).catch(() => ({ stdout: "{}" }));
  const installed = Object.keys(JSON.parse(stdout || "{}").dependencies ?? {}).filter((n) => /\/(sdk|cli-[a-z0-9]+-[a-z0-9]+)$/.test(n) && n.startsWith("@beancode"));
  if (installed.length === 0) return ok("BeanCode is not installed");
  await sh(npm, ["uninstall", "-g", ...installed]);
  ok(`removed ${installed.join(", ")}`);
}

async function install() {
  const files = readdirSync(here).filter((f) => f.endsWith(".tgz"));
  const sdk = files.find((f) => /-sdk-\d.*\.tgz$/.test(f));
  const platform = `${process.platform}-${process.arch}`;
  const program = files.find((f) => f.includes(`-cli-${platform}-`));
  if (!sdk) fail(`no *-sdk-<version>.tgz in ${here}`);
  if (!program) {
    const have = files.filter((f) => f.includes("-cli-")).map((f) => f.replace(/^.*-cli-/, "").replace(/-\d.*$/, ""));
    fail(`this kit has no program for ${platform} (it has: ${have.join(", ") || "none"}). Ask for a kit built with --rid for this machine.`);
  }
  console.log(`Installing ${program} and ${sdk} …`);
  try {
    // Both in one command: npm then finds the platform package locally instead of looking for it on the registry.
    await sh(npm, ["install", "-g", join(here, program), join(here, sdk), "--no-audit", "--no-fund"]);
  } catch (error) {
    const denied = /EACCES|permission denied/i.test(error.stderr ?? "");
    fail(denied
      ? `npm cannot write its global folder (it belongs to root). Do not use sudo; give npm a folder of your own once:
  npm config set prefix ~/.npm-global
  echo 'export PATH="$HOME/.npm-global/bin:$PATH"' >> ~/.zshrc && source ~/.zshrc
then run this again.`
      : `npm install failed:\n${error.stderr || error.message}`);
  }
  ok("installed");
  if (process.platform === "darwin") {
    // Not signed yet: clear the download quarantine so Gatekeeper does not block the program.
    await sh("xattr", ["-dr", "com.apple.quarantine", join(await globalPrefix(), "lib", "node_modules", "@beancode")]).catch(() => undefined);
  }
}

async function check() {
  const bin = await globalBin();
  // Run as root (sudo), the program would unpack its files into the user's ~/.net/beancode as root, and break later runs as the user.
  // Give the check a throwaway folder instead.
  const checkEnv = { ...process.env };
  if (process.getuid?.() === 0) checkEnv.DOTNET_BUNDLE_EXTRACT_BASE_DIR = mkdtempSync(join(tmpdir(), "beancode-check-"));
  if (!existsSync(bin)) fail(`beancode is not on npm's global bin (${bin}); run: node install.mjs`);
  const version = (await sh(bin, ["--version"], { env: checkEnv }).catch((e) => fail(`beancode --version failed: ${e.stderr || e.message}`))).stdout.trim();
  ok(`beancode --version → ${version}`);

  // A fake OpenAI-compatible model, so the check needs no real one. It runs in this process: the calls below must stay async.
  const answer = "Hello from the BeanCode test kit.";
  const server = createServer((req, res) => {
    req.resume();
    req.on("end", () => {
      const chunk = (delta, finish = null) =>
        `data: ${JSON.stringify({ id: "kit", object: "chat.completion.chunk", model: "kit", choices: [{ index: 0, delta, finish_reason: finish }] })}\n\n`;
      res.writeHead(200, { "Content-Type": "text/event-stream" });
      res.write(chunk({ role: "assistant", content: answer }));
      res.write(chunk({}, "stop"));
      res.end("data: [DONE]\n\n");
    });
  });
  await new Promise((resolve) => server.listen(0, "127.0.0.1", resolve));
  try {
    const url = `http://127.0.0.1:${server.address().port}/v1`;
    const { stdout } = await sh(bin, ["--print", "--model", "kit", "--base-url", url, "--no-session-persistence", "say hello"], { timeout: 120_000, env: checkEnv })
      .catch((e) => fail(`beancode --print failed: ${e.stderr || e.message}`));
    if (stdout.trim() !== answer) fail(`beancode --print answered "${stdout.trim()}"`);
    ok("beancode --print talks to a model and answers");
  } finally {
    server.close();
  }

  console.log(`
BeanCode works on this machine. Next:
  1. Point it at a real model, in ~/.beancode/settings.json, for example (Ollama):
       { "provider": "openai-compatible", "baseUrl": "http://localhost:11434/v1", "model": "gpt-oss:20b" }
     or pass --model / --base-url (and OPENAI_API_KEY for a cloud model).
  2. Open a terminal in a project folder and run:  beancode
  Remove it with:  node install.mjs --uninstall   (in the repository: npm run try:remove)`);
  warnAboutAlias();
}

// An alias or function named beancode in the shell's startup file wins over the installed command.
function warnAboutAlias() {
  if (win) return;
  const home = process.env.HOME ?? "";
  for (const file of [".zshrc", ".bashrc", ".bash_profile", ".profile"]) {
    const path = join(home, file);
    if (existsSync(path) && /^\s*alias\s+beancode=/m.test(readFileSync(path, "utf8")))
      console.log(`\n\x1b[33m! ~/${file} has "alias beancode=…", which runs instead of this install in new terminals.\n  Remove that line, or bypass it with: command beancode\x1b[0m`);
  }
}

if (args.includes("--uninstall")) await uninstall();
else {
  if (!args.includes("--check")) await install();
  if (!args.includes("--no-check")) await check();
}
