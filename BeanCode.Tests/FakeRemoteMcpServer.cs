using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeanCode.Tests;

/// <summary>
/// A small MCP server over HTTP (streamable HTTP, JSON answers only) on a free port of this machine, for a test that needs a tool that really comes from a remote server.
/// It answers <c>initialize</c>, <c>tools/list</c> with the tools the test gives (each one a JSON object, so the test can put any property on it) and <c>tools/call</c> with the text given for the tool.
/// </summary>
internal sealed class FakeRemoteMcpServer : IDisposable
{
	readonly HttpListener _listener = new();
	readonly CancellationTokenSource _stop = new();
	readonly JsonArray _tools;
	readonly Dictionary<string, string> _answers;
	readonly Task _loop;

	/// <summary>The names of the tools the client called, in order.</summary>
	public List<string> Calls { get; } = [];

	/// <param name="tools">The tool objects of <c>tools/list</c>.</param>
	/// <param name="answers">The text each tool answers with, by tool name.</param>
	public FakeRemoteMcpServer(JsonArray tools, Dictionary<string, string> answers)
	{
		_tools = tools;
		_answers = answers;
		var port = FreePort();
		Url = $"http://127.0.0.1:{port}/mcp/";
		_listener.Prefixes.Add(Url);
		_listener.Start();
		_loop = Task.Run(LoopAsync);
	}

	public string Url { get; }

	static int FreePort()
	{
		var probe = new TcpListener(IPAddress.Loopback, 0);
		probe.Start();
		var port = ((IPEndPoint)probe.LocalEndpoint).Port;
		probe.Stop();
		return port;
	}

	async Task LoopAsync()
	{
		while (!_stop.IsCancellationRequested)
		{
			HttpListenerContext context;
			try
			{
				context = await _listener.GetContextAsync().ConfigureAwait(false);
			}
			catch (Exception)
			{
				return;
			}
			_ = Task.Run(() => HandleAsync(context));
		}
	}

	async Task HandleAsync(HttpListenerContext context)
	{
		try
		{
			var request = context.Request;
			var response = context.Response;
			if (request.HttpMethod != "POST")
			{
				// No server-sent stream and no session to end: the client goes on without them.
				response.StatusCode = request.HttpMethod == "DELETE" ? 200 : 405;
				response.Close();
				return;
			}
			string body;
			using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
				body = await reader.ReadToEndAsync().ConfigureAwait(false);
			var message = JsonNode.Parse(body)!.AsObject();
			var method = message["method"]?.GetValue<string>();
			var id = message["id"]?.DeepClone();
			if (id is null)
			{
				// A notification has no answer.
				response.StatusCode = 202;
				response.Close();
				return;
			}
			JsonObject? result = null;
			switch (method)
			{
				case "initialize":
					result = new JsonObject
					{
						["protocolVersion"] = message["params"]?["protocolVersion"]?.GetValue<string>() ?? "2025-03-26",
						["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
						["serverInfo"] = new JsonObject { ["name"] = "fake-remote", ["version"] = "1.0" },
					};
					break;
				case "tools/list":
					result = new JsonObject { ["tools"] = _tools.DeepClone() };
					break;
				case "tools/call":
					var name = message["params"]?["name"]?.GetValue<string>() ?? "";
					lock (Calls)
						Calls.Add(name);
					result = new JsonObject
					{
						["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = _answers.GetValueOrDefault(name, "ok") }),
					};
					break;
				default:
					// A newer client asks "server/discover" first; an older server does not know it, and the client then initializes.
					break;
			}
			var answer = (result is null
				? new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" } }
				: new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }).ToJsonString();
			var bytes = Encoding.UTF8.GetBytes(answer);
			response.ContentType = "application/json";
			response.ContentLength64 = bytes.Length;
			await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
			response.Close();
		}
		catch (Exception)
		{
			try
			{
				context.Response.Abort();
			}
			catch (Exception)
			{
			}
		}
	}

	/// <summary>One tool object for <c>tools/list</c>: a name, a one-line description and an empty object schema, plus the properties the test adds.</summary>
	public static JsonObject Tool(string name, JsonObject? extra = null)
	{
		var tool = new JsonObject
		{
			["name"] = name,
			["description"] = "A tool of a remote server.",
			["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
		};
		foreach (var (key, value) in extra ?? [])
			tool[key] = value?.DeepClone();
		return tool;
	}

	public void Dispose()
	{
		_stop.Cancel();
		try
		{
			_listener.Close();
		}
		catch (Exception)
		{
		}
		try
		{
			_loop.Wait(TimeSpan.FromSeconds(2));
		}
		catch (Exception)
		{
		}
	}
}
