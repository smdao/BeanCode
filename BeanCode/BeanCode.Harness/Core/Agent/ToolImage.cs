namespace BeanCode.Sdk;

/// <summary>
/// A picture a tool returns with its text, a screenshot for example. The model gets it as a user message after the tool results, and only when
/// <c>AgentClientOptions.ToolImages</c> is on. The picture is not saved in the session file.
/// </summary>
/// <param name="Data">The bytes of the picture.</param>
/// <param name="MediaType">The type of the picture, such as <c>image/png</c>.</param>
/// <param name="Description">What the picture shows in a few words, such as <c>screenshot of Notes</c>.</param>
/// <param name="EstimatedTokens">How many tokens the picture costs the model; null counts the default (1,500).</param>
public sealed record ToolImage(ReadOnlyMemory<byte> Data, string MediaType, string Description = "", int? EstimatedTokens = null);

/// <summary>
/// What a function of an in-process server (<see cref="McpSdkServer"/>) returns to give the model a text and pictures. The function derives from <c>AIFunction</c> and returns this from its
/// <c>InvokeCoreAsync</c>: a function made by <c>AIFunctionFactory.Create</c> has its result turned into JSON, which this is not meant for. The text goes through the same cut, wrapping
/// and display as any tool's text, and the pictures follow it to the model. A tool that fails (its text starts with <c>Error:</c>, or it throws) sends no picture.
/// </summary>
/// <param name="Text">What the tool says.</param>
/// <param name="Images">The pictures, in the order the model should see them.</param>
public sealed record ToolResultWithImages(string Text, IReadOnlyList<ToolImage> Images);
