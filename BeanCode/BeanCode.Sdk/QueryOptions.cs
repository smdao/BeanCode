using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.AI;

namespace BeanCode.Sdk;

/// <summary>Options for one query.</summary>
/// <param name="Skill">Run this skill (see <see cref="AgentClient.Skills"/>) on the prompt, the way /name does in the app.</param>
/// <param name="Loop">This query is one run of a loop (the /loop command). The agent is told so, and a self-paced loop gets ScheduleWakeup.</param>
/// <param name="Attachments">Images sent with the prompt, for a model that takes them. Other kinds of file are ignored. The saved conversation keeps a
/// one-line note for each image (<c>[image: name]</c>), never the bytes.</param>
public sealed record QueryOptions(string? Skill = null, LoopRun? Loop = null, IReadOnlyList<QueryAttachment>? Attachments = null);

/// <summary>A file sent with a prompt (<see cref="QueryOptions.Attachments"/>).</summary>
/// <param name="Data">The bytes of the file.</param>
/// <param name="MediaType">For example <c>image/png</c>. Only <c>image/*</c> reaches the model.</param>
/// <param name="Name">What to call it in the saved conversation, for example the file name; null uses the media type.</param>
public sealed record QueryAttachment(ReadOnlyMemory<byte> Data, string MediaType, string? Name = null);
