using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using Microsoft.Extensions.AI;
using System.Text.RegularExpressions;

namespace BeanCode.Harness.Tools;

/// <summary>What the user typed after <c>/loop</c>: the interval (null when the agent paces itself) and the prompt to repeat.</summary>
internal sealed record LoopRequest(TimeSpan? Interval, string Prompt)
{
	// "5m", "2h", "1d", "90s": a number and a unit.
	static readonly Regex LeadingInterval = new(@"^(?<n>\d+)\s*(?<u>s|m|h|d)\s+(?<rest>.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline);

	// "... every 20 minutes", "... every 2h".
	static readonly Regex TrailingInterval = new(@"^(?<rest>.+?)[\s,]+every\s+(?<n>\d+)\s*(?<u>s|sec|secs|seconds?|m|min|mins|minutes?|h|hr|hrs|hours?|d|days?)\.?$", RegexOptions.IgnoreCase | RegexOptions.Singleline);

	/// <summary>
	/// Reads <c>5m check the build</c> (interval first), <c>check the build every 5 minutes</c> (interval last) or <c>check the build</c>
	/// (self-paced). Returns null for an empty text. Intervals under a minute are rounded up to one minute.
	/// </summary>
	public static LoopRequest? Parse(string text)
	{
		text = text.Trim();
		if (text.Length == 0)
			return null;
		if (LeadingInterval.Match(text) is { Success: true } lead)
			return new LoopRequest(Span(lead), lead.Groups["rest"].Value.Trim());
		if (TrailingInterval.Match(text) is { Success: true } trail)
			return new LoopRequest(Span(trail), trail.Groups["rest"].Value.Trim());
		return new LoopRequest(null, text);
	}

	static TimeSpan Span(Match m)
	{
		var n = Math.Min(long.Parse(m.Groups["n"].Value), 10_000);
		var span = char.ToLowerInvariant(m.Groups["u"].Value[0]) switch
		{
			's' => TimeSpan.FromSeconds(n),
			'm' => TimeSpan.FromMinutes(n),
			'h' => TimeSpan.FromHours(n),
			_ => TimeSpan.FromDays(n),
		};
		return span < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : span;
	}
}
