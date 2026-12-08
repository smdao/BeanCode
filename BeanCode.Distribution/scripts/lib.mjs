// Shared helpers for the distribution scripts.
import { lstatSync, readdirSync, readFileSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

export const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
export const config = JSON.parse(readFileSync(join(root, "distribution.json"), "utf8"));
export const sdkDir = join(root, "packages", "sdk");
export const binariesDir = join(root, "dist");
export const outDir = join(root, "npm-out");

export function sdkPackage() {
  return JSON.parse(readFileSync(join(sdkDir, "package.json"), "utf8"));
}

export const sdkName = () => `${config.scope}/${config.sdkPackage}`;
export const platformName = (p) => `${config.scope}/cli-${p.os}-${p.cpu}`;
export const exeName = (p) => (p.os === "win32" ? `${config.binaryName}.exe` : config.binaryName);

/** The platform entry of this machine, or undefined. */
export function currentPlatform() {
  return config.platforms.find((p) => p.os === process.platform && p.cpu === process.arch);
}

/** Platforms chosen with --rid <rid> (repeatable) or --current; all of them otherwise. */
export function selectedPlatforms(argv = process.argv.slice(2)) {
  if (argv.includes("--current")) {
    const current = currentPlatform();
    if (!current) throw new Error(`no platform in distribution.json for ${process.platform}-${process.arch}`);
    return [current];
  }
  const rids = argv.flatMap((a, i) => (a === "--rid" ? [argv[i + 1]] : []));
  return rids.length ? config.platforms.filter((p) => rids.includes(p.rid)) : config.platforms;
}

export function argValue(name, argv = process.argv.slice(2)) {
  const at = argv.indexOf(name);
  return at >= 0 ? argv[at + 1] : undefined;
}

/**
 * Stops with the fix when build output belongs to another user (left by an earlier run under sudo): it cannot be replaced,
 * and the error Node gives (ENOTEMPTY, EACCES) does not say why.
 */
export function ensureOwnBuildOutput() {
  if (typeof process.getuid !== "function" || process.getuid() === 0) return;
  const uid = process.getuid();
  const foreign = [];
  const visit = (path, depth) => {
    let stat;
    try {
      stat = lstatSync(path);
    } catch {
      return;
    }
    if (stat.uid !== uid) foreign.push(path);
    else if (stat.isDirectory() && depth > 0) for (const name of readdirSync(path)) visit(join(path, name), depth - 1);
  };
  for (const folder of ["dist", "npm-out", ".local-install", "test-kit", join("packages", "sdk", "dist")]) visit(join(root, folder), 3);
  if (foreign.length === 0) return;
  console.error(`These build files belong to another user (an earlier run with sudo?), so they cannot be rebuilt:
${foreign.slice(0, 5).map((f) => "  " + f).join("\n")}${foreign.length > 5 ? `\n  … and ${foreign.length - 5} more` : ""}
Give them back to you once, then run the command again:
  sudo chown -R "$(whoami)" "${root}"`);
  process.exit(1);
}
