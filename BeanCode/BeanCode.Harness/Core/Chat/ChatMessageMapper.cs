using System.Text.Json;
using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Genai;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Core.Chat;

/// <summary>
/// Turns the agent loop's conversation (<see cref="Content"/>, <see cref="Part"/>) into Microsoft.Extensions.AI messages and back, so any
/// <see cref="IChatClient"/> can serve the loop and a host can keep the conversation as <see cref="ChatMessage"/>s.
/// </summary>
public static class ChatMessageMapper
{
	/// <summary>The output key of a function response (<c>{"output": "..."}</c>), as the tool scheduler writes it.</summary>
	const string OutputKey = "output";

	const string ErrorKey = "error";

	/// <summary>The loop's contents for <paramref name="messages"/>. System messages are left out (the loop sends its own system instruction).</summary>
	public static List<Content> ToContents(IEnumerable<ChatMessage> messages)
	{
		var contents = new List<Content>();
		var callNames = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var message in messages)
		{
			if (message.Role == ChatRole.System)
				continue;
			var role = message.Role == ChatRole.Assistant ? "model" : "user";
			var parts = new List<Part>();
			foreach (var item in message.Contents)
			{
				switch (item)
				{
					case TextReasoningContent:
						// Thinking is shown, not sent back.
						break;
					case TextContent text when text.Text.Length > 0:
						parts.Add(Part.FromText(text.Text));
						break;
					case FunctionCallContent call when !call.InformationalOnly:
						callNames[call.CallId] = call.Name;
						parts.Add(new Part { FunctionCall = new FunctionCall { Id = call.CallId, Name = call.Name, Args = ToJsonObject(call.Arguments) } });
						break;
					case FunctionResultContent result:
						if (!callNames.TryGetValue(result.CallId, out var name))
							break; // a result without its call (an on-device model ran the tool itself) cannot be sent
						parts.Add(new Part
						{
							FunctionResponse = new FunctionResponse
							{
								Id = result.CallId,
								Name = name,
								Response = new JsonObject { [OutputKey] = ResultText(result) },
							},
						});
						break;
					case DataContent data:
						parts.Add(new Part { InlineData = new InlineData { MimeType = data.MediaType, Data = Convert.ToBase64String(data.Data.Span) }, PartMetadata = ToolImageMetadata(data) });
						break;
				}
			}
			if (parts.Count == 0)
				continue;
			// The loop's history alternates user and model turns: a tool message joins the user turn it belongs to.
			if (contents.Count > 0 && contents[^1].Role == role)
				contents[^1] = contents[^1] with { Parts = [.. contents[^1].Parts ?? [], .. parts] };
			else
				contents.Add(new Content { Role = role, Parts = parts });
		}
		return contents;
	}

	/// <summary>The messages for the loop's <paramref name="contents"/>: model turns become assistant messages, function responses tool messages.</summary>
	public static List<ChatMessage> ToChatMessages(IEnumerable<Content> contents)
	{
		var messages = new List<ChatMessage>();
		foreach (var content in contents)
		{
			var parts = content.Parts ?? [];
			if (content.Role == "model")
			{
				var items = new List<AIContent>();
				foreach (var part in parts)
				{
					if (part.Thought == true)
						continue;
					if (part.FunctionCall is { } call)
						items.Add(new FunctionCallContent(call.Id ?? "", call.Name ?? "", ToArguments(call.Args)));
					else if (part.Text is { Length: > 0 } text)
						items.Add(new TextContent(text));
				}
				if (items.Count > 0)
					messages.Add(new ChatMessage(ChatRole.Assistant, items));
				continue;
			}
			var results = new List<AIContent>();
			var user = new List<AIContent>();
			foreach (var part in parts)
			{
				if (part.FunctionResponse is { } response)
				{
					results.Add(new FunctionResultContent(response.Id ?? "", ResponseText(response)));
					// A tool message holds text only: the pictures a tool result carries come after all the results, as one user message, in the order of the calls.
					foreach (var picture in response.Parts ?? [])
					{
						if (picture.InlineData is { } image)
							user.Add(ToDataContent(image, picture.PartMetadata));
					}
				}
				else if (part.Text is { Length: > 0 } text)
					user.Add(new TextContent(text));
				else if (part.InlineData is { } data)
					user.Add(ToDataContent(data, part.PartMetadata));
			}
			if (results.Count > 0)
				messages.Add(new ChatMessage(ChatRole.Tool, results));
			if (user.Count > 0)
				messages.Add(new ChatMessage(ChatRole.User, user));
		}
		return messages;
	}

	/// <summary>
	/// The options of one model call: the system instruction, the tools (the real functions when <paramref name="resolveTool"/> knows them,
	/// so a model that runs tools itself can call them; otherwise declarations only) and the output limits.
	/// </summary>
	public static ChatOptions ToChatOptions(GenerateContentConfig? config, Func<string, AIFunction?>? resolveTool)
	{
		var tools = new List<AITool>();
		foreach (var declaration in config?.Tools?.SelectMany(t => t.FunctionDeclarations ?? []) ?? [])
		{
			if (resolveTool?.Invoke(declaration.Name) is { } function)
				tools.Add(function);
			else
				tools.Add(AIFunctionFactory.CreateDeclaration(declaration.Name, declaration.Description,
					JsonSerializer.SerializeToElement(declaration.ParametersJsonSchema ?? new JsonObject { ["type"] = "object" })));
		}
		return new ChatOptions
		{
			Instructions = config?.SystemInstruction,
			Tools = tools.Count > 0 ? tools : null,
			ToolMode = tools.Count > 0 ? ChatToolMode.Auto : ChatToolMode.None,
			MaxOutputTokens = config?.MaxOutputTokens,
			Temperature = (float?)config?.Temperature,
			TopP = (float?)config?.TopP,
		};
	}

	/// <summary>The text of a tool result as the model reads it.</summary>
	public static string ResultText(FunctionResultContent result) => result.Result switch
	{
		null => "",
		string text => text,
		JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? "",
		var other => JsonSerializer.Serialize(other, AIJsonUtilities.DefaultOptions),
	};

	/// <summary>A picture as the model gets it. One that a tool returned is marked with what it shows and what it costs, so the loop can tell it from a picture the user attached.</summary>
	static DataContent ToDataContent(InlineData data, JsonObject? metadata)
	{
		var content = new DataContent(Convert.FromBase64String(data.Data), data.MimeType);
		if (metadata?[Part.ToolImageMetadata] is JsonValue shows && shows.TryGetValue<string>(out var description))
		{
			content.AdditionalProperties = new AdditionalPropertiesDictionary { [Part.ToolImageMetadata] = description };
			if (metadata[Part.ToolImageTokensMetadata] is JsonValue tokens && tokens.TryGetValue<int>(out var cost))
				content.AdditionalProperties[Part.ToolImageTokensMetadata] = cost;
		}
		return content;
	}

	/// <summary>The marker of a picture a tool returned, to put on its part again; null for any other picture.</summary>
	static JsonObject? ToolImageMetadata(DataContent data)
	{
		if (data.AdditionalProperties?.TryGetValue(Part.ToolImageMetadata, out var shows) != true || shows is not string description)
			return null;

		var metadata = new JsonObject { [Part.ToolImageMetadata] = description };
		if (data.AdditionalProperties.TryGetValue(Part.ToolImageTokensMetadata, out var tokens) && tokens is int cost)
			metadata[Part.ToolImageTokensMetadata] = cost;
		return metadata;
	}

	static string ResponseText(FunctionResponse response)
	{
		if (response.Response is not { } body)
			return "";
		if (body[OutputKey] is JsonValue output && output.TryGetValue<string>(out var text))
			return text;
		if (body[ErrorKey] is JsonValue error && error.TryGetValue<string>(out var problem))
			return "Error: " + problem;
		return body.ToJsonString();
	}

	static JsonObject ToJsonObject(IDictionary<string, object?>? arguments)
	{
		if (arguments is null)
			return [];
		return JsonSerializer.SerializeToNode(arguments, AIJsonUtilities.DefaultOptions) as JsonObject ?? [];
	}

	static Dictionary<string, object?> ToArguments(JsonObject? args)
	{
		var values = new Dictionary<string, object?>();
		foreach (var (key, value) in args ?? [])
			values[key] = value is null ? null : JsonSerializer.Deserialize<JsonElement>(value.ToJsonString());
		return values;
	}
}
