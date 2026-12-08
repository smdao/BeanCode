using System.Net;
using System.Net.Sockets;
using System.Text;
using BeanCode.Sdk;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>The one settings file BeanCode hosts share: what it may hold, what is said when it is wrong, and how a command line merges it with options and variables.</summary>
public class BeanCodeSettingsTests : IDisposable
{
	readonly string _folder = Path.Combine(Path.GetTempPath(), "beancode-settings-test-" + Guid.NewGuid().ToString("N"));

	public BeanCodeSettingsTests() => Directory.CreateDirectory(_folder);

	public void Dispose() => Directory.Delete(_folder, true);

	string SettingsFile => Path.Combine(_folder, BeanCodeSettings.FileName);

	/// <summary>Writes the file with <paramref name="json"/> and reads it.</summary>
	BeanCodeSettingsResult Load(string json)
	{
		File.WriteAllText(SettingsFile, json);
		return BeanCodeSettings.Load(SettingsFile);
	}

	static IReadOnlyDictionary<string, string> NoVariables { get; } = new Dictionary<string, string>();

	BeanCodeSettingsResult Resolve(IReadOnlyDictionary<string, string> variables, string? baseUrl = null, string? model = null, string? apiKey = null) =>
		BeanCodeSettings.Resolve(baseUrl, model, apiKey, name => variables.GetValueOrDefault(name), SettingsFile);

	// ---- the file alone ----

	[Fact]
	public void A_missing_file_means_apple_intelligence()
	{
		var result = BeanCodeSettings.Load(SettingsFile);

		Assert.Null(result.Error);
		Assert.Equal(BeanCodeSettings.Default, result.Settings);
		Assert.Equal(BeanCodeSettings.AppleIntelligenceProvider, result.Settings!.Provider);
		Assert.False(result.Settings.IsServer);
	}

	[Fact]
	public void The_default_path_is_next_to_the_projects_folder_so_the_config_variable_moves_it()
	{
		Assert.Equal("settings.json", Path.GetFileName(BeanCodeSettings.DefaultPath));
		Assert.Equal(Path.GetDirectoryName(SessionStore.DefaultRoot), Path.GetDirectoryName(BeanCodeSettings.DefaultPath));
		Assert.Contains(Environment.GetEnvironmentVariable(SessionStore.ConfigDirEnvironmentVariable)!, BeanCodeSettings.DefaultPath);
	}

	[Theory]
	[InlineData("{}")]
	[InlineData("""{"provider":"apple-intelligence"}""")]
	[InlineData("""{"provider":"Apple-Intelligence","baseUrl":"not a url","model":"ignored"}""")]
	[InlineData("""{"provider":null}""")]
	[InlineData("""{"provider":"  "}""")]
	public void An_apple_file_is_valid_and_ignores_the_server_fields(string json)
	{
		var result = Load(json);

		Assert.Null(result.Error);
		Assert.Equal(BeanCodeSettings.Default, result.Settings);
	}

	[Fact]
	public void A_server_file_is_read_with_comments_trailing_commas_a_byte_order_mark_and_unknown_fields()
	{
		var json = "// my server\n{\n  \"Provider\": \"OpenAI-Compatible\", /* any case */\n  \"baseUrl\": \"http://localhost:1234/v1\",\n  \"model\": \"llama\",\n  \"extra\": [1, 2],\n}\n";
		File.WriteAllBytes(SettingsFile, [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(json)]);

		var result = BeanCodeSettings.Load(SettingsFile);

		Assert.Null(result.Error);
		Assert.Equal(new BeanCodeSettings(BeanCodeSettings.OpenAICompatibleProvider, "http://localhost:1234/v1", "llama"), result.Settings);
		Assert.True(result.Settings!.IsServer);
	}

	[Fact]
	public void A_remote_server_with_a_key_is_valid()
	{
		var result = Load("""{"provider":"openai-compatible","baseUrl":"https://api.example.com/v1","model":"gpt","apiKey":"sk-1"}""");

		Assert.Null(result.Error);
		Assert.Equal(new BeanCodeSettings(BeanCodeSettings.OpenAICompatibleProvider, "https://api.example.com/v1", "gpt", "sk-1"), result.Settings);
	}

