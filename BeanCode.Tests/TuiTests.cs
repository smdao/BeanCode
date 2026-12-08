using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeanCode.Cli;
using BeanCode.Cli.Tui;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>The interactive interface of BeanCode.Cli: key parsing, text width, the input editor, markdown, and whole sessions on a fake terminal.</summary>
public partial class TuiTests
{
	// ---------------------------------------------------------------- keys

	[Fact]
	public void Keys_arrows_modifiers_and_kitty_enter()
	{
		var parser = new KeyParser();
		var keys = parser.Feed("\x1b[A\x1b[B\x1bOC\x1b[1;5D\x1b[Z\x1b[13;2u\x1b\r\x1b[3~\x7f\r");
		Assert.Equal(
			[KeyKind.Up, KeyKind.Down, KeyKind.Right, KeyKind.WordLeft, KeyKind.ShiftTab, KeyKind.NewLine, KeyKind.NewLine, KeyKind.Delete, KeyKind.Backspace, KeyKind.Enter],
			keys.Select(k => k.Kind));
	}

	[Fact]
	public void Keys_lone_escape_waits_for_flush()
	{
		var parser = new KeyParser();
		Assert.Empty(parser.Feed("\x1b"));
		Assert.True(parser.HasPending);
		Assert.Equal(KeyKind.Escape, Assert.Single(parser.Flush()).Kind);
	}

	[Fact]
	public void Keys_bracketed_paste_across_chunks_is_one_paste()
	{
		var parser = new KeyParser();
		var first = parser.Feed("\x1b[200~line one\r\nline");
		Assert.Empty(first);
		var second = parser.Feed(" two\x1b[20");
		Assert.Empty(second);
		var keys = parser.Feed("1~x");
		Assert.Equal(KeyKind.Paste, keys[0].Kind);
		Assert.Equal("line one\nline two", keys[0].Text);
		Assert.Equal(new Key(KeyKind.Char, "x"), keys[1]);
	}

	[Fact]
	public void Keys_utf8_split_between_reads_is_kept_whole()
	{
		var parser = new KeyParser();
		var bytes = Encoding.UTF8.GetBytes("Việt");
		var keys = parser.Feed(bytes.AsSpan(0, 2)).Concat(parser.Feed(bytes.AsSpan(2))).ToList();
		Assert.Equal("Việt", string.Concat(keys.Select(k => k.Text)));
	}

	// ---------------------------------------------------------------- width

	[Fact]
	public void Width_counts_combining_marks_as_zero_and_cjk_as_two()
	{
		Assert.Equal(4, TextWidth.Of("Việt"));                 // precomposed
		Assert.Equal(4, TextWidth.Of("Việt"));     // combining dot below + circumflex
		Assert.Equal(4, TextWidth.Of("中文"));
		Assert.Equal(2, TextWidth.Of("\x1b[1mok\x1b[22m"));
	}

	[Fact]
	public void Wrap_breaks_at_spaces_and_carries_styles()
	{
		var lines = TextWidth.Wrap("\x1b[1mone two three\x1b[22m four", 9);
		Assert.Equal(["one two", "three", "four"], lines.Select(Plain));
		Assert.StartsWith("\x1b[1m", lines[1]);
		Assert.All(lines, l => Assert.True(TextWidth.Of(l) <= 9));
	}

	[Fact]
	public void Truncate_keeps_width_and_adds_ellipsis()
	{
		var cut = TextWidth.Truncate("abcdefghij", 5);
		Assert.Equal("abcd…", Plain(cut));
		Assert.Equal(5, TextWidth.Of(cut));
	}

	[Fact]
	public void Mascot_rows_keep_their_width_so_the_header_text_lines_up()
	{
		var large = Mascot.Large();
		Assert.Equal(13, large.Count);
		Assert.All(large, l => Assert.Equal(Mascot.Width, TextWidth.Of(l)));
		Assert.All(Mascot.Small(), l => Assert.Equal(Mascot.SmallWidth, TextWidth.Of(l)));
	}

