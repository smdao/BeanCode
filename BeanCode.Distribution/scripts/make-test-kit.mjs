// Makes a test kit to try BeanCode on other machines before it is published: test-kit/ with install.mjs, the SDK tarball and one
// program tarball per platform, zipped as test-kit/beancode-test-kit-<version>.zip. On the other machine: unzip, `node install.mjs`.
//   node scripts/make-test-kit.mjs                 this machine's platform
//   node scripts/make-test-kit.mjs --all           every platform in distribution.json (cross-built from here)
//   node scripts/make-test-kit.mjs --rid win-x64 --rid linux-x64
//   add --no-build to reuse dist/ as it is
import { execFileSync, spawnSync } from "node:child_process";
import { copyFileSync, mkdirSync, rmSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { outDir, root, sdkDir, sdkPackage, selectedPlatforms } from "./lib.mjs";

const argv = process.argv.slice(2);
const win = process.platform === "win32";
const npm = win ? "npm.cmd" : "npm";
const pick = argv.includes("--all") ? [] : argv.some((a) => a === "--rid") ? argv.filter((a) => a !== "--no-build") : ["--current"];
const run = (file, args, cwd = root) => {
  const result = spawnSync(file, args, { cwd, stdio: "inherit", shell: win });
  if (result.status !== 0) process.exit(result.status ?? 1);
};

const version = sdkPackage().version;
run(npm, ["run", "build:sdk"]);
if (!argv.includes("--no-build")) run(process.execPath, [join(root, "scripts", "build-binaries.mjs"), ...pick]);
run(process.execPath, [join(root, "scripts", "pack-platforms.mjs"), ...pick]);

const kit = join(root, "test-kit");
rmSync(kit, { recursive: true, force: true });
mkdirSync(kit, { recursive: true });
const pack = (folder) => execFileSync(npm, ["pack", "--pack-destination", kit], { cwd: folder, encoding: "utf8", shell: win }).trim().split("\n").pop();
const packed = [pack(sdkDir)];
for (const p of selectedPlatforms(pick)) packed.push(pack(join(outDir, `cli-${p.os}-${p.cpu}`)));
copyFileSync(join(root, "kit", "install.mjs"), join(kit, "install.mjs"));
writeFileSync(
  join(kit, "README.txt"),
  `BeanCode ${version} test kit
==========================

Needs Node.js 18+ (https://nodejs.org). No .NET.

  node install.mjs               install, then check it against a built-in fake model
  node install.mjs --check       check an existing install
  node install.mjs --uninstall   remove it

Then, in a project folder:  beancode

Programs in this kit: ${packed.slice(1).map((f) => f.replace(/^.*-cli-/, "").replace(/-\d.*$/, "")).join(", ")}
`,
);

// One file to send.
const zip = `beancode-test-kit-${version}.zip`;
const zipped = spawnSync(win ? "powershell" : "zip", win ? ["-NoProfile", "-Command", `Compress-Archive -Path * -DestinationPath ${zip}`] : ["-q", "-r", zip, "."], { cwd: kit, stdio: "inherit" });
console.log(`\nTest kit: ${kit}`);
for (const f of ["install.mjs", "README.txt", ...packed]) console.log(`  ${f}`);
if (zipped.status === 0) console.log(`\nSend this one file: ${join(kit, zip)}`);