	[Theory]
	[InlineData("http://localhost:1234/v1")]
	[InlineData("http://127.0.0.1:11434/v1")]
	[InlineData("http://[::1]:8080/v1")]
	public void A_server_on_this_machine_needs_no_key(string baseUrl)
	{
		var result = Load($$"""{"provider":"openai-compatible","baseUrl":"{{baseUrl}}","model":"m"}""");

		Assert.Null(result.Error);
		Assert.Null(result.Settings!.ApiKey);
	}

	[Fact]
	public void A_file_that_cannot_be_read_is_told_with_its_path()
	{
		// A folder where the file should be: reading it fails the way a permission error does.
		Directory.CreateDirectory(SettingsFile);

		var result = BeanCodeSettings.Load(SettingsFile);

		Assert.Null(result.Settings);
		Assert.StartsWith($"BeanCode settings: {SettingsFile} could not be read: ", result.Error);
	}

	[Theory]
	[InlineData("{ not json")]
	[InlineData("")]
	[InlineData("[]")]
	[InlineData("null")]
	[InlineData("""{"baseUrl": 5}""")]
	[InlineData("""{"provider": true}""")]
	public void A_file_that_is_not_a_json_object_with_text_fields_is_not_valid_json(string json)
	{
		var result = Load(json);

		Assert.Null(result.Settings);
		Assert.StartsWith($"BeanCode settings: {SettingsFile} is not valid JSON: ", result.Error);
		Assert.DoesNotContain('\n', result.Error!);
	}

	[Fact]
	public void An_unknown_provider_is_named_in_the_error()
	{
		var result = Load("""{"provider":"gemini"}""");

		Assert.Equal($"BeanCode settings: {SettingsFile}: provider must be apple-intelligence or openai-compatible (got 'gemini')", result.Error);
	}

	[Theory]
	[InlineData("""{"provider":"openai-compatible","model":"m"}""")]
	[InlineData("""{"provider":"openai-compatible","baseUrl":"http://localhost:1/v1"}""")]
	[InlineData("""{"provider":"openai-compatible","baseUrl":" ","model":"m"}""")]
	[InlineData("""{"provider":"openai-compatible"}""")]
	public void A_server_needs_a_base_url_and_a_model(string json)
	{
		Assert.Equal($"BeanCode settings: {SettingsFile}: openai-compatible needs baseUrl and model", Load(json).Error);
	}

	[Theory]
	[InlineData("localhost:1234/v1")]
	[InlineData("ftp://localhost/v1")]
	[InlineData("/v1")]
	public void The_base_url_must_be_an_absolute_http_or_https_url(string baseUrl)
	{
		var result = Load($$"""{"provider":"openai-compatible","baseUrl":"{{baseUrl}}","model":"m"}""");

		Assert.Equal($"BeanCode settings: {SettingsFile}: baseUrl must be an http or https URL (got '{baseUrl}')", result.Error);
	}

	[Fact]
	public void A_remote_server_needs_a_key_and_the_error_never_holds_one()
	{
		var result = Load("""{"provider":"openai-compatible","baseUrl":"https://api.example.com/v1","model":"m"}""");

		Assert.Equal($"BeanCode settings: {SettingsFile}: an apiKey is required for api.example.com", result.Error);

		var wrong = Load("""{"provider":"nope","apiKey":"sk-secret-value"}""");
		Assert.NotNull(wrong.Error);
		Assert.DoesNotContain("sk-secret-value", wrong.Error);
	}

	[Fact]
	public void The_text_form_never_prints_the_key()
	{
		var settings = new BeanCodeSettings(BeanCodeSettings.OpenAICompatibleProvider, "https://api.example.com/v1", "m", "sk-secret-value");

		var text = settings.ToString();

		Assert.DoesNotContain("sk-secret-value", text);
		Assert.Contains("[REDACTED]", text);
		Assert.Contains("https://api.example.com/v1", text);
		Assert.Contains("ApiKey = none", BeanCodeSettings.Default.ToString());
	}

	// ---- options, variables and the file ----

