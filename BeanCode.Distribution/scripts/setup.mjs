// `npm run setup`: everything needed to get `beancode` onto this machine, in one command.
//   1. If npm's global folder is not writable (e.g. /usr/local owned by root), point npm at ~/.npm-global.
//   2. Put that folder's bin on PATH in the shell's startup file.
//   3. Build, install and check (the same as `npm run try`).
//   npm run setup                         all of the above
//   npm run setup -- --no-build           reuse the last built program
//   npm run setup -- --configure-only     steps 1 and 2 only
// Safe to run again: it changes nothing that is already in place.
import { spawnSync } from "node:child_process";
import { accessSync, appendFileSync, constants, existsSync, mkdirSync, readFileSync } from "node:fs";
import { homedir } from "node:os";
import { delimiter, dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const args = process.argv.slice(2);
const home = homedir();
const win = process.platform === "win32";

const fail = (message) => {
  console.error(message);
  process.exit(1);
};
const npm = (argv) => {
  const result = spawnSync(win ? "npm.cmd" : "npm", argv, { encoding: "utf8", shell: win });
  if (result.status !== 0) fail(`npm ${argv.join(" ")} failed:\n${result.stderr ?? result.error?.message}`);
  return result.stdout.trim();
};

// A folder that does not exist yet is writable when its closest existing parent is.
function writable(path) {
  if (!existsSync(path)) return dirname(path) !== path && writable(dirname(path));
  try {
    accessSync(path, constants.W_OK);
    return true;
  } catch {
    return false;
  }
}

function startupFile() {
  const shell = process.env.SHELL ?? "";
  if (shell.endsWith("zsh")) return join(process.env.ZDOTDIR || home, ".zshrc");
  if (shell.endsWith("bash")) return join(home, process.platform === "darwin" ? ".bash_profile" : ".bashrc");
  return null;
}

function configure() {
  // `npm run` provides the real folder in the environment; npm's printed output hides path parts that look like secrets (UUIDs).
  let prefix = process.env.npm_config_prefix || process.env.NPM_CONFIG_PREFIX || npm(["prefix", "-g"]);
  if (writable(join(prefix, "lib", "node_modules")) && writable(join(prefix, "bin"))) {
    console.log(`✓ npm's global folder is writable: ${prefix}`);
  } else {
    const own = join(home, ".npm-global");
    mkdirSync(own, { recursive: true });
    npm(["config", "set", "prefix", own]);
    console.log(`✓ npm's global folder moved from ${prefix} to ${own} (undo: npm config delete prefix)`);
    prefix = own;
  }
  // `npm run` hands the old prefix to its child processes in the environment, which would win over the new setting.
  delete process.env.NPM_CONFIG_PREFIX;
  process.env.npm_config_prefix = prefix;

  const bin = join(prefix, "bin");
  if ((process.env.PATH ?? "").split(delimiter).includes(bin)) return null;
  process.env.PATH = `${bin}${delimiter}${process.env.PATH}`;

  const file = startupFile();
  const shown = bin.startsWith(`${home}/`) ? `$HOME${bin.slice(home.length)}` : bin;
  const line = `export PATH="${shown}:$PATH"`;
  if (!file) {
    console.log(`! Add this folder to your PATH yourself: ${bin}`);
    return `Add ${bin} to your PATH, then run: beancode`;
  }
  const text = existsSync(file) ? readFileSync(file, "utf8") : "";
  if (text.split("\n").some((l) => l.trim() === line)) console.log(`✓ ${file} already adds ${bin} to PATH`);
  else {
    appendFileSync(file, `${text && !text.endsWith("\n") ? "\n" : ""}${line}\n`);
    console.log(`✓ added to ${file}: ${line}`);
  }
  // A script cannot change the PATH of the terminal that started it.
  return `This terminal does not see the new PATH yet. Open a new one, or run: source ${file}`;
}

// Windows installs global packages into the user's own folder already.
let reminder = null;
if (!win) {
  if (process.getuid?.() === 0) fail('Do not run "npm run setup" with sudo.');
  reminder = configure();
}

if (!args.includes("--configure-only")) {
  const script = join(dirname(fileURLToPath(import.meta.url)), "try-local.mjs");
  const result = spawnSync(process.execPath, [script, ...args], { stdio: "inherit" });
  if (result.status !== 0) process.exit(result.status ?? 1);
}
if (reminder) console.log(`\n\x1b[33m${reminder}\x1b[0m`);
