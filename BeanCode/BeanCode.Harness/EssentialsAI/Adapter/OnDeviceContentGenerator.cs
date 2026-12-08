using BeanCode.Harness.Core.Chat;
using BeanCode.Harness.Core.Providers;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.EssentialsAI;

/// <summary>
/// The agent loop's model transport for an on-device model (Microsoft.Maui.Essentials.AI). The model runs the tools itself inside one call,
/// so it is given the real functions; the calls it already ran never reach the loop's tool scheduler. A failure of the model (the window is
/// full, the model is not ready) is reported to the loop as it is, and the loop decides what to do next.
/// </summary>
/// <remarks>
/// Apple Intelligence starts every tool call of one response at once. Measured: three TaskCreate calls got their ids in a different order
/// each time, and two edits of one file could race. The functions it is given therefore run one at a time, in the order the model starts them,
/// as the loop's own scheduler runs the calls of other models.
/// </remarks>
public sealed class OnDeviceContentGenerator(IChatClient client, Func<string, AIFunction?>? resolveTool) : ChatClientContentGenerator(client, OneAtATime(resolveTool))
{
	/// <summary>The generator for <paramref name="client"/>: this one for an on-device model, the plain chat client adapter for any other.</summary>
	public static IContentGenerator For(IChatClient client, Func<string, AIFunction?> resolveTool) =>
		OnDeviceModel.Owns(client) ? new OnDeviceContentGenerator(client, resolveTool) : new ChatClientContentGenerator(client, resolveTool);

	/// <summary>Wraps every function <paramref name="resolveTool"/> finds so that the calls of this generator run one at a time.</summary>
	static Func<string, AIFunction?>? OneAtATime(Func<string, AIFunction?>? resolveTool)
	{
		if (resolveTool is null)
			return null;
		var gate = new SemaphoreSlim(1, 1);
		return name => resolveTool(name) is { } function ? new SerialFunction(function, gate) : null;
	}

	/// <summary>A function that waits for the other calls of its generator to finish before it runs.</summary>
	sealed class SerialFunction(AIFunction inner, SemaphoreSlim gate) : DelegatingAIFunction(inner)
	{
		protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
		{
			await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try
			{
				return await base.InvokeCoreAsync(arguments, cancellationToken).ConfigureAwait(false);
			}
			finally
			{
				gate.Release();
			}
		}
	}
}
