using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;

namespace BeanCode.Sdk;

/// <summary>
/// A model the agent can talk to, together with what the agent loop needs to know about it: whether it can run here, the limits
/// that suit it and whether it should start with <c>find_tools</c> only. Apple Intelligence, a BitNet build and an OpenAI-compatible
/// server are all <see cref="IAgentModel"/>s, so the agent never asks which one it has. Set one with <see cref="AgentClientOptions.Model"/>
/// or pick the first that works with <see cref="AgentModels.FirstAvailable"/>.
/// </summary>
public interface IAgentModel
{
	/// <summary>A short name for the model, used as the model name when the chat client reports none.</summary>
	string Name { get; }

	/// <summary>True when this model can run on this device right now (the platform supports it and its files are there).</summary>
	bool IsAvailable { get; }

	/// <summary>The chat client the agent calls. Called once, when the first query needs it.</summary>
	IChatClient CreateClient();

	/// <summary>The limits that suit the model, used unless <see cref="AgentClientOptions.Runtime"/> is set.</summary>
	AgentOptions DefaultRuntime();

	/// <summary>Whether the agent starts with <c>find_tools</c> only. True for models with a small context window.</summary>
	bool LazyToolLoading { get; }
}
