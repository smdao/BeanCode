// Builds BeanCode.Cli as one self-contained executable per platform into dist/<rid>/.
//   node scripts/build-binaries.mjs              all platforms in distribution.json
//   node scripts/build-binaries.mjs --current    this machine only
//   node scripts/build-binaries.mjs --rid linux-x64 --rid win-x64
import { spawnSync } from "node:child_process";
import { existsSync, mkdirSync, rmSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { ensureOwnBuildOutput, binariesDir, config, root, sdkPackage, selectedPlatforms } from "./lib.mjs";

ensureOwnBuildOutput();

const project = resolve(root, config.cliProject);
const version = sdkPackage().version;

for (const platform of selectedPlatforms()) {
  const out = join(binariesDir, platform.rid);
  rmSync(out, { recursive: true, force: true });
  mkdirSync(out, { recursive: true });
  console.log(`\n▸ ${platform.rid} → dist/${platform.rid}`);
  const args = [
    "publish", project,
    "-c", "Release",
    "-r", platform.rid,
    "--self-contained", "true",
    "-p:PublishSingleFile=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true",
    "-p:EnableCompressionInSingleFile=true",
    "-p:DebugType=none",
    "-p:BeanCodeCliBuild=true",
    `-p:Version=${version}`,
    "-o", out,
    "-nologo",
  ];
  const result = spawnSync("dotnet", args, { stdio: "inherit" });
  if (result.status !== 0) {
    console.error(`dotnet publish failed for ${platform.rid}`);
    process.exit(result.status ?? 1);
  }
  if (platform.appleIntelligence) buildAppleApp(platform, out);
}

/**
 * The macOS build with Apple Intelligence (BeanCode.app, through EssentialsAI), packed as BeanCode.app.tar.gz next to the portable
 * program: npm would drop the symbolic links inside the app's framework, a tar archive keeps them. The launcher unpacks it on first
 * use on macOS 26 or later and runs the portable program everywhere else. It can only be built on a Mac with the macos workload.
 */
function buildAppleApp(platform, out) {
  if (process.platform !== "darwin") {
    console.warn(`  (skipping the Apple Intelligence build of ${platform.rid}: it needs a Mac)`);
    return;
  }
  console.log(`\n▸ ${platform.rid} Apple Intelligence app → dist/${platform.rid}/BeanCode.app.tar.gz (linking the app takes 1–3 minutes with no progress shown; please wait)`);
  const built = spawnSync("dotnet", ["build", project, "-c", "Release", "-p:BeanCodeMacOSBuild=true", `-p:Version=${version}`, "-nologo", "-v", "q"], { stdio: "inherit" });
  if (built.status !== 0) {
    console.error("the macOS build failed (it needs Xcode and: dotnet workload install macos)");
    process.exit(built.status ?? 1);
  }
  const bin = join(dirname(project), "bin", "Release", "net10.0-macos", platform.rid);
  if (!existsSync(join(bin, "BeanCode.app"))) {
    console.error(`no BeanCode.app in ${bin}`);
    process.exit(1);
  }
  const tar = spawnSync("tar", ["-czf", join(out, "BeanCode.app.tar.gz"), "-C", bin, "BeanCode.app"], { stdio: "inherit" });
  if (tar.status !== 0) process.exit(tar.status ?? 1);
}
console.log("\nBinaries built.");
