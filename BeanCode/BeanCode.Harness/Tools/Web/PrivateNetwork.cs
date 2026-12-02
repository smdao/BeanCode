using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using Microsoft.Extensions.AI;
using System.Net;
using System.Net.Sockets;

namespace BeanCode.Harness.Tools;

/// <summary>Tells whether a URL points into the user's own network, which the agent's web tools refuse to open.</summary>
internal static class PrivateNetwork
{
	public static async Task<bool> IsPrivateHostAsync(Uri uri, CancellationToken ct)
	{
		if (uri.IsLoopback || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
			return true;
		IPAddress[] addresses;
		if (IPAddress.TryParse(uri.Host, out var literal))
			addresses = [literal];
		else
		{
			try
			{
				addresses = await Dns.GetHostAddressesAsync(uri.Host, ct);
			}
			catch (SocketException)
			{
				return false; // Let the HTTP request report the DNS failure.
			}
		}
		return addresses.Any(IsPrivate);
	}

	public static bool IsPrivate(IPAddress address)
	{
		if (IPAddress.IsLoopback(address))
			return true;
		if (address.IsIPv4MappedToIPv6)
			address = address.MapToIPv4();
		if (address.AddressFamily == AddressFamily.InterNetworkV6)
			return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal;
		var b = address.GetAddressBytes();
		return b[0] == 10
			|| (b[0] == 172 && b[1] is >= 16 and <= 31)
			|| (b[0] == 192 && b[1] == 168)
			|| (b[0] == 169 && b[1] == 254)
			|| b[0] == 0;
	}
}
