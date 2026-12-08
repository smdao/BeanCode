using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
namespace BeanCode.Harness.Skills;

/// <summary>
/// A skill started with /name. Its instructions go to the model as part of the system prompt, so the chat
/// shows only what the user typed; <paramref name="Steps"/> become the plan card, and each successful call of
/// <paramref name="AdvanceOn"/> ticks one of them. <paramref name="Tools"/>, when set, is the whole tool set of the run.
/// </summary>
internal sealed record SkillRun(string Name, string Instructions, IReadOnlyList<string> Steps, string? AdvanceOn, IReadOnlyList<string>? Tools = null) : ISkillRun;
