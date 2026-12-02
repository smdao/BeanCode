using BeanCode.Harness.Core.Agent;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace BeanCode.Sdk;

/// <summary>How much of the model's context window a conversation uses, split by part.</summary>
public sealed record ContextUsage(int Instructions, int Tools, int History, int Current, int Budget, int ToolCount = 0)
{
	public int Total => Instructions + Tools + History + Current;

	public double Fraction => Budget <= 0 ? 0 : Math.Min(1, (double)Total / Budget);
}
