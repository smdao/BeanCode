using Xunit;
using BeanCode.Harness.Core.Utils;

namespace BeanCode.Tests;

/// <summary>
/// A unique temporary directory (symlinks of the temp root resolved, so it is canonical) that is deleted on
/// dispose. Tests never touch the repository working tree.
/// </summary>
public sealed class TempWorkspace : IDisposable
{
    public TempWorkspace()
    {
        var created = Path.Combine(Path.GetTempPath(), "beancode-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(created);
        Root = PathUtils.RealpathNearestExisting(created);
    }

    /// <summary>The canonical absolute path of the directory.</summary>
    public string Root { get; }

    public string PathOf(string relative) => Path.Combine(Root, relative);

    public string WriteFile(string relative, string content)
    {
        var path = PathOf(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public string CreateDirectory(string relative)
    {
        var path = PathOf(relative);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Creates a symbolic link <paramref name="relative"/> pointing at <paramref name="target"/>.</summary>
    public string Symlink(string relative, string target)
    {
        var path = PathOf(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.CreateSymbolicLink(path, target);
        return path;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }
}