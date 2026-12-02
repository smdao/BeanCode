using BeanCode.Harness.Core.Agent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.AI;

namespace BeanCode.Sdk;

/// <summary>The outcome of <see cref="AgentClient.CompactAsync"/>.</summary>
public sealed record CompactResult(bool Compacted, string Message, int TokensBefore, int TokensAfter);
