using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
namespace BeanCode.Sdk;

public enum PlanStatus { Pending, InProgress, Done }

/// <param name="Description">More detail about the step; null when there is none (older saved lists have none).</param>
/// <param name="ActiveForm">The step in the present continuous, for the spinner while it is in progress ("Running tests"); null when there is none.</param>
public sealed record PlanStep(string Text, PlanStatus Status, int Id = 0, string? Description = null, string? ActiveForm = null);

public sealed record Source(string Title, string Url);
