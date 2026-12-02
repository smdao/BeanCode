using BeanCode.Harness.Core.Tools;

namespace BeanCode.Harness.Core.Scheduling;

/// <summary>Live output of a running tool call (<c>OutputUpdateHandler</c> of <c>coreToolScheduler.ts</c>).</summary>
public delegate void OutputUpdateHandler(string toolCallId, ToolResultDisplay outputChunk);
