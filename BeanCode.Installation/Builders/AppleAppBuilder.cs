namespace BeanCode.Installation.Builders;

/// <summary>
/// Builds the Apple Intelligence edition of BeanCode.Cli (BeanCode.app, macOS 26+ on Apple silicon) into
/// build/&lt;appleIntelligencePlatform&gt;/BeanCode.app. The installed `beancode` command prefers it where it can run.
/// Needs a Mac with Xcode and the .NET macos workload (dotnet workload install macos). --skip-apple-app leaves it out.
/// </summary>
public static class AppleAppBuilder
{
    public static void Build(BuildContext context)
    {
        var config = context.Config;
        var rid = config.MacOS.AppleIntelligencePlatform;
        var target = rid is null ? null : Path.Combine(context.BuildDir, rid, "BeanCode.app");

        if (target is null || context.Has("--skip-apple-app"))
        {
            if (target is not null && Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Log.Warn("Apple Intelligence app skipped: the installer will ship the portable program only.");
            return;
        }
        if (!OperatingSystem.IsMacOS()) throw new BuildException("the Apple Intelligence app can only be built on a Mac (or pass --skip-apple-app)");

        Log.Step($"BeanCode.app (Apple Intelligence) for {rid} → {context.Relative(target)} (linking takes 1–3 minutes with no progress shown)");
        var projectDir = Path.GetDirectoryName(context.CliProject)!;
        Shell.Run("dotnet",
        [
            "build", context.CliProject,
            "-c", "Release",
            "-p:BeanCodeMacOSBuild=true",
            $"-p:Version={config.Version}",
            $"-p:ApplicationDisplayVersion={config.Version}",
            $"-p:ApplicationVersion={config.Version}",
            "-nologo",
            "-v", "q",
        ], workingDirectory: projectDir);

        // dotnet builds the bundle inside the project's own bin folder; ditto copies it out and keeps the framework's symbolic links.
        var built = Path.Combine(projectDir, "bin", "Release", "net10.0-macos", rid!, "BeanCode.app");
        if (!Directory.Exists(built))
            throw new BuildException($"no BeanCode.app in {Path.GetDirectoryName(built)} (it needs Xcode and: dotnet workload install macos)");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        Shell.Run("ditto", [built, target]);
        AddIcon(context, target);
        Log.Ok(context.Relative(target));
    }

    /// <summary>
    /// Makes the app's icon from installation.json's "icon" picture. Changing the bundle breaks the signature dotnet gave it, so the
    /// app is signed again (ad hoc, keeping its entitlements); with a Developer ID, the pkg step signs over this.
    /// </summary>
    private static void AddIcon(BuildContext context, string app)
    {
        if (string.IsNullOrWhiteSpace(context.Config.MacOS.Icon)) return;
        var picture = Path.GetFullPath(Path.Combine(context.Root, context.Config.MacOS.Icon));
        if (!File.Exists(picture)) throw new BuildException($"the icon picture is missing: {picture}");

        var iconset = Path.Combine(context.BuildDir, "AppIcon.iconset");
        if (Directory.Exists(iconset)) Directory.Delete(iconset, recursive: true);
        Shell.Run("xcrun", ["swift", Path.Combine(context.MacOSDir, "make-icon.swift"), picture, iconset]);
        var resources = Path.Combine(app, "Contents", "Resources");
        Directory.CreateDirectory(resources);
        Shell.Run("iconutil", ["-c", "icns", iconset, "-o", Path.Combine(resources, "AppIcon.icns")]);
        Directory.Delete(iconset, recursive: true);

        Shell.Run("plutil", ["-replace", "CFBundleIconFile", "-string", "AppIcon", Path.Combine(app, "Contents", "Info.plist")]);
        Shell.Run("codesign", ["--force", "--sign", "-", "--preserve-metadata=entitlements", app]);
        Log.Ok($"icon from {context.Relative(picture)}");
    }
}
