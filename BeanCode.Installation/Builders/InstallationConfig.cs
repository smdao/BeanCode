using System.Text.Json;

namespace BeanCode.Installation.Builders;

/// <summary>installation.json: what the installers are called, what they install and where, and how they are signed.</summary>
public sealed record InstallationConfig(
    string ProductName,
    string Version,
    string Identifier,
    string Command,
    string CliProject,
    MacOSConfig MacOS,
    SigningConfig Signing)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static InstallationConfig Load(string path)
    {
        var config = JsonSerializer.Deserialize<InstallationConfig>(File.ReadAllText(path), Options)
            ?? throw new BuildException($"{path} is empty");
        foreach (var (name, value) in new[]
                 {
                     ("productName", config.ProductName), ("version", config.Version), ("identifier", config.Identifier),
                     ("command", config.Command), ("cliProject", config.CliProject),
                 })
        {
            if (string.IsNullOrWhiteSpace(value)) throw new BuildException($"{path}: \"{name}\" is missing");
        }
        if (config.MacOS is null) throw new BuildException($"{path}: \"macos\" is missing");
        return config with { Signing = config.Signing ?? new SigningConfig(null, null, null) };
    }
}

public sealed record MacOSConfig(
    string InstallDir,
    string BinDir,
    string MinimumSystemVersion,
    string[] Platforms,
    string? AppleIntelligencePlatform,
    string? Icon);

/// <summary>Signing identities. Empty means: do not sign (a test build).</summary>
public sealed record SigningConfig(string? Application, string? Installer, string? NotaryProfile);
