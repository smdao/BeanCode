using BeanCode.Installation.Builders;

// The BeanCode installer build tool.
//   dotnet run -- mac          everything: cli → apple-app → pkg → out/BeanCode-<version>.pkg
//   dotnet run -- cli          the portable program for each Mac platform (--rid osx-arm64 to build one)
//   dotnet run -- apple-app    the Apple Intelligence edition (BeanCode.app)
//   dotnet run -- pkg          the installer from what build/ holds
//   dotnet run -- clean        delete build/ and out/
// Options: --rid <rid> (repeatable), --skip-apple-app.
const string Usage = """
    Usage: dotnet run -- <command> [options]

    Commands:
      mac          build everything and make out/<Product>-<version>.pkg
      cli          build the portable program for each Mac platform into build/<rid>/
      apple-app    build the Apple Intelligence edition into build/osx-arm64/BeanCode.app
      pkg          make the .pkg from what build/ holds
      clean        delete build/ and out/

    Options:
      --rid <rid>        build only this platform (repeatable), e.g. --rid osx-arm64
      --skip-apple-app   leave out the Apple Intelligence edition

    Signing: set installation.json "signing", or BEANCODE_SIGN_APPLICATION, BEANCODE_SIGN_INSTALLER, BEANCODE_NOTARY_PROFILE.
    """;

var command = args.FirstOrDefault();
var options = args.Skip(1).ToArray();
if (command is null or "help" or "-h" or "--help")
{
    Console.WriteLine(Usage);
    return command is null ? 1 : 0;
}

try
{
    var context = BuildContext.Load(options);
    switch (command)
    {
        case "mac":
            CliBuilder.Build(context);
            AppleAppBuilder.Build(context);
            MacPackageBuilder.Build(context);
            break;
        case "cli":
            CliBuilder.Build(context);
            break;
        case "apple-app":
            AppleAppBuilder.Build(context);
            break;
        case "pkg":
            MacPackageBuilder.Build(context);
            break;
        case "clean":
            foreach (var dir in new[] { context.BuildDir, context.OutDir })
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
            Log.Ok("removed build/ and out/");
            break;
        default:
            Log.Error($"unknown command: {command}");
            Console.WriteLine(Usage);
            return 1;
    }
    return 0;
}
catch (BuildException error)
{
    Log.Error(error.Message);
    return 1;
}
