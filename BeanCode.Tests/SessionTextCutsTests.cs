using BeanCode.Sdk;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// BeanCode cuts the text of a saved session in two places that a host shows: <see cref="SessionStore.Shorten"/> (the title a host gives a session, 80 characters, and the preview in <see cref="SessionInfo"/>,
/// 140). The first fix round made the Agent Swarm's own cut keep whole characters; these tests ask the same of BeanCode's, for an emoji (two UTF-16 units) across and just inside the limit.
/// </summary>
public class SessionTextCutsTests : IDisposable
{
	const string Smile = "\U0001F600";

	readonly string _folder = SessionTestData.NewFolder();

	public void Dispose()
	{
		if (Directory.Exists(_folder))
			Directory.Delete(_folder, true);
	}

	static bool HasHalfACharacter(string text)
	{
		for (var i = 0; i < text.Length; i++)
		{
			if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
			{
				i++;
				continue;
			}
			if (char.IsSurrogate(text[i]) || text[i] == '\uFFFD')
				return true;
		}
		return false;
	}

	[Fact]
	public void A_text_shortened_across_an_emoji_does_not_end_in_half_of_it()
	{
		var shortened = SessionStore.Shorten(new string('x', 78) + Smile + "tail", 80);

		Assert.False(HasHalfACharacter(shortened), "the shortened text ends in half a character");
		Assert.EndsWith("…", shortened, StringComparison.Ordinal);
	}

	[Fact]
	public void An_emoji_just_inside_the_limit_is_kept_whole()
	{
		Assert.Equal(new string('x', 77) + Smile + "…", SessionStore.Shorten(new string('x', 77) + Smile + "tail", 80));
	}

	[Fact]
	public void A_text_that_fits_is_left_alone_even_when_it_ends_in_an_emoji()
	{
		var text = new string('x', 78) + Smile;

		Assert.Equal(text, SessionStore.Shorten(text, 80));
	}

	[Fact]
	public void The_preview_of_a_listed_session_does_not_end_in_half_of_an_emoji_that_the_limit_falls_across()
	{
		var store = new SessionStore(_folder);
		store.Append("emoji", [new SessionRecord("user", SessionTestData.Minute(0), Text: new string('x', 138) + Smile + "tail"), new SessionRecord("assistant", SessionTestData.Minute(1), Text: "ok")]);

		var preview = Assert.Single(store.List()).Preview!;

		Assert.False(HasHalfACharacter(preview), "the preview ends in half a character");
	}

	[Fact]
	public void The_preview_of_a_listed_session_keeps_an_emoji_that_is_just_inside_the_limit()
	{
		var store = new SessionStore(_folder);
		store.Append("emoji", [new SessionRecord("user", SessionTestData.Minute(0), Text: new string('x', 137) + Smile + "tail"), new SessionRecord("assistant", SessionTestData.Minute(1), Text: "ok")]);

		Assert.Equal(new string('x', 137) + Smile + "…", Assert.Single(store.List()).Preview);
	}
}
