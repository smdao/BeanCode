using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using Microsoft.Extensions.AI;
using System.Net;
using System.Net.Sockets;

namespace BeanCode.Harness.Tools;

internal static class Http
{
	public const string BrowserUserAgent =
		"Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/26.0 Safari/605.1.15";

	const int Attempts = 3;
	const string BlockedPrefix = "blocked:";
	static readonly Lazy<HttpClient> s_safe = new(CreateSafeClient);

	/// <summary>One shared client; per-request timeouts are applied with cancellation tokens.</summary>
	public static HttpClient Client { get; } = CreateClient();

	static HttpClient CreateClient()
	{
		var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
		ApplyHeaders(client);
		return client;
	}

	static void ApplyHeaders(HttpClient client)
	{
		client.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUserAgent);
		client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9,vi;q=0.8");
	}

	/// <summary>
	/// A client that never follows redirects by itself and refuses to connect to localhost or
	/// private addresses, checked on the address actually connected to (so DNS tricks cannot bypass it).
	/// </summary>
	static HttpClient CreateSafeClient()
	{
		var handler = new SocketsHttpHandler
		{
			AllowAutoRedirect = false,
			AutomaticDecompression = DecompressionMethods.All,
			ConnectTimeout = TimeSpan.FromSeconds(15),
			ConnectCallback = ConnectToPublicAddressAsync,
		};
		var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
		ApplyHeaders(client);
		return client;
	}

	static async ValueTask<Stream> ConnectToPublicAddressAsync(SocketsHttpConnectionContext context, CancellationToken ct)
	{
		var host = context.DnsEndPoint.Host;
		var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
		var allowed = addresses.Where(a => !PrivateNetwork.IsPrivate(a)).ToArray();
		if (allowed.Length == 0)
			throw new HttpRequestException($"{BlockedPrefix} {host} is on localhost or a private network");

		var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
		try
		{
			await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, ct);
			return new NetworkStream(socket, ownsSocket: true);
		}
		catch
		{
			socket.Dispose();
			throw;
		}
	}

	/// <summary>
	/// GET with retries for network errors and 429/502/503/504. When <paramref name="blockPrivate"/> is set,
	/// every redirect is followed by hand and checked, so a public page cannot bounce the request
	/// to localhost or a private network.
	/// </summary>
	public static async Task<HttpResponseMessage> GetAsync(Uri uri, bool blockPrivate, CancellationToken ct, int maxRedirects = 5)
	{
		var client = blockPrivate ? s_safe.Value : Client;
		var current = uri;
		for (var hop = 0; ; hop++)
		{
			if (blockPrivate && await PrivateNetwork.IsPrivateHostAsync(current, ct))
				throw new HttpRequestException($"{BlockedPrefix} URLs on localhost or private networks are not allowed");

			var response = await SendWithRetryAsync(client, current, ct);
			if (!blockPrivate || (int)response.StatusCode is < 300 or >= 400 || response.Headers.Location is null)
				return response;

			if (hop >= maxRedirects)
			{
				response.Dispose();
				throw new HttpRequestException("too many redirects");
			}
			var next = new Uri(current, response.Headers.Location);
			response.Dispose();
			if (next.Scheme is not ("http" or "https"))
				throw new HttpRequestException($"{BlockedPrefix} redirect to {next.Scheme}");
			current = next;
		}
	}

	static async Task<HttpResponseMessage> SendWithRetryAsync(HttpClient client, Uri uri, CancellationToken ct)
	{
		for (var attempt = 1; ; attempt++)
		{
			try
			{
				var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
				if (attempt < Attempts && response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway
					or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
				{
					response.Dispose();
					await Task.Delay(attempt * 800, ct);
					continue;
				}
				return response;
			}
			catch (HttpRequestException ex) when (attempt < Attempts && !ct.IsCancellationRequested && !ex.Message.StartsWith(BlockedPrefix, StringComparison.Ordinal))
			{
				await Task.Delay(attempt * 800, ct);
			}
		}
	}
}