	[Fact]
	public void Mascot_plays_its_scene_and_then_rests()
	{
		var rest = Mascot.Large();
		Assert.Equal(rest, Mascot.Large(Mascot.FrameAt(0)));
		Assert.Equal(rest, Mascot.Large(Mascot.FrameAt(Mascot.AnimationTicks)));
		var frames = Enumerable.Range(0, Mascot.AnimationTicks).Select(Mascot.FrameAt).ToList();
		foreach (var eyes in Enum.GetValues<MascotEyes>())
			Assert.Contains(frames, f => f.Eyes == eyes);
		Assert.Contains(frames, f => f.Hat > 0);
		Assert.Contains(frames, f => f.Hop > 0);
		Assert.Contains(frames, f => f.Wing == 2);
		Assert.Contains(frames, f => f.Sparkle > 0);
		// Every pose keeps the height and the width of the resting one, so the text beside it stays put.
		for (var t = 1; t < Mascot.AnimationTicks; t++)
		{
			if (frames[t] == frames[t - 1])
				continue;
			var drawn = Mascot.Large(frames[t]);
			Assert.Equal(rest.Count, drawn.Count);
			Assert.All(drawn, l => Assert.Equal(Mascot.Width, TextWidth.Of(l)));
		}
		Assert.NotEqual(rest, Mascot.Large(new MascotFrame(Eyes: MascotEyes.Left)));
		Assert.NotEqual(rest, Mascot.Large(new MascotFrame(Leaves: 3)));
		// The leaves land where they rest just as the scene ends.
		Assert.Equal(rest, Mascot.Large(new MascotFrame(Leaves: Mascot.AnimationTicks / 3)));
	}

