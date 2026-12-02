// Makes one npm package per built platform in npm-out/cli-<os>-<cpu>/, from packages/cli-template and dist/<rid>/.
//   node scripts/pack-platforms.mjs [--current | --rid <rid> ...]
import { chmodSync, copyFileSync, existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { binariesDir, exeName, outDir, platformName, root, sdkName, sdkPackage, selectedPlatforms } from "./lib.mjs";

const version = sdkPackage().version;
const template = (file) => readFileSync(join(root, "packages", "cli-template", file), "utf8");
const fill = (text, values) => text.replace(/\{\{(\w+)\}\}/g, (_, key) => values[key] ?? "");
let packed = 0;

for (const platform of selectedPlatforms()) {
  const built = join(binariesDir, platform.rid, platform.os === "win32" ? "BeanCode.Cli.exe" : "BeanCode.Cli");
  if (!existsSync(built)) {
    console.warn(`skip ${platform.rid}: ${built} is not built (run build-binaries first)`);
    continue;
  }
  const folder = join(outDir, `cli-${platform.os}-${platform.cpu}`);
  rmSync(folder, { recursive: true, force: true });
  mkdirSync(join(folder, "bin"), { recursive: true });
  const values = { name: platformName(platform), version, os: platform.os, cpu: platform.cpu, sdk: sdkName() };
  writeFileSync(join(folder, "package.json"), fill(template("package.json.tmpl"), values));
  writeFileSync(join(folder, "README.md"), fill(template("README.md.tmpl"), values));
  const target = join(folder, "bin", exeName(platform));
  copyFileSync(built, target);
  chmodSync(target, 0o755);
  const apple = join(binariesDir, platform.rid, "BeanCode.app.tar.gz");
  if (existsSync(apple)) copyFileSync(apple, join(folder, "bin", "BeanCode.app.tar.gz"));
  console.log(`packed ${values.name}@${version}`);
  packed++;
}
if (packed === 0) {
  console.error("nothing packed");
  process.exit(1);
}
