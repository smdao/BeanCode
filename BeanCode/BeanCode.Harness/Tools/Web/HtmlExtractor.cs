using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using Microsoft.Extensions.AI;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using IElement = AngleSharp.Dom.IElement;
using IText = AngleSharp.Dom.IText;

namespace BeanCode.Harness.Tools;

/// <summary>Extracts the readable main content of an HTML page as compact text.</summary>
internal static partial class HtmlExtractor
{
	static readonly string[] Noise =
		["script", "style", "noscript", "nav", "header", "footer", "aside", "form", "svg", "iframe", "template", "button", "select", "dialog"];

	static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
	{
		"p", "div", "section", "article", "main", "ul", "ol", "li", "table", "tr", "blockquote", "pre",
		"h1", "h2", "h3", "h4", "h5", "h6", "figure", "figcaption", "dl", "dt", "dd",
	};

	public static (string Title, string Text) Extract(string html)
	{
		var document = new HtmlParser().ParseDocument(html);
		var title = document.Title?.Trim() ?? "";

		foreach (var element in document.QuerySelectorAll(string.Join(",", Noise)).ToList())
			element.Remove();

		var root = document.QuerySelector("article")
			?? document.QuerySelector("main")
			?? document.QuerySelector("[role=main]")
			?? DensestBlock(document.Body)
			?? document.Body;

		if (root is null)
			return (title, "");

		var builder = new StringBuilder();
		Append(root, builder);
		return (title, Clean(builder.ToString()));
	}

	// The element whose direct <p> children hold the most text is usually the article body.
	static IElement? DensestBlock(IElement? body)
	{
		if (body is null)
			return null;

		IElement? best = null;
		var bestScore = 0;
		foreach (var element in body.QuerySelectorAll("div, section, td"))
		{
			var score = element.Children.Where(c => c.LocalName == "p").Sum(p => p.TextContent.Length);
			if (score > bestScore)
			{
				best = element;
				bestScore = score;
			}
		}
		return bestScore >= 200 ? best : null;
	}

	static void Append(INode node, StringBuilder builder)
	{
		foreach (var child in node.ChildNodes)
		{
			switch (child)
			{
				case IText text:
					builder.Append(Whitespace().Replace(text.Data, " "));
					break;
				case IElement element:
					var tag = element.LocalName;
					if (tag == "br")
					{
						builder.Append('\n');
						break;
					}
					var isBlock = BlockTags.Contains(tag);
					if (isBlock)
						builder.Append('\n');
					if (tag is ['h', >= '1' and <= '6'])
						builder.Append(new string('#', tag[1] - '0')).Append(' ');
					else if (tag == "li")
						builder.Append("- ");
					Append(element, builder);
					if (isBlock)
						builder.Append('\n');
					break;
			}
		}
	}

	static string Clean(string text)
	{
		var lines = text.Split('\n')
			.Select(l => l.Trim())
			.Where(l => l.Length > 0 && l != "-");
		return string.Join("\n", lines);
	}

	[GeneratedRegex(@"\s+")]
	private static partial Regex Whitespace();
}
