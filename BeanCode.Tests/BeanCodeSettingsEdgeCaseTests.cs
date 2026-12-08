using BeanCode.Sdk;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// The settings file as it is found on a real disk: empty, cut short, hand-edited into something that is not JSON, with a key in it that must stay out of every message, and not readable.
/// Every one is told in words that name the file and never ignored, and none of them throws.
/// </summary>
public class BeanCodeSettingsEdgeCaseTests : IDisposable
{
	const string Key = "sk-LEAK-ME-0123456789";

	readonly string _folder = Path.Combine(Path.GetTempPath(), "beancode-settings-edge-test-" + Guid.NewGuid().ToString("N"));

	public BeanCodeSettingsEdgeCaseTests() => Directory.CreateDirectory(_folder);

	public void Dispose()
	{
		if (!OperatingSystem.IsWindows())
		{
			foreach (var file in Directory.EnumerateFiles(_folder))
				File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
		}

		Directory.Delete(_folder, true);
	}

	string SettingsFile => Path.Combine(_folder, BeanCodeSettings.FileName);

	BeanCodeSettingsResult Load(string text)
	{
		File.WriteAllText(SettingsFile, text);
		return BeanCodeSettings.Load(SettingsFile);
	}

	// ---- files that are not usable ----

	[Theory]
	[InlineData("   \n\t  \n")]
	[InlineData("﻿")]
	[InlineData("﻿\n")]
	[InlineData("// only a comment\n")]
	public void A_file_with_nothing_in_it_but_blanks_a_byte_order_mark_or_a_comment_is_not_valid_JSON_and_says_so(string text)
	{
		var result = Load(text);

		Assert.Null(result.Settings);
		Assert.StartsWith($"BeanCode settings: {SettingsFile} is not valid JSON: ", result.Error);
		Assert.DoesNotContain('\n', result.Error!);
	}

	[Fact]
	public void A_zero_byte_file_is_not_valid_JSON_it_is_not_Apple_Intelligence_by_silence()
	{
		File.WriteAllBytes(SettingsFile, []);

		var result = BeanCodeSettings.Load(SettingsFile);

		Assert.Null(result.Settings);
		Assert.Contains("is not valid JSON", result.Error);
	}

	[Theory]
	// cut short in the middle, after the key was written
	[InlineData("{\"provider\":\"openai-compatible\",\"baseUrl\":\"https://api.example.com/v1\",\"model\":\"m\",\"apiKey\":\"" + Key)]
	[InlineData("{\"provider\":\"openai-compatible\",\"baseUrl\":\"https://api.example.com/v1\",\"model\":\"m\",\"apiKey\":\"" + Key + "\"")]
	// the value of the key is not quoted
	[InlineData("{\"apiKey\": " + Key + "}")]
	// a field of the wrong kind next to the key
	[InlineData("{\"provider\":\"openai-compatible\",\"apiKey\":\"" + Key + "\",\"model\":[\"a\"]}")]
	[InlineData("{\"apiKey\":\"" + Key + "\",\"baseUrl\":{\"x\":1}}")]
	[InlineData("{\"apiKey\":\"" + Key + "\",\"provider\":5}")]
	// the provider is unknown
	[InlineData("{\"provider\":\"gemini\",\"apiKey\":\"" + Key + "\"}")]
	// a server with no model
	[InlineData("{\"provider\":\"openai-compatible\",\"baseUrl\":\"https://api.example.com/v1\",\"apiKey\":\"" + Key + "\"}")]
	// a base URL that is not http or https
	[InlineData("{\"provider\":\"openai-compatible\",\"baseUrl\":\"ftp://api.example.com\",\"model\":\"m\",\"apiKey\":\"" + Key + "\"}")]
	public void No_message_about_a_file_that_holds_a_key_holds_any_part_of_the_key(string text)
	{
		var result = Load(text);

		Assert.Null(result.Settings);
		Assert.False(string.IsNullOrEmpty(result.Error));
		Assert.Contains(SettingsFile, result.Error);
		Assert.DoesNotContain(Key, result.Error);
		Assert.DoesNotContain("LEAK-ME", result.Error);
		Assert.DoesNotContain("0123456789", result.Error);
		Assert.DoesNotContain('\n', result.Error);
		Assert.DoesNotContain(Key, result.ToString());
	}

