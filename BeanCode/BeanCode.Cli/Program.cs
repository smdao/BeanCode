using System.Runtime.InteropServices;

namespace BeanCode.Cli;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        RestoreWorkingDirectory();
        using var cancel = new CancellationTokenSource();
        var presses = 0;

        void Cancel()
        {
            // First Ctrl+C (or SIGTERM): cancel the run and let it wind down. Second Ctrl+C: stop at once.
            if (Interlocked.Increment(ref presses) == 1)
            {
                cancel.Cancel();
            }
            else
            {
                Environment.Exit(CliExitCodes.Cancelled);
            }
        }

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Cancel();
        };

        using var sigterm = RegisterSigterm(Cancel);
        try
        {
            return await CliApp.RunAsync(args, Console.In, Console.Out, Console.Error, cancel.Token,
                new CliEnvironment
                {
                    StdinIsTerminal = !Console.IsInputRedirected,
                    CanRunInteractive = !Console.IsInputRedirected && !Console.IsOutputRedirected,
                    HistoryPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".beancode", "history.jsonl"),
                    // In the BeanCode config folder, so $BEANCODE_CONFIG_DIR moves it with settings.json and the saved conversations.
                    TrustStorePath = Path.Combine(Path.GetDirectoryName(BeanCode.Sdk.SessionStore.DefaultRoot)!, "trusted-folders.json"),
                    PluginDirectory = BeanCode.Sdk.PluginDirectory.AllAsync,
                }).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // stdout or stderr was closed under us (a broken pipe): nothing more can be said.
            return CliExitCodes.Error;
        }
    }

    /// <summary>
    /// The macOS build runs from inside BeanCode.app, and the app launcher changes the current directory to the bundle. The shell's
    /// directory is still in PWD: go back to it, so the workspace is the folder the command was typed in.
    /// </summary>
    private static void RestoreWorkingDirectory()
    {
        if (!OperatingSystem.IsMacOS())
            return;
        // /tmp, /var and /etc are /private/tmp... on macOS, and the two paths may name the same folder differently.
        static string Canonical(string path) => path.StartsWith("/private/", StringComparison.Ordinal) ? path["/private".Length..] : path;
        var current = Canonical(Directory.GetCurrentDirectory());
        var baseDirectory = Canonical(AppContext.BaseDirectory);
        var bundle = baseDirectory.IndexOf(".app/", StringComparison.Ordinal) is var at and > 0 ? baseDirectory[..(at + 4)] : null;
        if (bundle is null || !current.StartsWith(bundle, StringComparison.Ordinal))
            return;
        if (Environment.GetEnvironmentVariable("PWD") is { Length: > 0 } pwd && Directory.Exists(pwd))
            Directory.SetCurrentDirectory(pwd);
    }

    /// <summary>SIGTERM cancels like the first Ctrl+C; a platform without POSIX signals just has no registration.</summary>
    private static PosixSignalRegistration? RegisterSigterm(Action cancel)
    {
        try
        {
            return PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
            {
                context.Cancel = true;
                cancel();
            });
        }
        catch (PlatformNotSupportedException)
        {
            return null;
        }
    }
}
