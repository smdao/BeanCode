namespace BeanCode.Installation.Builders;

/// <summary>A build step failed; the message says why. Program prints it and exits with 1.</summary>
public sealed class BuildException(string message) : Exception(message);

public static class Log
{
    public static void Step(string text) => Console.WriteLine($"\n▸ {text}");
    public static void Ok(string text) => Console.WriteLine($"\e[32m✓\e[0m {text}");
    public static void Warn(string text) => Console.WriteLine($"\e[33m! {text}\e[0m");
    public static void Error(string text) => Console.Error.WriteLine($"\e[31m✗ {text}\e[0m");
}
