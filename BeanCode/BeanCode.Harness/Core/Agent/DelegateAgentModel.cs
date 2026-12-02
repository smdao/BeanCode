using BeanCode.Sdk;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Core.Agent;

/// <summary>An <see cref="IAgentModel"/> made from delegates, so a new model needs no class of its own.</summary>
internal sealed class DelegateAgentModel(
	string name,
	Func<bool> isAvailable,
	Func<IChatClient> create,
	Func<AgentOptions> runtime,
	bool lazyToolLoading) : IAgentModel
{
	public string Name => name;
	public bool IsAvailable => isAvailable();
	public IChatClient CreateClient() => create();
	public AgentOptions DefaultRuntime() => runtime();
	public bool LazyToolLoading => lazyToolLoading;
}
