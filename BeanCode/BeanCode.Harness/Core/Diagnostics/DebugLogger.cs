namespace BeanCode.Harness.Core.Diagnostics;

/// <summary>
/// Minimal debug logger (plan A-22) replacing upstream's <c>createDebugLogger</c>: writes only to the file
/// named by the <c>BEANCODE_DEBUG_LOG_FILE</c> environment variable, is off by default and never writes to
/// stdout or stderr. Never pass secrets to it.
/// </summary>
public sealed class DebugLogger
{
    public const string LogFileEnvironmentVariable = "BEANCODE_DEBUG_LOG_FILE";

    private static readonly Lock FileGate = new();

    // The conversation whose work this async flow does, so lines of several sessions in one file can be told apart.
    private static readonly AsyncLocal<string?> CurrentSession = new();

    private readonly string _tag;
    private readonly Func<string?> _logFile;

    private DebugLogger(string tag, Func<string?> logFile)
    {
        _tag = tag;
        _logFile = logFile;
    }

    /// <summary>A logger whose target file is read from the environment on every write.</summary>
    public static DebugLogger Create(string tag) =>
        new(tag, static () => Environment.GetEnvironmentVariable(LogFileEnvironmentVariable));

    /// <summary>A logger with an explicit target file (tests); <c>null</c> disables it.</summary>
    public static DebugLogger CreateForFile(string tag, string? logFile) => new(tag, () => logFile);

    /// <summary>
    /// Marks every line written by the code that runs from here (and by the tasks it starts) with the first six characters of <paramref name="sessionId"/>:
    /// <c>[AGENT_LOOP] [sess 21622c]</c>. Dispose the result to restore the earlier mark.
    /// </summary>
    public static IDisposable ForSession(string? sessionId)
    {
        var before = CurrentSession.Value;
        CurrentSession.Value = string.IsNullOrEmpty(sessionId) ? null : sessionId;
        return new Restore(before);
    }

    private sealed class Restore(string? before) : IDisposable
    {
        public void Dispose() => CurrentSession.Value = before;
    }

    public void Debug(string message) => Write("DEBUG", message);

    public void Info(string message) => Write("INFO", message);

    public void Warn(string message) => Write("WARN", message);

    public void Error(string message) => Write("ERROR", message);

    private void Write(string level, string message)
    {
        var path = _logFile();
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            var session = CurrentSession.Value;
            var mark = session is null ? "" : $" [sess {(session.Length > 6 ? session[..6] : session)}]";
            var line = $"{DateTimeOffset.UtcNow:O} [{level}] [{_tag}]{mark} {message}{Environment.NewLine}";
            lock (FileGate)
            {
                File.AppendAllText(path, line);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Logging must never break the caller.
        }
    }
}
