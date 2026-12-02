using BeanCode.Harness.Core.Genai;

namespace BeanCode.Harness.Core.Tools;

/// <summary>
/// <c>PartListUnion</c> of <c>@google/genai</c>: a plain string, a single part or a list of parts.
/// Normalised with <see cref="ToParts"/> (a string becomes a text part).
/// </summary>
public readonly struct PartListUnion
{
    private readonly string? _text;
    private readonly IReadOnlyList<Part>? _parts;

    private PartListUnion(string? text, IReadOnlyList<Part>? parts)
    {
        _text = text;
        _parts = parts;
    }

    public bool IsString => _text is not null;

    /// <summary>The text when this union is a plain string, otherwise <c>null</c>.</summary>
    public string? Text => _text;

    public IReadOnlyList<Part> ToParts() =>
        _text is not null ? [Part.FromText(_text)] : _parts ?? [];

    public static implicit operator PartListUnion(string text) => new(text, null);

    public static implicit operator PartListUnion(Part part) => new(null, [part]);

    public static implicit operator PartListUnion(Part[] parts) => new(null, parts);

    public static implicit operator PartListUnion(List<Part> parts) => new(null, parts);

    public static PartListUnion From(IReadOnlyList<Part> parts) => new(null, parts);
}