	[Fact]
	public void Each_value_comes_from_its_option_else_its_variable_else_the_file()
	{
		File.WriteAllText(SettingsFile, """{"provider":"openai-compatible","baseUrl":"http://file:1/v1","model":"file-model","apiKey":"file-key"}""");
		var variables = new Dictionary<string, string> { ["OPENAI_BASE_URL"] = "http://env:2/v1", ["OPENAI_MODEL"] = "env-model", ["OPENAI_API_KEY"] = "env-key" };

		Assert.Equal(("http://file:1/v1", "file-model", "file-key"), Triple(Resolve(NoVariables)));
		Assert.Equal(("http://env:2/v1", "env-model", "env-key"), Triple(Resolve(variables)));
		Assert.Equal(("http://flag:3/v1", "flag-model", "flag-key"), Triple(Resolve(variables, "http://flag:3/v1", "flag-model", "flag-key")));
		// One value at a time: the option for the model, the variable for the URL. The file's key is not used: that URL is not the file's own server.
		Assert.Equal(("http://env:2/v1", "flag-model", null), Triple(Resolve(new Dictionary<string, string> { ["OPENAI_BASE_URL"] = "http://env:2/v1" }, model: "flag-model")));
		// The file's own URL, from a variable, takes the file's key.
		Assert.Equal(("http://file:1/v1", "flag-model", "file-key"), Triple(Resolve(new Dictionary<string, string> { ["OPENAI_BASE_URL"] = "http://file:1/v1" }, model: "flag-model")));
	}

	[Fact]
	public void The_key_of_the_file_goes_only_to_the_file_own_server_however_the_address_is_written()
	{
		File.WriteAllText(SettingsFile, """{"provider":"openai-compatible","baseUrl":"https://api.example.com/v1","model":"file-model","apiKey":"file-key"}""");

		foreach (var same in new[] { "https://api.example.com/v1", "https://api.example.com/v1/", "HTTPS://API.EXAMPLE.COM/v1", "https://api.example.com:443/v1" })
		{
			Assert.Equal((same, "m", "file-key"), Triple(Resolve(NoVariables, same, "m")));
			Assert.Equal((same, "m", "file-key"), Triple(Resolve(new Dictionary<string, string> { ["OPENAI_BASE_URL"] = same }, model: "m")));
		}

		// Another server gets no key from the file: another host, scheme, port or path, and the same host with no path.
		foreach (var other in new[] { "https://other.example.com/v1", "http://api.example.com/v1", "https://api.example.com:8443/v1", "https://api.example.com/v2", "https://api.example.com" })
		{
			Assert.Equal((other, "m", null), Triple(Resolve(NoVariables, other, "m")));
			Assert.Equal((other, "m", null), Triple(Resolve(new Dictionary<string, string> { ["OPENAI_BASE_URL"] = other }, model: "m")));
		}

		// A server on this machine that is not the file's own gets none either, even when the file is read for the model.
		Assert.Equal(("http://localhost:9/v1", "file-model", null), Triple(Resolve(NoVariables, "http://localhost:9/v1")));
		// A key from an option or a variable is the one that is used, wherever the URL points.
		Assert.Equal(("https://other.example.com/v1", "m", "flag-key"), Triple(Resolve(NoVariables, "https://other.example.com/v1", "m", "flag-key")));
		Assert.Equal(("https://api.example.com/v1", "m", "env-key"), Triple(Resolve(new Dictionary<string, string> { ["OPENAI_API_KEY"] = "env-key" }, "https://api.example.com/v1", "m")));
	}

	[Fact]
	public void A_file_with_no_server_of_its_own_gives_no_key()
	{
		// A server provider with no baseUrl: there is no address the key belongs to.
		File.WriteAllText(SettingsFile, """{"provider":"openai-compatible","model":"file-model","apiKey":"file-key"}""");
		Assert.Equal((null, "file-model", null), Triple(Resolve(NoVariables)));
		Assert.Equal(("https://api.example.com/v1", "file-model", null), Triple(Resolve(NoVariables, "https://api.example.com/v1")));

		// A baseUrl that is not a URL names no server either, and it is not the URL that was asked for.
		File.WriteAllText(SettingsFile, """{"provider":"openai-compatible","baseUrl":"not a url","model":"file-model","apiKey":"file-key"}""");
		Assert.Equal(("https://api.example.com/v1", "file-model", null), Triple(Resolve(NoVariables, "https://api.example.com/v1")));
	}