	[Fact]
	public void The_key_of_a_good_file_is_in_no_text_the_result_or_the_settings_make_of_themselves()
	{
		var result = Load("{\"provider\":\"openai-compatible\",\"baseUrl\":\"https://api.example.com/v1\",\"model\":\"m\",\"apiKey\":\"" + Key + "\"}");

		Assert.Null(result.Error);
		Assert.Equal(Key, result.Settings!.ApiKey);
		Assert.DoesNotContain(Key, result.ToString());
		Assert.DoesNotContain(Key, result.Settings.ToString());
		Assert.DoesNotContain(Key, result.Settings.CreateModel().ToString() ?? string.Empty);
	}

	[Fact]
	public void Resolving_with_a_bad_file_that_holds_a_key_tells_the_file_and_never_the_key()
	{
		File.WriteAllText(SettingsFile, "{\"provider\":\"openai-compatible\",\"apiKey\":\"" + Key + "\",\"model\":[");

		var result = BeanCodeSettings.Resolve(null, "m", null, _ => null, SettingsFile);

		Assert.Null(result.Settings);
		Assert.Contains("is not valid JSON", result.Error);
		Assert.DoesNotContain("LEAK-ME", result.Error);
	}

	// ---- files that are usable in a way the table did not list ----

	[Theory]
	[InlineData(" OpenAI-Compatible ")]
	[InlineData("OPENAI-COMPATIBLE")]
	[InlineData("openai-compatible")]
	public void The_provider_is_read_without_regard_to_case_and_spaces_and_is_given_back_in_one_spelling(string provider)
	{
		var result = Load("{\"provider\":\"" + provider + "\",\"baseUrl\":\"http://localhost:1234/v1\",\"model\":\"m\"}");

		Assert.Null(result.Error);
		Assert.True(result.Settings!.IsServer);
		Assert.Equal(BeanCodeSettings.OpenAICompatibleProvider, result.Settings.Provider);
	}

	[Theory]
	[InlineData("HTTP://LOCALHOST:1234/v1")]
	[InlineData("Http://127.0.0.1:1234/v1")]
	public void A_scheme_or_host_in_capitals_is_the_same_address_and_a_server_on_this_machine_needs_no_key(string baseUrl)
	{
		var result = Load("{\"provider\":\"openai-compatible\",\"baseUrl\":\"" + baseUrl + "\",\"model\":\"m\"}");

		Assert.Null(result.Error);
		Assert.Equal(baseUrl, result.Settings!.BaseUrl);
	}

	[Fact]
	public void A_key_of_blanks_is_no_key_and_a_remote_server_then_asks_for_one()
	{
		var result = Load("{\"provider\":\"openai-compatible\",\"baseUrl\":\"https://api.example.com/v1\",\"model\":\"m\",\"apiKey\":\"   \"}");

		Assert.Null(result.Settings);
		Assert.Contains("an apiKey is required for api.example.com", result.Error);
	}

	[Fact]
	public void Two_values_for_one_field_are_not_an_error_and_the_last_one_counts()
	{
		var result = Load("{\"provider\":\"openai-compatible\",\"baseUrl\":\"http://localhost:1/v1\",\"model\":\"first\",\"model\":\"second\"}");

		Assert.Null(result.Error);
		Assert.Equal("second", result.Settings!.Model);
	}

	[Fact]
	public void A_file_of_a_few_megabytes_with_junk_after_the_object_is_not_valid_JSON()
	{
		var result = Load("{\"provider\":\"apple-intelligence\"}" + new string('x', 3_000_000));

		Assert.Null(result.Settings);
		Assert.Contains("is not valid JSON", result.Error);
		Assert.True(result.Error!.Length < 1000, result.Error.Length.ToString());
	}

	// ---- a file that cannot be read ----

	[Fact]
	public void A_file_the_user_may_not_read_is_told_with_its_path_and_never_ignored()
	{
		if (OperatingSystem.IsWindows() || Environment.UserName == "root")
			return;

		File.WriteAllText(SettingsFile, "{\"provider\":\"openai-compatible\",\"apiKey\":\"" + Key + "\"}");
		File.SetUnixFileMode(SettingsFile, UnixFileMode.None);

		var result = BeanCodeSettings.Load(SettingsFile);

		Assert.Null(result.Settings);
		Assert.StartsWith($"BeanCode settings: {SettingsFile} could not be read: ", result.Error);
		Assert.DoesNotContain("LEAK-ME", result.Error);
	}
}
