using System.Text.Json;
using Microsoft.Extensions.AI;

namespace BeanCode.Sdk;

/// <summary>
/// Which model BeanCode talks to, as one small JSON file shared by every host (the command line, an app): <c>$BEANCODE_CONFIG_DIR/settings.json</c>,
/// else <c>~/.beancode/settings.json</c>. No file means the on-device Apple Intelligence model, which needs no setup.
/// <code>{ "provider": "openai-compatible", "baseUrl": "http://localhost:1234/v1", "model": "llama3.1", "apiKey": "optional on this machine" }</code>
/// </summary>
/// <param name="Provider"><see cref="AppleIntelligenceProvider"/> or <see cref="OpenAICompatibleProvider"/>.</param>
/// <param name="BaseUrl">For a server: the API base URL (the client appends <c>/chat/completions</c> and <c>/models</c>).</param>
/// <param name="Model">For a server: the default model id.</param>
/// <param name="ApiKey">The API key; null for a server on this machine. It is kept in the file in plain text and <see cref="ToString"/> never prints it.</param>
public sealed record BeanCodeSettings(string Provider, string? BaseUrl = null, string? Model = null, string? ApiKey = null)
{
	/// <summary>The on-device model (<see cref="AgentModels.AppleIntelligenceModel"/>).</summary>
	public const string AppleIntelligenceProvider = "apple-intelligence";

	/// <summary>Any OpenAI-compatible server: LM Studio, Ollama, vLLM, OpenAI (<see cref="AgentModels.OpenAICompatibleModel"/>).</summary>
	public const string OpenAICompatibleProvider = "openai-compatible";

	/// <summary>The name of the file inside the BeanCode config folder.</summary>
	public const string FileName = "settings.json";

	// The variables a command line reads before it reads the file; the same names every OpenAI-compatible tool uses.
	internal const string BaseUrlEnvironmentVariable = "OPENAI_BASE_URL";
	internal const string ModelEnvironmentVariable = "OPENAI_MODEL";
	internal const string ApiKeyEnvironmentVariable = "OPENAI_API_KEY";

	const string ErrorPrefix = "BeanCode settings: ";

	static readonly JsonSerializerOptions FileOptions = new()
	{
		PropertyNameCaseInsensitive = true,
		ReadCommentHandling = JsonCommentHandling.Skip,
		AllowTrailingCommas = true,
	};

	/// <summary>What the file holds. Unknown fields are ignored; a wrong type for a known field is an error.</summary>
	sealed record FileShape(string? Provider = null, string? BaseUrl = null, string? Model = null, string? ApiKey = null);

	/// <summary>The settings when there is no file: Apple Intelligence, nothing else.</summary>
	public static BeanCodeSettings Default { get; } = new(AppleIntelligenceProvider);

	/// <summary>Where the file is: <c>settings.json</c> in the folder that holds <c>projects</c> (see <see cref="SessionStore.DefaultRoot"/>), so <c>$BEANCODE_CONFIG_DIR</c> moves it too.</summary>
	public static string DefaultPath => Path.Combine(Path.GetDirectoryName(SessionStore.DefaultRoot)!, FileName);

	/// <summary>True for <see cref="OpenAICompatibleProvider"/>: the model is on a server named by <see cref="BaseUrl"/>.</summary>
	public bool IsServer => string.Equals(Provider, OpenAICompatibleProvider, StringComparison.OrdinalIgnoreCase);

	/// <summary>
	/// Reads the file. A missing file gives <see cref="Default"/>. A file that cannot be read, is not JSON, or does not describe a usable model gives an
	/// error of one line that names the file and the field. The error never holds the key.
	/// </summary>
	/// <param name="path">The file; null is <see cref="DefaultPath"/>.</param>
	public static BeanCodeSettingsResult Load(string? path = null)
	{
		path ??= DefaultPath;
		var read = ReadFile(path);
		return read.Settings is { IsServer: true } server && CheckServer(server, path) is { } problem ? Failed(problem) : read;
	}

