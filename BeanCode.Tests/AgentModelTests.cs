using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

public class AgentModelTests
{
	static IChatClient Unused() => throw new InvalidOperationException("The chat client should not be created.");

	[Fact]
	public void FirstAvailable_skips_models_that_cannot_run()
	{
		var missing = AgentModels.LocalModel("bitnet", Unused, isAvailable: () => false);
		var present = AgentModels.LocalModel("other", Unused);

		Assert.Same(present, AgentModels.FirstAvailable(missing, present));
		Assert.Null(AgentModels.FirstAvailable(missing));
	}

	[Fact]
	public void LocalModel_gets_small_model_limits_and_lazy_tools()
	{
		var model = AgentModels.LocalModel("bitnet", Unused, contextTokens: 8_192);

		Assert.True(model.LazyToolLoading);
		Assert.Equal(8_192, model.DefaultRuntime().ContextTokens);
		Assert.Equal(5_000, model.DefaultRuntime().MaxToolResultChars);
	}

	[Fact]
	public void The_client_takes_its_defaults_from_the_model_and_does_not_create_the_chat_client()
	{
		var data = Path.Combine(Path.GetTempPath(), "crewdaemon-model-test-" + Guid.NewGuid().ToString("N"));
		try
		{
			var local = AgentModels.LocalModel("bitnet", Unused);
			var remote = AgentModels.OpenAICompatibleModel("http://localhost:11434/v1", "llama");

			Assert.True(new AgentClient(new AgentClientOptions { Model = local, DataPath = data }).LazyToolLoading);
			Assert.False(new AgentClient(new AgentClientOptions { Model = remote, DataPath = data }).LazyToolLoading);
		}
		finally
		{
			if (Directory.Exists(data))
				Directory.Delete(data, true);
		}
	}

	[Fact]
	public void FromClient_keeps_the_client_runtime_and_tool_loading()
	{
		var chat = new FakeChat();
		var runtime = AgentOptions.ForAppleIntelligence();
		var model = AgentModels.FromClient("fake", chat, runtime, lazyToolLoading: true);

		Assert.Same(chat, model.CreateClient());
		Assert.Same(runtime, model.DefaultRuntime());
		Assert.True(model.LazyToolLoading);
		Assert.True(model.IsAvailable);
	}

	[Fact]
	public void OpenAICompatibleModel_uses_the_runtime_it_is_given()
	{
		var runtime = AgentOptions.ForOpenAICompatible(ReasoningEffort.None);
		var model = AgentModels.OpenAICompatibleModel("http://localhost:1234/v1", "m", runtime: () => runtime);

		Assert.Same(runtime, model.DefaultRuntime());
		Assert.False(model.LazyToolLoading);
	}

	sealed class FakeChat : IChatClient
	{
		public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
		public object? GetService(Type serviceType, object? serviceKey = null) => null;
		public void Dispose() { }
	}
}
