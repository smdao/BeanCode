using BeanCode.Harness.Core.Genai;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Core.Chat;

/// <summary>
/// Keeps the pictures that tools returned (screenshots) within a budget of tokens in the messages a model call is sent. The pictures of the conversation are counted from the newest back, each as the tokens its tool
/// said or <see cref="DefaultImageTokens"/>; the newest always stays, however big it is; the first older one that would take the total over the budget is replaced by a line of text that says what it showed
/// (<c>[earlier screenshot of Notes]</c>), and so is every picture older than it, so a picture that was replaced never comes back as a picture. Only the messages of the call are changed: the conversation, the saved
/// session and the pictures the user attached are not touched.
/// </summary>
internal static class ToolImageBudget
{
	/// <summary>How many tokens a picture counts for when its tool did not say.</summary>
	public const int DefaultImageTokens = 1_500;

	/// <summary>How many tokens of tool pictures a call keeps as pictures unless the host says another number.</summary>
	public const int DefaultTokens = 6_000;

	/// <summary>Replaces the pictures of <paramref name="messages"/> that no longer fit <paramref name="budget"/> by the line that names what they showed. The messages must be the ones made for this call.</summary>
	/// <param name="messages">The messages of the call, from <see cref="ChatMessageMapper.ToChatMessages"/>; changed in place.</param>
	/// <param name="budget">The tokens the newest pictures may take together; the newest picture stays even when it is more.</param>
	public static void Apply(List<ChatMessage> messages, int budget)
	{
		var kept = 0;
		var used = 0;
		var replacing = false;
		for (var message = messages.Count - 1; message >= 0; message--)
		{
			var contents = messages[message].Contents;
			for (var index = contents.Count - 1; index >= 0; index--)
			{
				if (contents[index] is not DataContent { AdditionalProperties: { } properties } || !properties.TryGetValue(Part.ToolImageMetadata, out var shows))
					continue;

				var cost = properties.TryGetValue(Part.ToolImageTokensMetadata, out var tokens) && tokens is int given ? given : DefaultImageTokens;
				if (!replacing && (kept == 0 || used + cost <= Math.Max(0, budget)))
				{
					kept++;
					used += cost;
					continue;
				}

				replacing = true;
				contents[index] = new TextContent(Note(shows as string));
			}
		}
	}

	/// <summary>The line that stands for a picture that was replaced.</summary>
	private static string Note(string? description) => string.IsNullOrWhiteSpace(description) ? "[earlier picture]" : $"[earlier {description.Trim()}]";
}
