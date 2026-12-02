using Microsoft.Extensions.AI;

namespace BeanCode.Harness.EssentialsAI;

/// <summary>
/// Gemini Nano on Android (AICore). The Microsoft.Maui.Essentials.AI version in use (10.0.50-preview.1) has no Android chat client yet,
/// so this platform reports itself unavailable; the agent loop then moves on to the next model.
/// </summary>
public static class GeminiNanoPlatform
{
	public const string ModelId = "gemini-nano";

	public static bool IsSupported => false;

	public static IChatClient Create() =>
		throw new PlatformNotSupportedException("Gemini Nano is not in Microsoft.Maui.Essentials.AI 10.0.50-preview.1.");

	public static bool Owns(IChatClient client)
	{
		_ = client;
		return false;
	}
}
