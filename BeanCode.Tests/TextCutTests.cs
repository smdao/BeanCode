using BeanCode.Harness.Core.Utils;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// <see cref="TextCut.Head"/>, which the preview of a tool's output and <see cref="BeanCode.Sdk.SessionStore.Shorten"/> cut with: whole characters only, so a cut that falls in the middle of an emoji
/// keeps one character fewer.
/// </summary>
public class TextCutTests
{
	const string Smile = "\U0001F600";

	[Theory]
	[InlineData(0, "")]
	[InlineData(1, "a")]
	[InlineData(2, "a")]
	[InlineData(3, "a" + Smile)]
	[InlineData(4, "a" + Smile + "b")]
	[InlineData(5, "a" + Smile + "b")]
	[InlineData(6, "a" + Smile + "b" + Smile)]
	public void A_cut_keeps_whole_characters_whichever_unit_it_falls_on(int length, string expected)
	{
		Assert.Equal(expected, TextCut.Head("a" + Smile + "b" + Smile + "tail", length));
	}

	[Theory]
	[InlineData(-1)]
	[InlineData(0)]
	public void A_length_of_nothing_gives_an_empty_text(int length)
	{
		Assert.Equal("", TextCut.Head("a" + Smile, length));
	}

	[Theory]
	[InlineData(3)]
	[InlineData(40)]
	public void A_text_that_fits_comes_back_as_it_is(int length)
	{
		var text = "a" + Smile;

		Assert.Same(text, TextCut.Head(text, length));
	}
}
