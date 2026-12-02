namespace BeanCode.Harness.Core;

/// <summary>
/// Builds the <see cref="HarnessConfig"/> of a session whose state (todo lists, persisted oversized tool results) lives under one directory.
/// A host that wants those files elsewhere sets the paths on <see cref="HarnessConfigOptions"/> itself.
/// </summary>
public static class HarnessConfigBuilder
{
    /// <summary>The default state directory of a session: <c>&lt;temp&gt;/beancode-harness/&lt;sessionId&gt;</c> (nothing is created until a tool writes).</summary>
    public static string DefaultStateDirectory(string sessionId) =>
        Path.Combine(Path.GetTempPath(), "beancode-harness", sessionId);

    /// <summary>
    /// A config for <paramref name="workspace"/> whose <c>RuntimeDir</c> and <c>ProjectTempDir</c> are <paramref name="stateDirectory"/> and
    /// whose <c>ToolResultsDir</c> is <c>&lt;stateDirectory&gt;/tool-results</c>. <paramref name="configure"/> runs afterwards and may override any of it.
    /// </summary>
    public static HarnessConfig Create(string workspace, string stateDirectory, Action<HarnessConfigOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        var fullState = Path.GetFullPath(stateDirectory);
        return HarnessConfig.Create(workspace, options =>
        {
            options.RuntimeDir = fullState;
            options.ProjectTempDir = fullState;
            options.ToolResultsDir = Path.Combine(fullState, "tool-results");
            configure?.Invoke(options);
        });
    }
}