	/// <summary>
	/// The base URL, model and key of a server run when a host has options and environment variables as well as the file: each value comes from the option
	/// (the arguments), else from its environment variable (<c>OPENAI_BASE_URL</c>, <c>OPENAI_MODEL</c>, <c>OPENAI_API_KEY</c>), else from the file. The file
	/// gives the base URL and the model only when its provider is <see cref="OpenAICompatibleProvider"/>. A model from an option or a variable
	/// makes it a server run whatever the file says. The result always has <see cref="OpenAICompatibleProvider"/>; a value nobody gave is null, and the host
	/// applies its own default or complains. Nothing but the file is checked here.
	/// </summary>
	/// <remarks>
	/// The file is read only when a value is still missing after the options and the variables (a key counts as missing only when the base URL is not on
	/// this machine); an invalid file is an error then, and never when the options and the variables are enough. The file's key belongs to the file's own
	/// server: it is used only when the base URL of the run is the file's <c>baseUrl</c> (same scheme, host, port and path; a trailing slash does not count),
	/// so a base URL from an option or a variable never receives a key that was written for another server. A file whose provider is not a server, or that
	/// has no <c>baseUrl</c>, has no server of its own and gives no key.
	/// </remarks>
	/// <param name="baseUrl">The base URL option, or null when it was not given.</param>
	/// <param name="model">The model option, or null.</param>
	/// <param name="apiKey">The key option, or null.</param>
	/// <param name="getEnvironmentVariable">Reads an environment variable (null or empty is not set).</param>
	/// <param name="path">The file; null is <see cref="DefaultPath"/>.</param>
	public static BeanCodeSettingsResult Resolve(string? baseUrl, string? model, string? apiKey, Func<string, string?> getEnvironmentVariable, string? path = null)
	{
		ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
		path ??= DefaultPath;
		baseUrl ??= NotEmpty(getEnvironmentVariable(BaseUrlEnvironmentVariable));
		model ??= NotEmpty(getEnvironmentVariable(ModelEnvironmentVariable));
		apiKey ??= NotEmpty(getEnvironmentVariable(ApiKeyEnvironmentVariable));
		if (model is null || baseUrl is null || (apiKey is null && !IsLocal(baseUrl)))
		{
			var read = ReadFile(path);
			if (read.Settings is not { } file)
				return read;
			if (file.IsServer)
			{
				if (baseUrl is null && file.BaseUrl is { } fileUrl)
				{
					if (!TryParseUrl(fileUrl, out _))
						return Failed(BadUrl(path, fileUrl));
					baseUrl = fileUrl;
				}
				model ??= file.Model;
			}
			if (apiKey is null && baseUrl is not null && file is { IsServer: true, BaseUrl: { } ownUrl } && SameServer(ownUrl, baseUrl))
				apiKey = file.ApiKey;
		}
		return new(new BeanCodeSettings(OpenAICompatibleProvider, baseUrl, model, apiKey), null);
	}

	/// <summary>
	/// The model these settings describe. Apple Intelligence: <see cref="AgentModels.AppleIntelligenceModel"/> (<paramref name="modelId"/> and
	/// <paramref name="reasoning"/> do not apply). A server: <see cref="AgentModels.OpenAICompatibleModel"/> for <paramref name="modelId"/>, or
	/// <see cref="Model"/> when it is null, with the limits of <see cref="AgentOptions.ForOpenAICompatible"/> and tool routing off, because a coding agent
	/// must be offered every tool.
	/// </summary>
	/// <param name="modelId">A model of the server other than the default one; null for <see cref="Model"/>.</param>
	/// <param name="reasoning">How hard the model thinks; null leaves it to the server.</param>
	/// <exception cref="InvalidOperationException">The settings name a server but no base URL or no model id.</exception>
	public IAgentModel CreateModel(string? modelId = null, ReasoningEffort? reasoning = null)
	{
		if (!IsServer)
			return AgentModels.AppleIntelligenceModel();
		var id = string.IsNullOrWhiteSpace(modelId) ? Model : modelId;
		if (string.IsNullOrWhiteSpace(BaseUrl) || string.IsNullOrWhiteSpace(id))
			throw new InvalidOperationException("The settings name a server but no base URL or no model.");
		return AgentModels.OpenAICompatibleModel(BaseUrl, id, ApiKey, () => AgentOptions.ForOpenAICompatible(reasoning, routeToolsByRequest: false));
	}

