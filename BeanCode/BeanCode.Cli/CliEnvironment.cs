using Microsoft.Extensions.AI;

namespace BeanCode.Cli;

/// <summary>
/// The process facts <see cref="CliApp"/> reads, as one injectable object so tests run the CLI in-process without touching the real
/// environment variables, working directory or terminal.
/// </summary>
public sealed record CliEnvironment
{
    public Func<string, string?> GetEnvironmentVariable { get; init; } = static name => Environment.GetEnvironmentVariable(name);

    public string CurrentDirectory { get; init; } = Directory.GetCurrentDirectory();

    /// <summary>
    /// Whether stdin is a terminal a person types into. An injected reader counts as one (the default); <c>Program</c> passes
    /// <c>!Console.IsInputRedirected</c>. When it is false nobody can be asked: a tool that needs approval is declined.
    /// </summary>
    public bool StdinIsTerminal { get; init; } = true;

    /// <summary>Where conversations are saved, one folder per workspace; null: <c>~/.beancode/projects</c>. Tests point it at a temp folder.</summary>
    public string? SessionsRoot { get; init; }

    /// <summary>The BeanCode settings file read for any value no option and no variable gave; null: <c>~/.beancode/settings.json</c>. Tests point it at a temp file.</summary>
    public string? SettingsPath { get; init; }

    /// <summary>
    /// Whether the interactive interface may open: stdin and stdout are a terminal. <c>Program</c> sets it; it is false by default, so a run
    /// without a prompt is a usage error in tests unless they ask for the interface.
    /// </summary>
    public bool CanRunInteractive { get; init; }

    /// <summary>The terminal the interactive interface draws on (tests pass a fake one); null uses the real terminal.</summary>
    internal Func<Tui.ITerminal>? Terminal { get; init; }

    /// <summary>Where typed prompts are kept between runs; null keeps them for the run only. <c>Program</c> passes <c>~/.beancode/history.jsonl</c>.</summary>
    public string? HistoryPath { get; init; }

    /// <summary>
    /// Where the folders the user trusts are saved; the interactive interface asks before it works in any other folder. Null trusts every
    /// folder without asking (tests). <c>Program</c> passes <c>~/.beancode/trusted-folders.json</c>.
    /// </summary>
    public string? TrustStorePath { get; init; }

    /// <summary>
    /// The person's BeanCode folder, which holds their own BEANCODE.md and rules/; null: the folder of <c>settings.json</c> (<c>~/.beancode</c>, or
    /// <c>$BEANCODE_CONFIG_DIR</c>).
    /// </summary>
    public string? ConfigFolder { get; init; }

    /// <summary>Replaces the model (tests); null uses the OpenAI-compatible server of the options.</summary>
    public Func<IChatClient>? ChatClient { get; init; }

    /// <summary>Reads the Anthropic Directory for the plugin screen; null leaves it out (tests). <c>Program</c> passes the public catalog.</summary>
    public Func<string, CancellationToken, Task<IReadOnlyList<BeanCode.Sdk.DirectoryListing>>>? PluginDirectory { get; init; }
}
