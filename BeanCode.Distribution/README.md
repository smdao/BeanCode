# BeanCode.Distribution

Builds, packs and publishes BeanCode to npm. **It runs on a developer machine or in CI, never on a user's machine.** Users only run
`npm install @beancode/sdk`, which gives them the `beancode` command and the TypeScript SDK.

```
@beancode/sdk                    ← what users install: SDK (query()) + bin/beancode.js launcher
  └─ optionalDependencies        ← npm installs only the one matching the user's os/cpu
       @beancode/cli-darwin-arm64   bin/beancode      self-contained BeanCode.Cli (.NET single file)
       @beancode/cli-darwin-x64     bin/beancode
       @beancode/cli-linux-x64      bin/beancode
       @beancode/cli-linux-arm64    bin/beancode
       @beancode/cli-win32-x64      bin/beancode.exe
```

`beancode …` → npm's shim → `bin/beancode.js` → the platform program, sharing the terminal.
`query()` → spawns the same program with `--input-format stream-json --output-format stream-json` ([protocol](protocol/stream-json.md)).

## Layout

| Path | What |
|---|---|
| `distribution.json` | npm scope, binary name, the CLI project, and the platforms (RID ↔ npm os/cpu). Change the scope here and in `packages/sdk/package.json` (`set-version` rewrites the dependencies). |
| `packages/sdk/` | `@beancode/sdk`: `src/` (TypeScript: `query`, types, binary lookup), `bin/beancode.js` (the command). |
| `packages/cli-template/` | `package.json`/README templates for the platform packages. |
| `scripts/build-binaries.mjs` | `dotnet publish` BeanCode.Cli per RID: self-contained, single file, compressed → `dist/<rid>/`. |
| `scripts/pack-platforms.mjs` | Builds `npm-out/cli-<os>-<cpu>/` packages from the template and `dist/`. |
| `scripts/set-version.mjs` | One version for every package. |
| `scripts/publish.mjs` | Publishes the platform packages, then the SDK (`--dry-run`, `--tag`, `--registry`). |
| `scripts/smoke-test.mjs` | Installs the packed tarballs into a new project and checks the command, `--print` and `query()` against a fake model server. |
| `protocol/stream-json.md` | The JSON-lines protocol between the SDK and the CLI. |
| `ci/release.yml` | A GitHub Actions release workflow (copy to `.github/workflows/`). |

## Local build and test (this machine only)

```bash
npm install --omit=optional        # TypeScript; the platform packages are not published yet
npm run build:sdk
npm run build:binary:current       # dist/osx-arm64/BeanCode.Cli on an Apple Silicon Mac
node scripts/pack-platforms.mjs --current
npm run smoke
```

## First install on this machine: `npm run setup`

```bash
npm run setup                      # one command: npm folder, PATH, build, install, check
```

If npm's global folder belongs to root, it points npm at `~/.npm-global` (undo: `npm config delete prefix`) and adds
`~/.npm-global/bin` to your shell's startup file; open a new terminal afterwards. It then does what `npm run try` does. Do not use
`sudo`. On a Mac, Xcode must be the version your .NET macOS workload asks for (the build error names it).

## Try it on this machine: `npm run try`

```bash
npm run try                        # build for this machine, install globally from local tarballs, check
beancode                           # then use it in any terminal
npm run try:remove                 # uninstall
```

`npm run try -- --no-build` reuses the last built program. If your shell has an `alias beancode=…`, it wins over the install (the
script warns about it); remove it or run `command beancode`.

## Test kit (try it on other machines before publishing)

```bash
npm run kit                        # this machine's platform
npm run kit -- --all               # every platform (cross-built from here)
```

This makes `test-kit/beancode-test-kit-<version>.zip`: `install.mjs`, `README.txt`, the SDK tarball and one program tarball per platform.
On the other machine (Node.js 18+ only): unzip, then `node install.mjs`. It installs `beancode` globally from the tarballs and
checks it against a built-in fake model; `--check` checks again, `--uninstall` removes it.

## Release

```bash
node scripts/set-version.mjs 0.2.0
npm run build:sdk
npm run build:binaries             # all five RIDs (cross-builds from one machine; no Native AOT)
npm run pack
node scripts/publish.mjs --dry-run
npm login && node scripts/publish.mjs
```

Notes:
- macOS binaries should be code-signed and notarized before release, or Gatekeeper may block them after download (`ci/release.yml` has the step to fill in).
- Apple Intelligence (`--model apple-intelligence`) needs the macOS app build (`-p:BeanCodeMacOSBuild=true`); the npm binaries are the portable `net10.0` build and use OpenAI-compatible servers.
