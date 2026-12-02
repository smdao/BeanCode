using Microsoft.Extensions.AI;

namespace BeanCode.Harness.EssentialsAI;

/// <summary>The on-device model of the platform the app runs on: Apple Intelligence, Gemini Nano or Phi Silica.</summary>
public static class OnDeviceModel
{
	/// <summary>True when this build has an on-device model.</summary>
	public static bool IsSupported => AppleIntelligencePlatform.IsSupported || GeminiNanoPlatform.IsSupported || WindowsAIPlatform.IsSupported;

	/// <summary>The id of the platform's model, or null when there is none.</summary>
	public static string? ModelId =>
		AppleIntelligencePlatform.IsSupported ? AppleIntelligencePlatform.ModelId
		: GeminiNanoPlatform.IsSupported ? GeminiNanoPlatform.ModelId
		: WindowsAIPlatform.IsSupported ? WindowsAIPlatform.ModelId
		: null;

	/// <summary>A chat client for the platform's model. Throws when there is none.</summary>
	public static IChatClient Create() =>
		AppleIntelligencePlatform.IsSupported ? AppleIntelligencePlatform.Create()
		: GeminiNanoPlatform.IsSupported ? GeminiNanoPlatform.Create()
		: WindowsAIPlatform.IsSupported ? WindowsAIPlatform.Create()
		: throw new PlatformNotSupportedException("This build has no on-device model. Use a server or cloud model.");

	/// <summary>True for a client of an on-device model.</summary>
	public static bool Owns(IChatClient client) =>
		AppleIntelligencePlatform.Owns(client) || GeminiNanoPlatform.Owns(client) || WindowsAIPlatform.Owns(client);
}