	[Fact]
	public async Task Header_is_redrawn_while_idle_and_stays_after_exit()
	{
		var (run, terminal, folder) = Start(new ScriptedChat(() => Text("ok")));
		try
		{
			await WaitFor(terminal, "for shortcuts");
			var until = DateTime.UtcNow.AddSeconds(15);
			while (terminal.Output.Split("BeanCode v").Length < 4 && DateTime.UtcNow < until)
				await Task.Delay(50);
			Assert.True(terminal.Output.Split("BeanCode v").Length >= 4);
			terminal.Press(KeyKind.CtrlD);
			await run.WaitAsync(TimeSpan.FromSeconds(30));
			Assert.Contains("BeanCode v", terminal.Output[terminal.Output.LastIndexOf("for shortcuts", StringComparison.Ordinal)..]);
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	// ---------------------------------------------------------------- editor

	[Fact]
	public void Editor_deletes_a_whole_letter_with_its_tone_mark()
	{
		var editor = new PromptEditor();
		editor.Insert("tà");    // "tà" typed with a combining grave accent
		editor.Backspace();
		Assert.Equal("t", editor.Text);
	}

	[Fact]
	public void Editor_moves_between_lines_and_through_history()
	{
		var editor = new PromptEditor(["first", "second"]);
		editor.Insert("ab\ncd");
		Assert.True(editor.Up());
		Assert.Equal(2, editor.Cursor);
		Assert.False(editor.Up());
		Assert.True(editor.HistoryPrevious());
		Assert.Equal("second", editor.Text);
		Assert.True(editor.HistoryPrevious());
		Assert.Equal("first", editor.Text);
		Assert.True(editor.HistoryNext());
		Assert.True(editor.HistoryNext());
		Assert.Equal("ab\ncd", editor.Text);
	}

	[Fact]
	public void Editor_word_and_line_kills()
	{
		var editor = new PromptEditor();
		editor.Insert("hello brave world");
		editor.DeleteWordBack();
		Assert.Equal("hello brave ", editor.Text);
		editor.Home();
		editor.KillToEnd();
		Assert.Equal("", editor.Text);
	}

	// ---------------------------------------------------------------- markdown

	[Fact]
	public void Markdown_renders_blocks_for_the_terminal()
	{
		var md = """
			# Title

			Some **bold** and `code`.

			- one
			- [x] done

			```csharp
			var x = 1;
			```

			| a | b |
			|---|---|
			| 1 | 2 |
			""";
		var lines = Markdown.Render(md, 60).Select(Plain).ToList();
		Assert.Contains("Title", lines);
		Assert.Contains("Some bold and code.", lines);
		Assert.Contains("- one", lines);
		Assert.Contains("☒ done", lines);
		Assert.Contains("var x = 1;", lines);
		Assert.Contains(lines, l => l.StartsWith('┌'));
		Assert.Contains("│ 1 │ 2 │", lines);
		Assert.DoesNotContain(lines, l => l.Contains("```"));
	}

	[Fact]
	public void Diff_marks_added_and_removed_lines()
	{
		var diff = Diff.Lines("a\nb\nc", "a\nB\nc");
		Assert.Equal([DiffKind.Same, DiffKind.Removed, DiffKind.Added, DiffKind.Same], diff.Select(d => d.Kind));
		var rows = Diff.Render(diff, 10, 40, 100).Select(Plain).ToList();
		Assert.Contains(rows, r => r.TrimStart().StartsWith("11 - b", StringComparison.Ordinal));
		Assert.Contains(rows, r => r.TrimStart().StartsWith("11 + B", StringComparison.Ordinal));
	}

	// ---------------------------------------------------------------- whole sessions

	sealed class FakeTerminal : ITerminal
	{
		readonly StringBuilder _out = new();

		public int Width => 100;
		public int Height => 40;
		public bool Started { get; private set; }
		public bool Disposed { get; private set; }

		public event Action<Key>? KeyPressed;
		public event Action? Resized;

		public void Start() => Started = true;

		public void Write(string text)
		{
			lock (_out)
				_out.Append(text);
		}

		public string Output
		{
			get
			{
				lock (_out)
					return Plain(_out.ToString());
			}
		}

		public void Type(string text) => KeyPressed?.Invoke(new Key(KeyKind.Char, text));

		public void Press(KeyKind kind) => KeyPressed?.Invoke(new Key(kind));

		public void Resize() => Resized?.Invoke();

		public void Reassert()
		{
		}

		/// <summary>The programs the interface handed the terminal to (an editor), with their arguments.</summary>
		public List<System.Diagnostics.ProcessStartInfo> External { get; } = [];

		public int? RunExternal(System.Diagnostics.ProcessStartInfo program)
		{
			lock (External)
				External.Add(program);
			return 0;
		}

		public void Dispose() => Disposed = true;
	}

	sealed class ScriptedChat(params Func<IList<AIContent>>[] replies) : IChatClient
	{
		int _next;

		public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
			throw new NotSupportedException();

		public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
			[EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			var reply = replies[Math.Min(_next++, replies.Length - 1)]();
			await Task.Yield();
			yield return new ChatResponseUpdate(ChatRole.Assistant, reply) { FinishReason = ChatFinishReason.Stop };
		}

		public object? GetService(Type serviceType, object? serviceKey = null) => null;

		public void Dispose()
		{
		}
	}

	static IList<AIContent> Text(string text) => [new TextContent(text)];

	static IList<AIContent> Call(string id, string name, object arguments) =>
		[new FunctionCallContent(id, name, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments)))];

	static async Task WaitFor(FakeTerminal terminal, string text, int seconds = 15)
	{
		var until = DateTime.UtcNow.AddSeconds(seconds);
		while (!terminal.Output.Contains(text, StringComparison.Ordinal))
		{
			if (DateTime.UtcNow > until)
				throw new TimeoutException($"'{text}' never appeared. Screen:\n{terminal.Output[^Math.Min(3000, terminal.Output.Length)..]}");
			await Task.Delay(20);
		}
	}

	static (Task<int> Run, FakeTerminal Terminal, string Folder) Start(IChatClient chat, params string[] extraArgs) =>
		StartIn(null, null, chat, extraArgs);

	static (Task<int> Run, FakeTerminal Terminal, string Folder) StartIn(string? existing, string? trustStore, IChatClient chat, params string[] extraArgs) =>
		StartWith(existing, trustStore, chat, _ => null, extraArgs);

