using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BeanCode.Installation.Builders;

/// <summary>
/// Makes out/&lt;Product&gt;-&lt;version&gt;.pkg: the one file people download from the website and double-click to install BeanCode.
///
/// It holds three component packages; the installer picks the ones for the Mac it runs on (one .pkg for every Mac):
///   core        &lt;installDir&gt;/beancode (the command), &lt;installDir&gt;/uninstall.sh, &lt;binDir&gt;/beancode → &lt;installDir&gt;/beancode; makes ~/.beancode
///   cli-arm64   &lt;installDir&gt;/osx-arm64/beancode (+ BeanCode.app, the Apple Intelligence edition)   Apple silicon only
///   cli-x64     &lt;installDir&gt;/osx-x64/beancode                                                       Intel only
///
/// Signing and notarization happen only when identities are set (installation.json "signing" or BEANCODE_SIGN_* variables);
/// without them the .pkg is unsigned: fine for testing, but macOS blocks it after a download from the web.
/// </summary>
public static partial class MacPackageBuilder
{
    private sealed record Component(string Name, string? Rid)
    {
        public string Root { get; set; } = "";
        public string? Scripts { get; set; }
    }

    public static void Build(BuildContext context)
    {
        if (!OperatingSystem.IsMacOS()) throw new BuildException("a .pkg can only be made on a Mac");

        var config = context.Config;
        var work = Path.Combine(context.BuildDir, "pkg");
        var productFile = Path.Combine(context.OutDir, $"{config.ProductName}-{config.Version}.pkg");
        Component[] components = [new("core", null), new("cli-arm64", "osx-arm64"), new("cli-x64", "osx-x64")];

        foreach (var c in components.Where(c => c.Rid is not null))
        {
            if (!File.Exists(Path.Combine(context.BuildDir, c.Rid!, config.Command)))
                throw new BuildException($"build/{c.Rid}/{config.Command} is missing: run `dotnet run -- cli` first");
        }

        if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(context.OutDir);

        LayOut(context, work, components);
        foreach (var c in components) BuildComponent(context, work, c);
        BuildProduct(context, work, productFile);
        Notarize(context, productFile);
        WriteChecksum(context, productFile);
    }

    /// <summary>1. The files each component installs, laid out under a fake root.</summary>
    private static void LayOut(BuildContext context, string work, Component[] components)
    {
        var config = context.Config;
        var mac = config.MacOS;
        Log.Step("Laying out the files");
        foreach (var c in components)
        {
            c.Root = Path.Combine(work, $"root-{c.Name}");
            var home = InRoot(c.Root, mac.InstallDir);
            Directory.CreateDirectory(home);
            if (c.Rid is null)
            {
                context.WriteTemplate(Path.Combine(context.MacOSDir, "launcher.sh"), Path.Combine(home, config.Command), BuildContext.Executable);
                context.WriteTemplate(Path.Combine(context.MacOSDir, "uninstall.sh"), Path.Combine(home, "uninstall.sh"), BuildContext.Executable);
                var bin = InRoot(c.Root, mac.BinDir);
                Directory.CreateDirectory(bin);
                File.CreateSymbolicLink(Path.Combine(bin, config.Command), Path.Combine(mac.InstallDir, config.Command));

                // Every Mac gets the core package, so it is the one that makes ~/.beancode.
                c.Scripts = Path.Combine(work, $"scripts-{c.Name}");
                Directory.CreateDirectory(c.Scripts);
                context.WriteTemplate(Path.Combine(context.MacOSDir, "scripts", "postinstall"), Path.Combine(c.Scripts, "postinstall"),
                    BuildContext.Executable);
            }
            else
            {
                var dir = Path.Combine(home, c.Rid);
                Directory.CreateDirectory(dir);
                var program = Path.Combine(dir, config.Command);
                File.Copy(Path.Combine(context.BuildDir, c.Rid, config.Command), program);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(program, BuildContext.Executable);
                var app = Path.Combine(context.BuildDir, c.Rid, "BeanCode.app");
                if (Directory.Exists(app)) Shell.Run("ditto", [app, Path.Combine(dir, "BeanCode.app")]);
                else if (c.Rid == mac.AppleIntelligencePlatform) Log.Warn($"no build/{c.Rid}/BeanCode.app: Apple Intelligence is left out");
                Sign(context, program);
                if (Directory.Exists(Path.Combine(dir, "BeanCode.app"))) Sign(context, Path.Combine(dir, "BeanCode.app"));

                // Each platform package clears its own folder before installing, so files of an older version never linger.
                c.Scripts = Path.Combine(work, $"scripts-{c.Name}");
                Directory.CreateDirectory(c.Scripts);
                context.WriteTemplate(Path.Combine(context.MacOSDir, "scripts", "preinstall"), Path.Combine(c.Scripts, "preinstall"),
                    BuildContext.Executable, new Dictionary<string, string> { ["CLEAN_DIR"] = $"{mac.InstallDir}/{c.Rid}" });
            }
            Log.Ok($"{c.Name}: {context.Relative(c.Root)}");
        }
        if (string.IsNullOrEmpty(context.Signing.Application)) Log.Warn("not signing the programs (no signing.application identity)");
    }

