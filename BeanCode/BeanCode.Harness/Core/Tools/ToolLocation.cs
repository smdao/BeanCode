namespace BeanCode.Harness.Core.Tools;

/// <summary>A file system location a tool will affect.</summary>
public sealed record ToolLocation(string Path, int? Line = null);
