using Microsoft.Extensions.AI;

namespace BeanCode.Harness.EssentialsAI;

/// <summary>Apple Intelligence (Foundation Models) through <c>Microsoft.Maui.Essentials.AI.AppleIntelligenceChatClient</c>: iOS, Mac Catalyst and macOS 26 or later.</summary>
public static class AppleIntelligencePlatform
{
	/// <summary>The model id used for Apple Intelligence in settings, sessions and model lists.</summary>
	public const string ModelId = "apple-intelligence";

	/// <summary>True when this build can use the model (the iOS, Mac Catalyst and macOS builds) and the system is 26 or later.</summary>
	public static bool IsSupported =>
#if IOS || MACCATALYST
		OperatingSystem.IsIOSVersionAtLeast(26) || OperatingSystem.IsMacCatalystVersionAtLeast(26);
#elif MACOS
		OperatingSystem.IsMacOSVersionAtLeast(26) && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64;
#else
		false;
#endif

	/// <summary>A new chat client for the on-device model. Throws on builds without it.</summary>
	public static IChatClient Create()
	{
#if IOS || MACCATALYST || MACOS
#pragma warning disable MAUIAI0001 // The Essentials.AI package is experimental.
		return new Microsoft.Maui.Essentials.AI.AppleIntelligenceChatClient();
#pragma warning restore MAUIAI0001
#else
		throw new PlatformNotSupportedException("Apple Intelligence is only available in BeanCode.Harness builds for macOS, iOS and Mac Catalyst 26 or later.");
#endif
	}

	/// <summary>True for an Apple Intelligence client (also inside a delegating client): it has a ~4K token window and runs tools inside one call.</summary>
	public static bool Owns(IChatClient client)
	{
#if IOS || MACCATALYST || MACOS
#pragma warning disable MAUIAI0001
		return client.GetService(typeof(Microsoft.Maui.Essentials.AI.AppleIntelligenceChatClient)) is not null;
#pragma warning restore MAUIAI0001
#else
		_ = client;
		return false;
#endif
	}
}
