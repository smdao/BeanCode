using System.Text.Json.Serialization;

namespace BeanCode.Harness.Core.Events;

public enum ToolExecutionStatus
{
    [JsonStringEnumMemberName("not_started")] NotStarted,
    [JsonStringEnumMemberName("success")] Success,
    [JsonStringEnumMemberName("error")] Error,
    [JsonStringEnumMemberName("cancelled")] Cancelled,
}