	/// <summary>The settings without the key, for logs.</summary>
	public override string ToString() =>
		$"BeanCodeSettings {{ Provider = {Provider}, BaseUrl = {BaseUrl}, Model = {Model}, ApiKey = {(string.IsNullOrEmpty(ApiKey) ? "none" : "[REDACTED]")} }}";

	static BeanCodeSettingsResult Failed(string error) => new(null, error);

	static string? NotEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;

	static bool TryParseUrl(string text, out Uri uri) =>
		Uri.TryCreate(text, UriKind.Absolute, out uri!) && uri.Scheme is "http" or "https";

	static bool IsLocal(string url) => TryParseUrl(url, out var uri) && uri.IsLoopback;

	/// <summary>Whether two base URLs name the same server: the same scheme, host, port and path, whatever the case of the host and a trailing slash.</summary>
	static bool SameServer(string first, string second) =>
		TryParseUrl(first, out var a) && TryParseUrl(second, out var b)
		&& Uri.Compare(a, b, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0
		&& string.Equals(a.AbsolutePath.TrimEnd('/'), b.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal);

	static string BadUrl(string path, string url) => $"{ErrorPrefix}{path}: baseUrl must be an http or https URL (got '{url}')";

	/// <summary>Reads the file and checks what is wrong with the file alone: its JSON and its provider. What a server run needs is left to <see cref="CheckServer"/>.</summary>
	static BeanCodeSettingsResult ReadFile(string path)
	{
		if (!File.Exists(path) && !Directory.Exists(path))
			return new(Default, null);
		string text;
		try
		{
			text = File.ReadAllText(path);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return Failed($"{ErrorPrefix}{path} could not be read: {OneLine(e.Message)}");
		}
		FileShape? shape;
		try
		{
			shape = JsonSerializer.Deserialize<FileShape>(text, FileOptions);
		}
		catch (JsonException e)
		{
			return Failed($"{ErrorPrefix}{path} is not valid JSON: {OneLine(e.Message)}");
		}
		if (shape is null)
			return Failed($"{ErrorPrefix}{path} is not valid JSON: it must hold one JSON object");
		var key = Clean(shape.ApiKey);
		if (Clean(shape.Provider) is not { } provider || string.Equals(provider, AppleIntelligenceProvider, StringComparison.OrdinalIgnoreCase))
			return new(new BeanCodeSettings(AppleIntelligenceProvider, ApiKey: key), null);
		if (string.Equals(provider, OpenAICompatibleProvider, StringComparison.OrdinalIgnoreCase))
			return new(new BeanCodeSettings(OpenAICompatibleProvider, Clean(shape.BaseUrl), Clean(shape.Model), key), null);
		return Failed($"{ErrorPrefix}{path}: provider must be {AppleIntelligenceProvider} or {OpenAICompatibleProvider} (got '{provider}')");
	}

	/// <summary>What a server in the file needs on its own: a base URL and a model, a usable URL, and a key unless the server is on this machine.</summary>
	static string? CheckServer(BeanCodeSettings server, string path)
	{
		if (server.BaseUrl is null || server.Model is null)
			return $"{ErrorPrefix}{path}: {OpenAICompatibleProvider} needs baseUrl and model";
		if (!TryParseUrl(server.BaseUrl, out var uri))
			return BadUrl(path, server.BaseUrl);
		return server.ApiKey is null && !uri.IsLoopback ? $"{ErrorPrefix}{path}: an apiKey is required for {uri.Host}" : null;
	}

	static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

	static string OneLine(string text) => text.ReplaceLineEndings(" ");
}

/// <summary>The outcome of reading the settings: the settings, or why they cannot be used (one line, naming the file and the field).</summary>
/// <param name="Settings">Null when <paramref name="Error"/> is set.</param>
/// <param name="Error">What is wrong, or null.</param>
public sealed record BeanCodeSettingsResult(BeanCodeSettings? Settings, string? Error);
