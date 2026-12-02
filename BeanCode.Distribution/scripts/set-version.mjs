// Sets one version for the SDK and every platform package, and points the SDK's optionalDependencies at exactly that version.
//   node scripts/set-version.mjs 0.2.0
import { readFileSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { config, platformName, sdkDir, sdkName } from "./lib.mjs";

const version = process.argv[2];
if (!/^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$/.test(version ?? "")) {
  console.error("usage: node scripts/set-version.mjs <semver>, for example 0.2.0 or 0.2.0-beta.1");
  process.exit(64);
}
const file = join(sdkDir, "package.json");
const pkg = JSON.parse(readFileSync(file, "utf8"));
pkg.name = sdkName();
pkg.version = version;
pkg.optionalDependencies = Object.fromEntries(config.platforms.map((p) => [platformName(p), version]));
writeFileSync(file, JSON.stringify(pkg, null, 2) + "\n");
console.log(`${pkg.name} and ${config.platforms.length} platform packages → ${version}`);
