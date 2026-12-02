namespace BeanCode.Installation.Builders;

/// <summary>
/// Builds BeanCode.Cli from source as one self-contained executable per macOS platform: build/&lt;rid&gt;/beancode.
/// The Mac that installs it needs nothing else (no .NET, no Node.js).
/// </summary>
public static class CliBuilder
{
    public static void Build(BuildContext context)
    {
        var config = context.Config;
        if (!File.Exists(context.CliProject))
            throw new BuildException($"BeanCode.Cli project not found: {context.CliProject} (cliProject in installation.json)");

        foreach (var rid in context.MacPlatforms())
        {
            var output = Path.Combine(context.BuildDir, rid);
            var publish = Path.Combine(output, "publish");
            if (Directory.Exists(output)) Directory.Delete(output, recursive: true);
            Directory.CreateDirectory(publish);

            Log.Step($"BeanCode.Cli {config.Version} for {rid} → {context.Relative(Path.Combine(output, config.Command))}");
            // Run from the project's folder, so its global.json picks the .NET SDK (not a preview installed on the build machine).
            Shell.Run("dotnet",
            [
                "publish", context.CliProject,
                "-c", "Release",
                "-r", rid,
                "--self-contained", "true",
                "-p:PublishSingleFile=true",
                "-p:IncludeNativeLibrariesForSelfExtract=true",
                "-p:EnableCompressionInSingleFile=true",
                "-p:DebugType=none",
                "-p:BeanCodeCliBuild=true",
                $"-p:Version={config.Version}",
                "-o", publish,
                "-nologo",
            ], workingDirectory: Path.GetDirectoryName(context.CliProject));

            var program = Path.Combine(publish, "BeanCode.Cli");
            if (!File.Exists(program)) throw new BuildException($"dotnet publish did not produce {program}");
            File.Move(program, Path.Combine(output, config.Command));
            Directory.Delete(publish, recursive: true);
            Log.Ok(context.Relative(Path.Combine(output, config.Command)));
        }
    }
}
