using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
using System.Globalization;
using System.Text;

namespace BeanCode.Harness.VectorMemory;

/// <summary>A note line of the old file.</summary>
/// <param name="Line">The line number in the file, counting from 1.</param>
/// <param name="CreatedUtc">The date on the line, as Unix seconds (UTC); for a line without a readable date, the time given to the reader.</param>
/// <param name="Text">The note.</param>
/// <param name="Dated">False when the line had no readable date, so <paramref name="CreatedUtc"/> is not part of what identifies the note.</param>
internal readonly record struct LegacyNote(int Line, long CreatedUtc, string Text, bool Dated);

/// <summary>What the old file held: the notes that parse, and the numbers of the note lines that do not.</summary>
internal sealed record LegacyFile(IReadOnlyList<LegacyNote> Notes, IReadOnlyList<int> FailedLines);

/// <summary>
/// Reads the old text-file memory: one note per line, <c>- yyyy-MM-dd HH:mm · text</c>, the time in local time. Lines that do not start with
/// <c>- </c> are not notes and are ignored, as the old store ignored them. Like the old store, every line that does start with it is a note:
/// one without a readable date at its start (<c>- text</c>, or anything else before a <c>·</c> that is not a date) is kept WHOLE, text and
/// all, and gets the time the caller gives; nothing is cut off, because the file is deleted after the import. Only a line with no text at
/// all (<c>- </c>, or a date and a <c>·</c> with nothing after it) is reported, so the file is never deleted with a note in it that was not moved.
/// </summary>
internal static class LegacyNotesReader
{
	const string NotePrefix = "- ";
	const string DateFormat = "yyyy-MM-dd HH:mm";
	const string Separator = " · ";

	static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

	/// <param name="path">The old file.</param>
	/// <param name="undatedUtc">The time, as Unix seconds (UTC), for the notes that have no readable date.</param>
	public static LegacyFile Read(string path, long undatedUtc)
	{
		var notes = new List<LegacyNote>();
		var failed = new List<int>();
		var lines = File.ReadAllLines(path, Utf8NoBom);
		for (var i = 0; i < lines.Length; i++)
		{
			if (!lines[i].StartsWith(NotePrefix, StringComparison.Ordinal))
				continue;
			if (TryParse(lines[i][NotePrefix.Length..], i + 1, undatedUtc, out var note))
				notes.Add(note);
			else
				failed.Add(i + 1);
		}
		return new LegacyFile(notes, failed);
	}

	static bool TryParse(string body, int line, long undatedUtc, out LegacyNote note)
	{
		note = default;
		var separator = body.IndexOf(Separator, StringComparison.Ordinal);
		// Only a date right before the first " · " is a date; the text is what follows it.
		if (separator == DateFormat.Length && DateTime.TryParseExact(body[..DateFormat.Length], DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
		{
			var text = NoteText.Normalize(body[(separator + Separator.Length)..]);
			if (text.Length == 0)
				return false;
			var created = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
			note = new LegacyNote(line, created.ToUnixTimeSeconds(), text, Dated: true);
			return true;
		}
		// Anything else is the note as it stands: a " · " in it belongs to the text.
		var whole = NoteText.Normalize(body);
		if (whole.Length == 0)
			return false;
		note = new LegacyNote(line, undatedUtc, whole, Dated: false);
		return true;
	}
}
