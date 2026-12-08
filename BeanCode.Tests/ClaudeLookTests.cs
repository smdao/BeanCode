using System.Text.Json.Nodes;
using BeanCode.Cli.Tui;
using BeanCode.Sdk;
using Xunit;

namespace BeanCode.Tests;

/// <summary>The parts that make BeanCode look like Claude Code: the light or dark theme, the Anthropic Directory and the Stats tab's numbers.</summary>
public class ClaudeLookTests
{
	[Fact]
	public void The_terminals_answers_give_its_background_and_keep_typed_keys()
	{
		var answers = TerminalAnswers.Read("ab\x1b]11;rgb:ffff/ffff/ffff\x1b\\\x1b[?62;22cc");
		Assert.True(answers.Done);
		Assert.Equal(new Rgb(255, 255, 255), answers.Background);
		Assert.Equal("abc", answers.Rest);

		var bel = TerminalAnswers.Read("\x1b]11;rgb:1e/1e/1e\x07");
		Assert.False(bel.Done);
		Assert.Equal(new Rgb(30, 30, 30), bel.Background);

		var none = TerminalAnswers.Read("\x1b[?1;2c");
		Assert.True(none.Done);
		Assert.Null(none.Background);
	}

	[Fact]
	public void The_theme_follows_the_setting_then_the_background_then_COLORFGBG()
	{
		Assert.True(Theme.IsLight("light", new Rgb(0, 0, 0), null));
		Assert.False(Theme.IsLight("dark", new Rgb(255, 255, 255), null));
		Assert.True(Theme.IsLight("auto", new Rgb(250, 250, 250), "15;0"));
		Assert.False(Theme.IsLight(null, new Rgb(20, 20, 20), "0;15"));
		Assert.True(Theme.IsLight(null, null, "0;15"));
		Assert.False(Theme.IsLight(null, null, "15;0"));
		Assert.False(Theme.IsLight(null, null, null));
		Assert.Equal(new Rgb(255, 255, 255), Theme.ParseColor("#ffffff"));
	}

	[Fact]
	public void A_late_color_answer_is_not_typed_as_keys()
	{
		var parser = new KeyParser();
		var keys = parser.Feed("x\x1b]11;rgb:0000/0000/0000\x1b\\y");
		Assert.Equal("x,y", string.Join(",", keys.Where(k => k.Kind == KeyKind.Char).Select(k => k.Text)));
	}

	[Fact]
	public void The_directory_keeps_the_listings_that_have_a_repository()
	{
		static JsonObject Listing(string by, string url) => new()
		{
			["id"] = "plugin_1",
			["name"] = "code-review",
			["summary"] = "Reviews code",
			["release"] = new JsonObject { ["version"] = "1.0.1" },
			["source"] = new JsonObject { ["type"] = "directory", ["repository"] = new JsonObject { ["url"] = url, ["path"] = "plugins/code-review", ["reviewed_commit"] = "669039194fe2" } },
			["checks"] = new JsonObject { ["review"] = new JsonObject { ["state"] = "done", ["by"] = new JsonObject { ["type"] = by } } },
		};
		var kept = PluginDirectory.Read(Listing("anthropic", "https://github.com/anthropics/claude-plugins-official"));
		Assert.NotNull(kept);
		Assert.Equal("code-review@anthropic-plugin-directory", kept.PluginId);
		Assert.Equal("1.0.1", kept.Version);
		Assert.Equal("669039194fe2", (string?)PluginDirectory.EntryJson(kept)["source"]!["sha"]);
		// Every listing with a repository is kept, reviewed or not, as Claude Code lists them.
		var unreviewed = Listing("partner", "https://github.com/a/b");
		unreviewed["checks"]!["review"]!["state"] = "none";
		Assert.NotNull(PluginDirectory.Read(unreviewed));
		var noRepository = Listing("anthropic", "https://github.com/a/b");
		noRepository["source"] = new JsonObject { ["type"] = "directory" };
		Assert.Null(PluginDirectory.Read(noRepository));
	}

	[Fact]
	public void A_skills_tokens_of_the_last_seven_days_are_counted()
	{
		var folder = Path.Combine(Path.GetTempPath(), "beancode-usage-" + Guid.NewGuid().ToString("N"));
		try
		{
			var usage = new SkillUsage(Path.Combine(folder, "skill-usage.json"));
			var now = DateTimeOffset.UtcNow;
			usage.AddTokens("tidy", 1000, now.AddDays(-10));
			usage.AddTokens("tidy", 300, now.AddDays(-2));
			usage.AddTokens("tidy", 200, now);
			Assert.Equal(500, usage.WeekTokens("tidy", now));
			Assert.Null(usage.WeekTokens("other", now));
			Assert.Equal(500, new SkillUsage(Path.Combine(folder, "skill-usage.json")).WeekTokens("tidy", now));
			usage.Record("tidy", now.AddDays(-3));
			Assert.Equal(1, usage.Get("tidy")?.Count);
		}
		finally
		{
			if (Directory.Exists(folder))
				Directory.Delete(folder, recursive: true);
		}
	}
}
