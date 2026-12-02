using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using System.Net;
using System.Text;

namespace BeanCode.Tests;

/// <summary>Answers HTTP requests without the network, and keeps what was asked.</summary>
sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
{
	public List<HttpRequestMessage> Requests { get; } = [];

	/// <summary>The body of each request, read while it could still be read (a sent request's content is disposed).</summary>
	public List<string> Bodies { get; } = [];

	protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
	{
		Requests.Add(request);
		Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
		cancellationToken.ThrowIfCancellationRequested();
		return answer(request);
	}

	public static FakeHandler Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
		new(_ => new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });

	public static FakeHandler Throw(Exception ex) => new(_ => throw ex);
}