	static (Task<int> Run, FakeTerminal Terminal, string Folder) StartWith(string? existing, string? trustStore, IChatClient chat, Func<string, string?> variables, params string[] extraArgs)
	{
		var folder = existing ?? Path.Combine(Path.GetTempPath(), "beancode-tui-test-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		var terminal = new FakeTerminal();
		var env = new CliEnvironment
		{
			GetEnvironmentVariable = variables,
			ConfigFolder = Path.Combine(folder, ".config"),
			CurrentDirectory = folder,
			SessionsRoot = Path.Combine(folder, ".sessions"),
			SettingsPath = Path.Combine(folder, "settings.test.json"),
			StdinIsTerminal = true,
			CanRunInteractive = true,
			Terminal = () => terminal,
			ChatClient = () => chat,
			TrustStorePath = trustStore,
		};
		var run = Task.Run(() => CliApp.RunAsync(["--model", "test-model", "--no-shell", .. extraArgs], new StringReader(""), new StringWriter(), new StringWriter(), CancellationToken.None, env));
		return (run, terminal, folder);
	}

	[Fact]
	public async Task Untrusted_folder_asks_first_and_no_exits()
	{
		var store = Path.Combine(Path.GetTempPath(), "beancode-trust-" + Guid.NewGuid().ToString("N") + ".json");
		var (run, terminal, folder) = StartIn(null, store, new ScriptedChat(() => Text("ok")));
		try
		{
			await WaitFor(terminal, "Accessing workspace:");
			Assert.Contains("❯ No, exit", terminal.Output);
			Assert.Contains("Yes, I trust this folder", terminal.Output);
			terminal.Press(KeyKind.Enter); // the first choice is No
			Assert.Equal(CliExitCodes.Completed, await run.WaitAsync(TimeSpan.FromSeconds(30)));
			Assert.DoesNotContain("for shortcuts", terminal.Output);
			Assert.False(File.Exists(store));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task Trusting_a_folder_is_remembered()
	{
		var store = Path.Combine(Path.GetTempPath(), "beancode-trust-" + Guid.NewGuid().ToString("N") + ".json");
		var (run, terminal, folder) = StartIn(null, store, new ScriptedChat(() => Text("ok")));
		try
		{
			await WaitFor(terminal, "Accessing workspace:");
			terminal.Press(KeyKind.Down);
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "for shortcuts");
			Assert.Contains("BeanCode v", terminal.Output);
			Assert.Contains("test-model", terminal.Output);
			terminal.Press(KeyKind.CtrlD);
			await run.WaitAsync(TimeSpan.FromSeconds(30));
			Assert.True(File.Exists(store));

			var (again, second, _) = StartIn(folder, store, new ScriptedChat(() => Text("ok")));
			await WaitFor(second, "for shortcuts");
			Assert.DoesNotContain("Accessing workspace:", second.Output);
			second.Press(KeyKind.CtrlD);
			await again.WaitAsync(TimeSpan.FromSeconds(30));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
			File.Delete(store);
		}
	}

	[Fact]
	public async Task Memory_lists_the_instruction_files_and_opens_the_chosen_one_in_the_editor()
	{
		var (run, terminal, folder) = StartWith(null, null, new ScriptedChat(() => Text("ok")), name => name == "VISUAL" ? "myedit --wait" : null);
		try
		{
			await WaitFor(terminal, "for shortcuts");
			terminal.Type("/memory");
			terminal.Press(KeyKind.Escape); // close the command menu
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "User instructions");
			Assert.Contains("Project instructions", terminal.Output);
			Assert.Contains("Auto-memory: on", terminal.Output);
			terminal.Press(KeyKind.Down); // Project instructions
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "Changes are read at the start of the next session");
			var program = Assert.Single(terminal.External);
			Assert.Contains("myedit --wait \"$1\"", program.ArgumentList);
			Assert.Contains(Path.Combine(folder, "BEANCODE.md"), program.ArgumentList);
			Assert.True(File.Exists(Path.Combine(folder, "BEANCODE.md")));
			terminal.Press(KeyKind.CtrlD);
			await run.WaitAsync(TimeSpan.FromSeconds(30));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task Imports_from_outside_the_project_are_asked_about_once_after_the_trust_question()
	{
		var store = Path.Combine(Path.GetTempPath(), "beancode-trust-" + Guid.NewGuid().ToString("N") + ".json");
		var outside = Path.Combine(Path.GetTempPath(), "beancode-shared-" + Guid.NewGuid().ToString("N") + ".md");
		File.WriteAllText(outside, "Shared rule S.");
		var folder = Path.Combine(Path.GetTempPath(), "beancode-tui-test-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		File.WriteAllText(Path.Combine(folder, "BEANCODE.md"), "@" + outside);
		var prompts = new List<string?>();
		var chat = new ScriptedModelChat(options =>
		{
			lock (prompts)
				prompts.Add(options?.Instructions);
			return [new TextContent("ok")];
		});
		try
		{
			var (run, terminal, _) = StartIn(folder, store, chat);
			await WaitFor(terminal, "Accessing workspace:");
			terminal.Press(KeyKind.Down);
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "Allow external BEANCODE.md file imports?");
			Assert.Contains(Path.GetFileName(outside)[..20], terminal.Output);
			terminal.Press(KeyKind.Enter); // Yes
			await WaitFor(terminal, "for shortcuts");
			terminal.Type("hi");
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "ok");
			terminal.Press(KeyKind.CtrlD);
			await run.WaitAsync(TimeSpan.FromSeconds(30));
			Assert.Contains("Shared rule S.", prompts[0]);

			var (again, second, _) = StartIn(folder, store, chat);
			await WaitFor(second, "for shortcuts");
			Assert.DoesNotContain("Allow external BEANCODE.md file imports?", second.Output);
			second.Press(KeyKind.CtrlD);
			await again.WaitAsync(TimeSpan.FromSeconds(30));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
			File.Delete(store);
			File.Delete(outside);
		}
	}

	[Fact]
	public async Task A_hash_sign_is_typed_as_text_and_no_longer_opens_a_memory_mode()
	{
		var (run, terminal, folder) = Start(new ScriptedChat(() => Text("ok")));
		try
		{
			await WaitFor(terminal, "for shortcuts");
			terminal.Type("#");
			terminal.Type("x");
			await Task.Delay(200);
			Assert.DoesNotContain("# to memorize", terminal.Output);
			Assert.DoesNotContain("Add to memory", terminal.Output);
			terminal.Press(KeyKind.Backspace);
			terminal.Press(KeyKind.Backspace);
			terminal.Press(KeyKind.CtrlD);
			await run.WaitAsync(TimeSpan.FromSeconds(30));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task Session_shows_welcome_answer_and_tools_then_exits()
	{
		var chat = new ScriptedChat(
			() => Call("w1", "Write", new { file_path = "notes.txt", content = "hello\nworld\n" }),
			() => Text("Wrote **notes.txt** for you."));
		var (run, terminal, folder) = Start(chat);
		try
		{
			await WaitFor(terminal, "for shortcuts");
			Assert.Contains("? for shortcuts", terminal.Output);
			Assert.True(terminal.Started);

			terminal.Type("make notes");
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "Wrote notes.txt for you.");

			var screen = terminal.Output;
			Assert.Contains("> make notes", screen);
			Assert.Contains("● Write(notes.txt)", screen);
			Assert.Contains("⎿  Wrote 2 lines to notes.txt", screen);
			Assert.Contains("● Wrote notes.txt for you.", screen);
			Assert.Equal("hello\nworld\n", await File.ReadAllTextAsync(Path.Combine(folder, "notes.txt")));

			terminal.Press(KeyKind.CtrlD);
			Assert.Equal(CliExitCodes.Completed, await run.WaitAsync(TimeSpan.FromSeconds(30)));
			Assert.True(terminal.Disposed);
			Assert.Contains("beancode --resume", terminal.Output);
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task Edit_asks_in_a_dialog_and_shows_the_diff()
	{
		var chat = new ScriptedChat(
			() => Call("e1", "Edit", new { file_path = "a.txt", old_string = "two", new_string = "TWO" }),
			() => Text("Changed it."));
		var (run, terminal, folder) = Start(chat);
		try
		{
			await File.WriteAllTextAsync(Path.Combine(folder, "a.txt"), "one\ntwo\nthree\n");
			await WaitFor(terminal, "for shortcuts");
			terminal.Type("edit a.txt");
			terminal.Press(KeyKind.Enter);

			await WaitFor(terminal, "Do you want to make this edit to a.txt?");
			Assert.Contains("Edit file", terminal.Output);
			Assert.Contains("❯ 1. Yes", terminal.Output);
			Assert.Contains("2. Yes, allow all edits during this session (shift+tab)", terminal.Output);
			Assert.Contains("3. No, and tell BeanCode what to do differently (esc)", terminal.Output);

			terminal.Type("1");
			await WaitFor(terminal, "Changed it.");
			Assert.Contains("● Update(a.txt)", terminal.Output);
			Assert.Contains("Updated a.txt with 1 addition and 1 removal", terminal.Output);
			Assert.Matches(new Regex(@"2 - two"), terminal.Output);
			Assert.Matches(new Regex(@"2 \+ TWO"), terminal.Output);
			Assert.Equal("one\nTWO\nthree\n", await File.ReadAllTextAsync(Path.Combine(folder, "a.txt")));

			// The first Ctrl+C stops a query that is still finishing; keep pressing until the double press exits.
			for (var i = 0; i < 20 && !run.IsCompleted; i++)
			{
				terminal.Press(KeyKind.CtrlC);
				terminal.Press(KeyKind.CtrlC);
				await Task.WhenAny(run, Task.Delay(250));
			}
			Assert.Equal(CliExitCodes.Completed, await run.WaitAsync(TimeSpan.FromSeconds(30)));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task Declining_with_escape_interrupts_and_leaves_the_file()
	{
		var chat = new ScriptedChat(
			() => Call("e1", "Edit", new { file_path = "a.txt", old_string = "two", new_string = "TWO" }),
			() => Text("should not be reached"));
		var (run, terminal, folder) = Start(chat);
		try
		{
			await File.WriteAllTextAsync(Path.Combine(folder, "a.txt"), "one\ntwo\n");
			await WaitFor(terminal, "for shortcuts");
			terminal.Type("edit");
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "Do you want to make this edit");
			terminal.Press(KeyKind.Escape);
			await WaitFor(terminal, "Interrupted by user");
			Assert.Equal("one\ntwo\n", await File.ReadAllTextAsync(Path.Combine(folder, "a.txt")));
			terminal.Press(KeyKind.CtrlD);
			await run.WaitAsync(TimeSpan.FromSeconds(30));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task Writes_own_dialog_shows_the_text_it_will_write()
	{
		var chat = new ScriptedChat(
			() => Call("w1", "Write", new { file_path = "notes.txt", content = "first new line\nsecond new line\n" }),
			() => Text("Saved it."));
		var (run, terminal, folder) = Start(chat);
		try
		{
			// The file exists, so Write asks its own question.
			await File.WriteAllTextAsync(Path.Combine(folder, "notes.txt"), "old\n");
			await WaitFor(terminal, "for shortcuts");
			terminal.Type("save notes.txt");
			terminal.Press(KeyKind.Enter);

			await WaitFor(terminal, "Do you want to overwrite notes.txt?");
			Assert.Contains("1 + first new line", terminal.Output);
			Assert.Contains("2 + second new line", terminal.Output);

			terminal.Type("1");
			await WaitFor(terminal, "Saved it.");
			terminal.Press(KeyKind.CtrlD);
			terminal.Press(KeyKind.CtrlD);
			await run.WaitAsync(TimeSpan.FromSeconds(30));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task No_on_Writes_own_dialog_stops_the_run_and_leaves_the_file()
	{
		var askedAgain = false;
		var chat = new ScriptedChat(
			() => Call("w1", "Write", new { file_path = "notes.txt", content = "changed\n" }),
			() =>
			{
				askedAgain = true;
				return Text("should not be reached");
			});
		var (run, terminal, folder) = Start(chat);
		try
		{
			await File.WriteAllTextAsync(Path.Combine(folder, "notes.txt"), "old\n");
			await WaitFor(terminal, "for shortcuts");
			terminal.Type("save notes.txt");
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "Do you want to overwrite notes.txt?");

			terminal.Type("3");
			await WaitFor(terminal, "Interrupted by user");
			Assert.False(askedAgain, "The model was called again after the user answered No.");
			Assert.Equal("old\n", await File.ReadAllTextAsync(Path.Combine(folder, "notes.txt")));
			terminal.Press(KeyKind.CtrlD);
			terminal.Press(KeyKind.CtrlD);
			await run.WaitAsync(TimeSpan.FromSeconds(30));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task Slash_menu_shift_tab_and_shortcuts()
	{
		var (run, terminal, folder) = Start(new ScriptedChat(() => Text("ok")));
		try
		{
			await WaitFor(terminal, "for shortcuts");
			// Five at a time, as Claude Code shows them.
			terminal.Type("/comp");
			await WaitFor(terminal, "Summarize the conversation to free context");
			Assert.Contains("/compact", terminal.Output);
			terminal.Press(KeyKind.Escape);
			for (var i = 0; i < 5; i++)
				terminal.Press(KeyKind.Backspace);
			terminal.Type("/exi");
			await WaitFor(terminal, "Exit the REPL");
			terminal.Press(KeyKind.Escape);
			for (var i = 0; i < 4; i++)
				terminal.Press(KeyKind.Backspace);

			terminal.Press(KeyKind.ShiftTab);
			await WaitFor(terminal, "⏵⏵ accept edits on (shift+tab to cycle)");
			terminal.Press(KeyKind.ShiftTab);
			await WaitFor(terminal, "⏸ plan mode on (shift+tab to cycle)");

			terminal.Type("?");
			await WaitFor(terminal, "double tap esc to clear input");

			terminal.Type("/status");
			terminal.Press(KeyKind.Enter);
			await WaitFor(terminal, "Working directory");
			Assert.Contains("test-model", terminal.Output);

			terminal.Type("/exit");
			terminal.Press(KeyKind.Escape); // close the menu
			terminal.Press(KeyKind.Enter);
			Assert.Equal(CliExitCodes.Completed, await run.WaitAsync(TimeSpan.FromSeconds(30)));
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public async Task Print_flag_and_pipes_keep_the_plain_output()
	{
		var folder = Path.Combine(Path.GetTempPath(), "beancode-tui-test-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		try
		{
			var terminal = new FakeTerminal();
			var stdout = new StringWriter();
			var env = new CliEnvironment
			{
				GetEnvironmentVariable = _ => null,
				CurrentDirectory = folder,
				SessionsRoot = Path.Combine(folder, ".sessions"),
				SettingsPath = Path.Combine(folder, "settings.test.json"),
				CanRunInteractive = true,
				Terminal = () => terminal,
				ChatClient = () => new ScriptedChat(() => Text("plain answer")),
			};
			var code = await CliApp.RunAsync(["--model", "m", "--print", "hi"], new StringReader(""), stdout, new StringWriter(), CancellationToken.None, env);
			Assert.Equal(CliExitCodes.Completed, code);
			Assert.Equal("plain answer", stdout.ToString().Trim());
			Assert.False(terminal.Started);
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public void Apple_intelligence_needs_the_macos_build()
	{
		var parsed = CliOptionsParser.Parse(["--model", "apple-intelligence", "hi"], _ => null, Path.GetTempPath(), Path.Combine(Path.GetTempPath(), "no-settings-" + Guid.NewGuid().ToString("N") + ".json"));
		Assert.Null(parsed.Options);
		Assert.Contains("BeanCodeMacOSBuild=true", parsed.Error);
	}

	static string Plain(string text) => AnsiPattern().Replace(text, "");

	[GeneratedRegex(@"\x1b(\[[ -?]*[@-~]|\][^\x07]*\x07|.)")]
	private static partial Regex AnsiPattern();
}
