// `npm run try`: build BeanCode from this repository for this machine, install it globally the way npm would install it for a user,
// and check it. Afterwards `beancode` works in any terminal. Run it again after changing the code; `npm run try:remove` uninstalls.
//   npm run try                  build the SDK and the program, pack, install, check
//   npm run try -- --no-build    reuse the last built program (only the SDK is rebuilt)
import { execFileSync, spawnSync } from "node:child_process";
import { existsSync, mkdirSync, readdirSync, rmSync } from "node:fs";
import { join } from "node:path";
import { ensureOwnBuildOutput, currentPlatform, outDir, root, sdkDir } from "./lib.mjs";

ensureOwnBuildOutput();

const argv = process.argv.slice(2);
const win = process.platform === "win32";
const npm = win ? "npm.cmd" : "npm";
const step = (title) => console.log(`\n\x1b[1m▸ ${title}\x1b[0m`);
const run = (file, args, cwd = root) => {
  const result = spawnSync(file, args, { cwd, stdio: "inherit", shell: win });
  if (result.status !== 0) process.exit(result.status ?? 1);
};

// Under sudo the build output and the program's first-run files (~/.net/beancode/…) would belong to root, and later runs as you fail.
if (process.getuid?.() === 0) {
  console.error(`Do not run "npm run try" with sudo. If npm needs root to install globally, give npm a folder of your own once:
  npm config set prefix ~/.npm-global
  echo 'export PATH="$HOME/.npm-global/bin:$PATH"' >> ~/.zshrc && source ~/.zshrc
then run "npm run try" again. Files left by an earlier sudo run: sudo chown -R "$(whoami)" . ~/.net/beancode`);
  process.exit(1);
}

const platform = currentPlatform();
if (!platform) {
  console.error(`BeanCode has no build for ${process.platform}-${process.arch} (see distribution.json).`);
  process.exit(1);
}

if (!existsSync(join(root, "node_modules", "typescript"))) {
  step("Installing the build tools (TypeScript)");
  run(npm, ["install", "--omit=optional", "--no-audit", "--no-fund"]);
}

step("Building the SDK");
run(npm, ["run", "build:sdk"]);

if (!argv.includes("--no-build") || !existsSync(join(root, "dist", platform.rid))) {
  step(`Building the program for ${platform.rid} (dotnet publish; a few minutes on a Mac, which also builds the Apple Intelligence app)`);
  run(process.execPath, [join(root, "scripts", "build-binaries.mjs"), "--current"]);
}

step("Packing");
run(process.execPath, [join(root, "scripts", "pack-platforms.mjs"), "--current"]);
const local = join(root, ".local-install");
rmSync(local, { recursive: true, force: true });
mkdirSync(local, { recursive: true });
for (const folder of [sdkDir, join(outDir, `cli-${platform.os}-${platform.cpu}`)])
  execFileSync(npm, ["pack", "--pack-destination", local, "--silent"], { cwd: folder, stdio: ["ignore", "ignore", "inherit"], shell: win });
console.log(readdirSync(local).map((f) => `  ${f}`).join("\n"));

step("Installing globally and checking");
run(process.execPath, [join(root, "kit", "install.mjs"), "--from", local]);
