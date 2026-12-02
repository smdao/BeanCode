using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using Xunit;
using System.Net;
using System.Text;
using Microsoft.Extensions.AI;

namespace BeanCode.Tests;

public class CloudChatClientTests
{
	const string Reply = """{"id":"x","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}""";

	static FakeHandler Handler() => new(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Reply, Encoding.UTF8, "application/json") });

	static async Task<HttpRequestMessage> SendAsync(string? key) => (await SendAsyncWithHandler(key)).Request;

	static async Task<(HttpRequestMessage Request, FakeHandler Handler)> SendAsyncWithHandler(string? key)
	{
		var handler = Handler();
		var client = CloudChatClient.Create("https://api.example.com/v1", "m", key, new HttpClient(handler));
		var response = await client.GetResponseAsync("hi");
		Assert.Equal("ok", response.Text);
		return (Assert.Single(handler.Requests), handler);
	}

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("   ")]
	public async Task A_provider_without_a_key_gets_no_Authorization_header(string? key)
	{
		var request = await SendAsync(key);
		Assert.Null(request.Headers.Authorization);
		Assert.False(request.Headers.Contains("Authorization"));
	}

	[Fact]
	public async Task A_provider_with_a_key_gets_it_as_Bearer()
	{
		var request = await SendAsync("  sk-123 ");
		Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
		Assert.Equal("sk-123", request.Headers.Authorization.Parameter);
	}

	[Fact]
	public async Task The_request_goes_to_the_endpoint_and_names_the_model()
	{
		var (request, handler) = await SendAsyncWithHandler(null);
		Assert.Equal("https://api.example.com/v1/chat/completions", request.RequestUri!.ToString());
		Assert.Contains("\"model\":\"m\"", handler.Bodies.Single());
	}

	[Theory]
	[InlineData("not a url", "m")]
	[InlineData("https://api.example.com/v1", "")]
	[InlineData("https://api.example.com/v1", "  ")]
	public void A_bad_endpoint_or_model_is_refused(string endpoint, string model)
	{
		Assert.Throws<ArgumentException>(() => CloudChatClient.Create(endpoint, model, null));
	}
}
