import { execFileSync } from "node:child_process";
import { existsSync, mkdirSync, readFileSync, renameSync, rmSync, statSync } from "node:fs";
import { createRequire } from "node:module";
import { homedir, release } from "node:os";
import { dirname, join } from "node:path";

const require = createRequire(import.meta.url);

/** The npm scope this SDK was published under ("@beancode"), read from its own package.json, so a renamed scope keeps working. */
function scope(): string {
  const own = require("../package.json") as { name: string };
  return own.name.startsWith("@") ? own.name.split("/")[0] : "";
}

/** The name of the package that holds the program for this machine, for example "@beancode/cli-darwin-arm64". */
export function platformPackage(platform: string = process.platform, arch: string = process.arch): string {
  const prefix = scope();
  return `${prefix ? prefix + "/" : ""}cli-${platform}-${arch}`;
}

/** macOS 26 or later (Darwin 25+) on Apple silicon: Apple Intelligence can run here. */
function appleIntelligenceHost(): boolean {
  return process.platform === "darwin" && process.arch === "arm64" && Number(release().split(".")[0]) >= 25;
}

/**
 * The Apple Intelligence build (BeanCode.app, shipped as BeanCode.app.tar.gz because npm drops the symbolic links inside it),
 * unpacked once into ~/.beancode/runtime/<version>/ by the user who runs it. Null when it is not shipped or cannot be unpacked.
 */
function appleApp(folder: string): string | null {
  const archive = join(folder, "bin", "BeanCode.app.tar.gz");
  if (!existsSync(archive)) return null;
  try {
    const version = (JSON.parse(readFileSync(join(folder, "package.json"), "utf8")) as { version: string }).version;
    const target = join(homedir(), ".beancode", "runtime", `${version}-${statSync(archive).size}`);
    const program = join(target, "BeanCode.app", "Contents", "MacOS", "BeanCode.Cli");
    if (existsSync(program)) return program;
    // Unpack beside the target and rename, so an interrupted unpack never looks finished.
    mkdirSync(dirname(target), { recursive: true });
    const staging = join(dirname(target), `.unpack-${process.pid}-${Date.now()}`);
    mkdirSync(staging, { recursive: true });
    execFileSync("tar", ["-xzf", archive, "-C", staging], { stdio: "ignore" });
    rmSync(target, { recursive: true, force: true });
    renameSync(staging, target);
    return existsSync(program) ? program : null;
  } catch {
    return null;
  }
}

/**
 * The path of the BeanCode program: `explicit`, else BEANCODE_CLI_PATH, else the platform package npm installed as an optional
 * dependency. On macOS 26+ with Apple silicon that package's Apple Intelligence build is preferred (it uses the on-device model when
 * no other model is set); BEANCODE_PORTABLE=1 keeps the portable program. Throws with an explanation when nothing is installed.
 */
export function findBinary(explicit?: string): string {
  const override = explicit ?? process.env.BEANCODE_CLI_PATH;
  if (override) {
    if (!existsSync(override)) throw new Error(`BeanCode program not found at ${override}`);
    return override;
  }
  const name = platformPackage();
  let folder: string;
  try {
    folder = dirname(require.resolve(`${name}/package.json`));
  } catch {
    throw new Error(
      `BeanCode has no program installed for ${process.platform}-${process.arch} (package ${name}). ` +
        `Reinstall without --no-optional / --omit=optional, or set BEANCODE_CLI_PATH to a BeanCode.Cli executable.`,
    );
  }
  if (appleIntelligenceHost() && process.env.BEANCODE_PORTABLE !== "1") {
    const app = appleApp(folder);
    if (app) return app;
  }
  const binary = join(folder, "bin", process.platform === "win32" ? "beancode.exe" : "beancode");
  if (!existsSync(binary)) throw new Error(`${name} is installed but ${binary} is missing; reinstall @beancode/sdk.`);
  return binary;
}

