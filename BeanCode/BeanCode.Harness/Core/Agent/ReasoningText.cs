using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using System.Text;
using System.Text.RegularExpressions;

namespace BeanCode.Harness.Core.Agent;

/// <summary>Separates the "thinking" a reasoning model writes into its answer, between think tags, from the answer itself.</summary>
internal static partial class ReasoningText
{
	[GeneratedRegex("<think>(.*?)</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
	private static partial Regex Closed();

	public static bool Has(string text) => text.Contains("think>", StringComparison.OrdinalIgnoreCase);

	/// <summary>
	/// Splits &lt;think&gt;...&lt;/think&gt; blocks, the thinking that comes before a closing tag when the opening one was left out
	/// by the server's chat template, and the thinking of an answer cut off before it closed, from the answer.
	/// </summary>
	public static (string Thinking, string Answer) Split(string text)
	{
		var thinking = new StringBuilder();
		text = Closed().Replace(text, m =>
		{
			thinking.AppendLine(m.Groups[1].Value.Trim());
			return "";
		});
		var close = text.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
		if (close >= 0)
		{
			thinking.AppendLine(text[..close].Trim());
			text = text[(close + "</think>".Length)..];
		}
		var open = text.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
		if (open >= 0)
		{
			thinking.AppendLine(text[(open + "<think>".Length)..].Trim());
			text = text[..open];
		}
		return (thinking.ToString().Trim(), text.Trim());
	}

	public static string Strip(string text) => Split(text).Answer;
}