    /// <summary>
    /// 2. One component package each. Bundles must stay where they are put: by default the installer "relocates" an app bundle to
    /// wherever a copy with the same bundle id already lives on the Mac.
    /// </summary>
    private static void BuildComponent(BuildContext context, string work, Component c)
    {
        if (c.Name == "core") Log.Step("Component packages (pkgbuild)");
        var plist = Path.Combine(work, $"{c.Name}.plist");
        Shell.Run("pkgbuild", ["--analyze", "--root", c.Root, plist], quiet: true);
        var bundles = JsonNode.Parse(Shell.Capture("plutil", "-convert", "json", "-o", "-", plist))!.AsArray();
        foreach (var bundle in bundles)
        {
            bundle!["BundleIsRelocatable"] = false;
            bundle["BundleHasStrictIdentifier"] = false;
        }
        File.WriteAllText(plist, bundles.ToJsonString());
        Shell.Run("plutil", ["-convert", "xml1", plist]);

        var pkg = Path.Combine(work, $"{c.Name}.pkg");
        List<string> args =
        [
            "--root", c.Root,
            "--component-plist", plist,
            "--identifier", $"{context.Config.Identifier}.{c.Name}",
            "--version", context.Config.Version,
            "--install-location", "/",
        ];
        if (c.Scripts is not null) args.AddRange(["--scripts", c.Scripts]);
        args.Add(pkg);
        Shell.Run("pkgbuild", args, quiet: true);
        StripAppleDouble(context, pkg);
        Log.Ok(context.Relative(pkg));
    }

    /// <summary>
    /// pkgbuild stores extended attributes it cannot drop (com.apple.provenance, which macOS puts on files written by apps such as
    /// terminals inside other apps, and which `xattr -c` cannot remove) as "._name" AppleDouble entries. Takes them out of the
    /// payload and the bill of materials, so the installer never lists or writes such files next to the real ones.
    /// </summary>
    private static void StripAppleDouble(BuildContext context, string pkg)
    {
        var files = PayloadFiles(pkg);
        var junk = files.Count(IsAppleDouble);
        if (junk == 0) return;

        var dir = pkg + ".expanded";
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        Shell.Run("pkgutil", ["--expand", pkg, dir]);

        // The payload is a gzipped cpio archive: rewrite it without the ._ entries, keeping owners and modes as pkgbuild set them.
        Shell.Run("bash",
        [
            "-c",
            "set -o pipefail; gzip -dc \"$1/Payload\" | bsdtar -c --format odc --no-mac-metadata --exclude '._*' -f - @- | gzip -9 > \"$1/Payload.new\"",
            "bash", dir,
        ]);
        File.Move(Path.Combine(dir, "Payload.new"), Path.Combine(dir, "Payload"), overwrite: true);

        var bom = Path.Combine(dir, "Bom");
        var list = Path.Combine(dir, "bom.txt");
        var entries = Shell.Capture("lsbom", bom).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !IsAppleDouble(line.Split('\t')[0]));
        File.WriteAllText(list, string.Join('\n', entries) + "\n");
        File.Delete(bom);
        Shell.Run("mkbom", ["-i", list, bom]);
        File.Delete(list);

        var info = Path.Combine(dir, "PackageInfo");
        File.WriteAllText(info, NumberOfFiles().Replace(File.ReadAllText(info), $"numberOfFiles=\"{files.Count - junk}\""));

