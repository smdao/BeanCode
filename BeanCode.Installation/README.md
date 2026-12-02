# BeanCode.Installation

Builds the BeanCode installer that people download from the website and double-click to install, like any Mac app:
`out/BeanCode-<version>.pkg`. The person installing it needs nothing else: no .NET, no Node.js, no terminal commands.

It is **independent of BeanCode.Distribution** (which builds, packs and publishes the npm packages): it builds BeanCode.Cli from
source itself, into its own `build/` folder, and keeps its own version in `installation.json`. The `dotnet publish` options in
`Builders/CliBuilder.cs` mirror those of the npm build on purpose; when one changes, check the other.

The build tool is a small C# console app (this folder's `BeanCode.Installation.csproj`). It is not part of `BeanCode.sln`.

## Build

On a Mac with the .NET 10 SDK, Xcode and the .NET macos workload (`dotnet workload install macos`):

```bash
cd BeanCode/BeanCode.Installation
dotnet run -- mac
```

| Command | Does | Output |
|---|---|---|
| `dotnet run -- mac` | everything below, in order | `out/BeanCode-<version>.pkg`, `out/SHA256SUMS.txt` |
| `dotnet run -- cli` | portable program, Apple silicon and Intel (`Builders/CliBuilder.cs`) | `build/osx-arm64/beancode`, `build/osx-x64/beancode` |
| `dotnet run -- apple-app` | Apple Intelligence edition, macOS 26+ on Apple silicon (`Builders/AppleAppBuilder.cs`) | `build/osx-arm64/BeanCode.app` |
| `dotnet run -- pkg` | the installer from what `build/` holds (`Builders/MacPackageBuilder.cs`) | `out/BeanCode-<version>.pkg` |
| `dotnet run -- clean` | deletes `build/` and `out/` | |

Options: `--rid <rid>` builds one platform (repeatable), `--skip-apple-app` leaves the Apple Intelligence edition out.

Put `out/BeanCode-<version>.pkg` on the website (and the checksum next to it). One file serves every Mac.

## What the installer does

The `.pkg` holds three component packages; the installer picks those for the Mac it runs on:

| Package | Installs | On |
|---|---|---|
| `core` | `/usr/local/beancode/beancode` (the command, from `macos/launcher.sh`), `/usr/local/beancode/uninstall.sh`, link `/usr/local/bin/beancode` | every Mac |
| `cli-arm64` | `/usr/local/beancode/osx-arm64/beancode` and `BeanCode.app` | Apple silicon |
| `cli-x64` | `/usr/local/beancode/osx-x64/beancode` | Intel |

The installer also makes an empty `~/.beancode` (settings and history) for the person logged in, if there is none
(`macos/scripts/postinstall`). Other accounts on the Mac get it when they first use BeanCode.

`/usr/local/bin` is on every Mac's PATH, so `beancode` works in any new terminal without touching shell startup files. The
command runs the Apple Intelligence edition on macOS 26+ with Apple silicon (`BEANCODE_PORTABLE=1` keeps the portable program),
and the portable program elsewhere. Installing a newer `.pkg` over an older one replaces it.

Uninstall: `sudo /usr/local/beancode/uninstall.sh` (keeps `~/.beancode`).

## Signing and notarization (required before publishing)

A `.pkg` downloaded from the web opens without a warning only when it is signed with a **Developer ID** and notarized by Apple.
That needs an Apple Developer Program membership and two certificates in the build machine's keychain:

- **Developer ID Application**: signs the programs (hardened runtime, `macos/entitlements.plist`)
- **Developer ID Installer**: signs the `.pkg`

and a notarytool profile, made once:

```bash
xcrun notarytool store-credentials beancode-notary --apple-id <apple id> --team-id <team id>
```

Then set them in `installation.json` → `signing`, or as environment variables (they win, e.g. in CI):

| installation.json | Variable | Example |
|---|---|---|
| `application` | `BEANCODE_SIGN_APPLICATION` | `Developer ID Application: Company (TEAMID)` |
| `installer` | `BEANCODE_SIGN_INSTALLER` | `Developer ID Installer: Company (TEAMID)` |
| `notaryProfile` | `BEANCODE_NOTARY_PROFILE` | `beancode-notary` |

Without them the tool builds an unsigned `.pkg` (and says so). That is fine for testing on your own Macs; after a download,
macOS blocks it and the person has to allow it in System Settings → Privacy & Security.

## Layout

| Path | What |
|---|---|
| `installation.json` | Product name, version, package identifier, command name, CLI project, install folders, app icon picture, signing |
| `global.json` | The .NET SDK for this tool (10.x, no previews) |
| `Program.cs` | Commands and options |
| `Builders/` | `BuildContext` (paths, options, `@NAME@` templates), `Shell` (runs programs), one builder per step |
| `macos/make-icon.swift` | Draws the `icon` picture (`../../Images/beancode.png`) on a macOS icon tile; the `apple-app` step puts it in `BeanCode.app` |
| `macos/launcher.sh` | The installed `beancode` command (shell: it runs on every call and must start instantly) |
| `macos/uninstall.sh` | Installed next to it |
| `macos/scripts/preinstall` | Clears the previous version of a platform package before it installs |
| `macos/scripts/postinstall` | Makes `~/.beancode` after the core package installs |
| `macos/distribution.xml` | Installer screens, minimum macOS, which platform package to install |
| `macos/resources/` | Welcome and conclusion pages shown by the installer |
| `macos/entitlements.plist` | Entitlements for signing the .NET programs |

Templates use `@PRODUCT@`, `@VERSION@`, `@IDENTIFIER@`, `@COMMAND@`, `@INSTALL_DIR@`, `@BIN_DIR@`, `@MIN_OS@` from `installation.json`.

The C# folder is `Builders/`, not `Build/`: macOS folders ignore letter case, so `Build/` would be the same folder as the `build/` output.
