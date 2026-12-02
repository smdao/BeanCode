using System.Text.RegularExpressions;

namespace BeanCode.Installation.Builders;

/// <summary>
/// Where things are and what was asked for: the project folder (found from installation.json, so the tool works from any current
/// folder), the configuration, the command-line options and the signing identities.
/// </summary>
public sealed partial class BuildContext
{
    private readonly string[] _options;

    private BuildContext(string root, InstallationConfig config, string[] options)
    {
        Root = root;
        Config = config;
        _options = options;
        CliProject = Path.GetFullPath(Path.Combine(root, config.CliProject));
        BuildDir = Path.Combine(root, "build");
        OutDir = Path.Combine(root, "out");
        MacOSDir = Path.Combine(root, "macos");
        // Environment variables win over installation.json, so CI can keep identities out of the repository.
        Signing = new SigningConfig(
            FirstSet(Environment.GetEnvironmentVariable("BEANCODE_SIGN_APPLICATION"), config.Signing.Application),
            FirstSet(Environment.GetEnvironmentVariable("BEANCODE_SIGN_INSTALLER"), config.Signing.Installer),
            FirstSet(Environment.GetEnvironmentVariable("BEANCODE_NOTARY_PROFILE"), config.Signing.NotaryProfile));
    }

    public string Root { get; }
    public InstallationConfig Config { get; }
    public string CliProject { get; }
    public string BuildDir { get; }
    public string OutDir { get; }
    public string MacOSDir { get; }
    public SigningConfig Signing { get; }

    public static BuildContext Load(string[] options)
    {
        var root = FindRoot() ?? throw new BuildException("installation.json not found (run the tool from BeanCode.Installation)");
        return new BuildContext(root, InstallationConfig.Load(Path.Combine(root, "installation.json")), options);
    }

    public bool Has(string option) => _options.Contains(option);

    /// <summary>The macOS platforms to build: --rid &lt;rid&gt; (repeatable) narrows the list in installation.json.</summary>
    public IReadOnlyList<string> MacPlatforms()
    {
        var rids = _options.Select((option, i) => option == "--rid" && i + 1 < _options.Length ? _options[i + 1] : null)
            .OfType<string>()
            .ToHashSet();
        return rids.Count == 0 ? Config.MacOS.Platforms : Config.MacOS.Platforms.Where(rids.Contains).ToList();
    }

    /// <summary>A path relative to the project folder, for messages.</summary>
    public string Relative(string path) => Path.GetRelativePath(Root, path);

    /// <summary>Replaces @NAME@ placeholders in installer templates (scripts, launcher, distribution.xml, pages).</summary>
    public string Fill(string text, IReadOnlyDictionary<string, string>? extra = null)
    {
        var values = new Dictionary<string, string>
        {
            ["PRODUCT"] = Config.ProductName,
            ["VERSION"] = Config.Version,
            ["IDENTIFIER"] = Config.Identifier,
            ["COMMAND"] = Config.Command,
            ["INSTALL_DIR"] = Config.MacOS.InstallDir,
            ["BIN_DIR"] = Config.MacOS.BinDir,
            ["MIN_OS"] = Config.MacOS.MinimumSystemVersion,
        };
        if (extra is not null)
        {
            foreach (var (key, value) in extra) values[key] = value;
        }
        return Placeholder().Replace(text, match => values.TryGetValue(match.Groups[1].Value, out var value) ? value : match.Value);
    }

    /// <summary>Writes a template with its placeholders filled in, with the given Unix permissions.</summary>
    public void WriteTemplate(string source, string target, UnixFileMode mode, IReadOnlyDictionary<string, string>? extra = null)
    {
        File.WriteAllText(target, Fill(File.ReadAllText(source), extra));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, mode);
    }

    public const UnixFileMode Executable =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    public const UnixFileMode Readable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private static string? FindRoot()
    {
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "installation.json"))) return dir.FullName;
            }
        }
        return null;
    }

    private static string? FirstSet(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    [GeneratedRegex("@([A-Z_]+)@")]
    private static partial Regex Placeholder();
}