	static (string?, string?, string?) Triple(BeanCodeSettingsResult result)
	{
		Assert.Null(result.Error);
		var settings = Assert.IsType<BeanCodeSettings>(result.Settings);
		Assert.Equal(BeanCodeSettings.OpenAICompatibleProvider, settings.Provider);
		return (settings.BaseUrl, settings.Model, settings.ApiKey);
	}

	[Fact]
	public void An_empty_variable_is_not_set()
	{
		File.WriteAllText(SettingsFile, """{"provider":"openai-compatible","baseUrl":"http://file:1/v1","model":"file-model"}""");
		var variables = new Dictionary<string, string> { ["OPENAI_BASE_URL"] = "", ["OPENAI_MODEL"] = "", ["OPENAI_API_KEY"] = "" };

		Assert.Equal(("http://file:1/v1", "file-model", null), Triple(Resolve(variables)));
	}

	[Fact]
	public void A_model_from_an_option_or_a_variable_makes_a_server_run_whatever_the_provider_says()
	{
		File.WriteAllText(SettingsFile, """{"provider":"apple-intelligence","baseUrl":"http://ignored:1/v1","model":"ignored","apiKey":"file-key"}""");

		// The file gives neither the URL nor the model of an Apple provider, and its key is for no server, so it is not used.
		Assert.Equal((null, "flag-model", null), Triple(Resolve(NoVariables, model: "flag-model")));
		Assert.Equal((null, "env-model", null), Triple(Resolve(new Dictionary<string, string> { ["OPENAI_MODEL"] = "env-model" })));
		Assert.Equal((null, null, null), Triple(Resolve(NoVariables)));
		Assert.Equal(("http://ignored:1/v1", "m", null), Triple(Resolve(NoVariables, "http://ignored:1/v1", "m")));
	}

	[Fact]
	public void Without_a_file_nothing_is_filled_in()
	{
		Assert.Equal((null, null, null), Triple(Resolve(NoVariables)));
		Assert.Equal((null, "m", null), Triple(Resolve(NoVariables, model: "m")));
	}

	[Fact]
	public void An_invalid_file_is_an_error_only_when_a_value_still_missing_would_have_come_from_it()
	{
		File.WriteAllText(SettingsFile, "{ not json");

		// The base URL and the model are given and a server on this machine needs no key: the file is not needed.
		Assert.Equal(("http://localhost:1/v1", "m", null), Triple(Resolve(NoVariables, "http://localhost:1/v1", "m")));
		// A key is missing for a remote server, the model is missing, or the base URL is missing: the file could have given it.
		Assert.StartsWith($"BeanCode settings: {SettingsFile} is not valid JSON", Resolve(NoVariables, "https://api.example.com/v1", "m").Error);
		Assert.StartsWith($"BeanCode settings: {SettingsFile} is not valid JSON", Resolve(NoVariables, "http://localhost:1/v1").Error);
		Assert.StartsWith($"BeanCode settings: {SettingsFile} is not valid JSON", Resolve(NoVariables, model: "m").Error);
		// Everything given.
		Assert.Equal(("https://api.example.com/v1", "m", "k"), Triple(Resolve(NoVariables, "https://api.example.com/v1", "m", "k")));
	}

	[Fact]
	public void The_file_url_is_checked_only_when_it_is_the_one_used()
	{
		File.WriteAllText(SettingsFile, """{"provider":"openai-compatible","baseUrl":"not a url","model":"file-model"}""");

		Assert.Equal($"BeanCode settings: {SettingsFile}: baseUrl must be an http or https URL (got 'not a url')", Resolve(NoVariables).Error);
		Assert.Equal(("http://localhost:1/v1", "file-model", null), Triple(Resolve(NoVariables, "http://localhost:1/v1")));
	}