        File.Delete(pkg);
        Shell.Run("pkgutil", ["--flatten", dir, pkg]);
        Directory.Delete(dir, recursive: true);

        var left = PayloadFiles(pkg).Where(IsAppleDouble).ToList();
        if (left.Count > 0) throw new BuildException($"{pkg} still contains AppleDouble files: {string.Join(", ", left.Take(3))}");
        Log.Ok($"{context.Relative(pkg)}: removed {junk} AppleDouble entries");
    }

    /// <summary>3. The product: the installer screens, the Mac check and the choice of platform package.</summary>
    private static void BuildProduct(BuildContext context, string work, string productFile)
    {
        Log.Step($"Product package → {context.Relative(productFile)}");
        var distribution = Path.Combine(work, "distribution.xml");
        context.WriteTemplate(Path.Combine(context.MacOSDir, "distribution.xml"), distribution, BuildContext.Readable);
        var resources = Path.Combine(work, "resources");
        Shell.Run("ditto", [Path.Combine(context.MacOSDir, "resources"), resources]);
        foreach (var page in Directory.GetFiles(resources, "*.html"))
            context.WriteTemplate(page, page, BuildContext.Readable);

        File.Delete(productFile);
        List<string> args = ["--distribution", distribution, "--resources", resources, "--package-path", work];
        if (!string.IsNullOrEmpty(context.Signing.Installer)) args.AddRange(["--sign", context.Signing.Installer, "--timestamp"]);
        args.Add(productFile);
        Shell.Run("productbuild", args);
        if (string.IsNullOrEmpty(context.Signing.Installer))
            Log.Warn("the .pkg is not signed (no signing.installer identity): macOS will block it after a download");
    }

    /// <summary>4. Apple checks the signed package; the installer then opens without a warning, even offline (stapled).</summary>
    private static void Notarize(BuildContext context, string productFile)
    {
        var signing = context.Signing;
        if (string.IsNullOrEmpty(signing.Installer)) return;
        if (string.IsNullOrEmpty(signing.NotaryProfile))
        {
            Log.Warn("not notarized (no signing.notaryProfile): macOS may still warn after a download");
            return;
        }
        Log.Step("Notarizing (xcrun notarytool, a few minutes)");
        Shell.Run("xcrun", ["notarytool", "submit", productFile, "--keychain-profile", signing.NotaryProfile, "--wait"]);
        Shell.Run("xcrun", ["stapler", "staple", productFile]);
    }

    /// <summary>5. A checksum to publish next to the download.</summary>
    private static void WriteChecksum(BuildContext context, string productFile)
    {
        string sum;
        using (var stream = File.OpenRead(productFile)) sum = Convert.ToHexStringLower(SHA256.HashData(stream));
        var name = Path.GetFileName(productFile);
        File.WriteAllText(Path.Combine(context.OutDir, "SHA256SUMS.txt"), $"{sum}  {name}\n");
        var megabytes = new FileInfo(productFile).Length / 1024.0 / 1024.0;
        Console.WriteLine($"\n\e[32mInstaller ready:\e[0m {productFile} ({megabytes:0.0} MB)\nsha256 {sum}");
    }

    private static void Sign(BuildContext context, string path)
    {
        var identity = context.Signing.Application;
        if (string.IsNullOrEmpty(identity)) return;
        List<string> args =
        [
            "--force", "--timestamp", "--options", "runtime",
            "--entitlements", Path.Combine(context.MacOSDir, "entitlements.plist"),
            "--sign", identity,
        ];
        if (path.EndsWith(".app", StringComparison.Ordinal)) args.Add("--deep");
        args.Add(path);
        Shell.Run("codesign", args);
    }

    private static string InRoot(string root, string absolute) => Path.Combine(root, absolute.TrimStart('/'));

    private static List<string> PayloadFiles(string pkg) =>
        Shell.Capture("pkgutil", "--payload-files", pkg).Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();

    private static bool IsAppleDouble(string path) => Path.GetFileName(path).StartsWith("._", StringComparison.Ordinal);

    [GeneratedRegex("numberOfFiles=\"\\d+\"")]
    private static partial Regex NumberOfFiles();
}
