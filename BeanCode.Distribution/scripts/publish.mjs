// Publishes the platform packages first, then @beancode/sdk (which depends on them), all at the same version.
//   node scripts/publish.mjs [--dry-run] [--tag next] [--registry https://...] [--access public]
// Every platform package must be packed (npm-out/) before the SDK is published, or its users would get no program.
import { spawnSync } from "node:child_process";
import { existsSync } from "node:fs";
import { join } from "node:path";
import { argValue, config, outDir, sdkDir, sdkPackage } from "./lib.mjs";

const argv = process.argv.slice(2);
const extra = [];
if (argv.includes("--dry-run")) extra.push("--dry-run");
for (const flag of ["--tag", "--registry", "--access"]) {
  const value = argValue(flag, argv);
  if (value) extra.push(flag, value);
}
if (!argValue("--access", argv) && config.scope) extra.push("--access", "public");

const version = sdkPackage().version;
const missing = config.platforms.filter((p) => !existsSync(join(outDir, `cli-${p.os}-${p.cpu}`, "package.json")));
if (missing.length) {
  console.error(`not packed: ${missing.map((p) => p.rid).join(", ")}. Run build-binaries and pack-platforms for every platform first.`);
  process.exit(1);
}

function publish(folder) {
  console.log(`\n▸ npm publish ${folder} ${extra.join(" ")}`);
  const result = spawnSync("npm", ["publish", ...extra], { cwd: folder, stdio: "inherit", shell: process.platform === "win32" });
  if (result.status !== 0) process.exit(result.status ?? 1);
}

for (const p of config.platforms) publish(join(outDir, `cli-${p.os}-${p.cpu}`));
publish(sdkDir);
console.log(`\nPublished ${config.scope}/${config.sdkPackage}@${version} and ${config.platforms.length} platform packages.`);
