using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
namespace BeanCode.Harness.VectorMemory;

/// <summary>The notes for the system prompt: the newest that fit in a number of characters, each cut short, oldest of them first.</summary>
internal sealed class GetRecentMemoriesHandler(MemoryContext context) : MemoryCommandHandler<GetRecentMemories, MemoryTexts>(context)
{
	/// <summary>A note longer than this is cut and ends with an ellipsis.</summary>
	const int PromptNoteMaxChars = 200;

	protected override Task<MemoryTexts> Handle(GetRecentMemories command, CancellationToken ct)
	{
		if (command.MaxChars <= 0)
			return Task.FromResult(new MemoryTexts([]));

		var notes = new List<string>();
		var used = 0;
		foreach (var text in Context.Database.Locked(database => database.ReadTextsNewestFirst()))
		{
			var note = NoteText.Shorten(text, PromptNoteMaxChars);
			if (used + note.Length > command.MaxChars)
				break;
			notes.Add(note);
			used += note.Length;
		}
		notes.Reverse();
		return Task.FromResult(new MemoryTexts(notes));
	}

	protected override MemoryTexts Fail(string problem) => new([]) { Problem = problem };
}