	[Fact]
	public void An_unknown_provider_in_the_file_is_an_error_when_the_file_is_needed()
	{
		File.WriteAllText(SettingsFile, """{"provider":"gemini"}""");

		Assert.Contains("provider must be apple-intelligence or openai-compatible", Resolve(NoVariables, model: "m").Error);
	}

	// ---- the model ----

	[Fact]
	public void Apple_settings_make_the_on_device_model_and_ignore_the_model_id()
	{
		var model = BeanCodeSettings.Default.CreateModel("other", ReasoningEffort.High);

		Assert.Equal("apple-intelligence", model.Name);
		Assert.True(model.LazyToolLoading);
		Assert.Equal(4_096, model.DefaultRuntime().ContextTokens);
	}

	[Fact]
	public void A_server_model_runs_every_tool_with_the_given_reasoning()
	{
		var settings = new BeanCodeSettings(BeanCodeSettings.OpenAICompatibleProvider, "http://localhost:1234/v1", "default-model");

		var model = settings.CreateModel(reasoning: ReasoningEffort.Low);

		Assert.Equal("default-model", model.Name);
		Assert.True(model.IsAvailable);
		Assert.False(model.LazyToolLoading);
		var runtime = model.DefaultRuntime();
		Assert.False(runtime.RouteToolsByRequest);
		Assert.Equal(ReasoningEffort.Low, runtime.Reasoning);
		Assert.Null(settings.CreateModel().DefaultRuntime().Reasoning);
		Assert.Equal("another", settings.CreateModel("another").Name);
	}

	[Fact]
	public void The_route_by_request_switch_of_the_server_runtime_defaults_to_on()
	{
		Assert.True(AgentOptions.ForOpenAICompatible().RouteToolsByRequest);
		Assert.True(AgentOptions.ForOpenAICompatible(ReasoningEffort.None).RouteToolsByRequest);
		Assert.False(AgentOptions.ForOpenAICompatible(routeToolsByRequest: false).RouteToolsByRequest);
	}

	[Fact]
	public void A_server_without_a_model_cannot_make_one()
	{
		var settings = new BeanCodeSettings(BeanCodeSettings.OpenAICompatibleProvider, "http://localhost:1234/v1");

		Assert.Throws<InvalidOperationException>(() => settings.CreateModel());
		Assert.Equal("m", settings.CreateModel("m").Name);
	}

	[Fact]
	public async Task A_server_model_posts_to_the_base_url_with_the_key()
	{
		if (OperatingSystem.IsWindows())
			return;
		// A real listener on this machine: the OpenAI client takes its URL from the settings and offers no seam for a fake handler.
		var port = FreePort();
		using var listener = new HttpListener();
		listener.Prefixes.Add($"http://127.0.0.1:{port}/");
		listener.Start();
		var served = Task.Run(async () =>
		{
			var context = await listener.GetContextAsync();
			using var reader = new StreamReader(context.Request.InputStream);
			var body = await reader.ReadToEndAsync();
			var reply = Encoding.UTF8.GetBytes("""{"id":"c1","object":"chat.completion","created":1,"model":"served","choices":[{"index":0,"message":{"role":"assistant","content":"pong"},"finish_reason":"stop"}]}""");
			context.Response.ContentType = "application/json";
			await context.Response.OutputStream.WriteAsync(reply);
			context.Response.Close();
			return (context.Request.Url!.AbsolutePath, context.Request.Headers["Authorization"], body);
		});
		var settings = new BeanCodeSettings(BeanCodeSettings.OpenAICompatibleProvider, $"http://127.0.0.1:{port}/v1", "model-1", "key-1");

		using var chat = settings.CreateModel("model-2").CreateClient();
		var response = await chat.GetResponseAsync("ping");

		Assert.Equal("pong", response.Text);
		var (path, authorization, body) = await served.WaitAsync(TimeSpan.FromSeconds(10));
		Assert.Equal("/v1/chat/completions", path);
		Assert.Equal("Bearer key-1", authorization);
		Assert.Contains("\"model\":\"model-2\"", body);
	}

	static int FreePort()
	{
		var probe = new TcpListener(IPAddress.Loopback, 0);
		probe.Start();
		var port = ((IPEndPoint)probe.LocalEndpoint).Port;
		probe.Stop();
		return port;
	}
}
