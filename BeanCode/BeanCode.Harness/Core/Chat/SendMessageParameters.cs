using BeanCode.Harness.Core.Genai;

namespace BeanCode.Harness.Core.Chat;

/// <summary>
/// Parameters for one send (<c>SendMessageParameters</c> of <c>@google/genai</c>): the message parts and the
/// request config. The abort signal travels as a separate <see cref="CancellationToken"/>.
/// </summary>
public sealed record SendMessageParameters(IReadOnlyList<Part> Message, GenerateContentConfig? Config = null);
