using Microsoft.Extensions.AI;

namespace BeanCode.Harness.EssentialsAI;

/// <summary>
/// Phi Silica on Windows (Windows App SDK). The Microsoft.Maui.Essentials.AI version in use (10.0.50-preview.1) has no Windows chat client yet,
/// so this platform reports itself unavailable; the agent loop then moves on to the next model.
/// </summary>
public static class WindowsAIPlatform
{
	public const string ModelId = "phi-silica";

	public static bool IsSupported => false;

	public static IChatClient Create() =>
		throw new PlatformNotSupportedException("Phi Silica is not in Microsoft.Maui.Essentials.AI 10.0.50-preview.1.");

	public static bool Owns(IChatClient client)
	{
		_ = client;
		return false;
	}
}
