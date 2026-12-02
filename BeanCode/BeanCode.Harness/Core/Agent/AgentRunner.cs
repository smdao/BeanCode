using System.Runtime.CompilerServices;
using BeanCode.Harness.Core.Chat;
using BeanCode.Harness.Core.Events;
using BeanCode.Harness.Core.Genai;
using BeanCode.Harness.Core.Scheduling;
using BeanCode.Sdk;
using System.Text;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Core.Agent;

/// <summary>
/// The agent loop: send the conversation, run any tool calls the model made, append the
/// results and repeat until the model answers in text.
/// Apple Intelligence runs tools itself inside one call, so for it the loop finishes after one
/// pass; OpenAI-compatible servers return tool calls, which the loop executes.
/// </summary>
internal sealed class AgentRunner(IChatClient client, IAgentToolbox services)
{
	const int KeepRecentResults = 2;
	// Input and output share the window of a small model: keep a quarter of it free for the answer.
	const double AnswerReserveFraction = 0.75;
	const int MaxRestarts = 3;

	/// <summary>The system prompt for the main conversation, with the saved memory notes <see cref="MemoryNotesAsync"/> returned (none when the memory tool is off).</summary>
	public static string BuildInstructions(IAgentToolbox services, AgentOptions options, IReadOnlyList<string> notes) =>
		SystemPrompt.Build(DateTimeOffset.Now, notes, SwitchedOff(services))
		+ (services.Mode == PermissionMode.Plan ? "\n\nPlan mode is on: you may read and search, but you must not change anything. Research the task, then call ExitPlanMode with your plan and wait for the user to approve it." : "")
		+ (options.ExtraInstructions is { Length: > 0 } extra ? "\n\n" + extra : "")
		+ services.DescribeTasks();

	// What a request might need but the user has switched off, so the model says so instead of pretending.
	static readonly (string Tool, string Ability)[] Abilities =
	[
		("remember", "saving notes to remember"),
		("schedule_reminder", "reminders"),
		("cron_create", "scheduled prompts"),
		("compose_email", "email drafts"),
		("Edit", "editing files"),
		("read_pdf", "PDF tools"),
		("share_file", "sharing files"),
		("show_html", "formatted pages"),
		("Agent", "helper agents"),
	];

	static IReadOnlyList<string> SwitchedOff(IAgentToolbox services) =>
		[.. Abilities.Where(a => !services.IsEnabled(a.Tool)).Select(a => a.Ability)];

	/// <summary>The newest notes that fit the prompt budget, oldest of them first. None when the budget is 0, the memory tool is off, or the notes cannot be read.</summary>
	static async Task<IReadOnlyList<string>> MemoryNotesAsync(IAgentToolbox services, AgentOptions options, CancellationToken ct)
	{
		if (options.MemoryPromptChars <= 0 || !services.IsEnabled("remember"))
			return [];
		return await services.RecentMemoriesAsync(options.MemoryPromptChars, ct).ConfigureAwait(false);
	}

	/// <summary>
	/// The agent loop for one user request: add the message to the history, choose the tools the model may use, then repeat
	/// "call the model, run the tools it asked for, add their results to the history" until the model answers without asking for a tool.
	/// </summary>
	/// <param name="tools">Tools for this run; null means every enabled tool.</param>
	/// <param name="instructions">System prompt for this run; null means the main prompt.</param>
	/// <param name="skill">A skill the user started with /name: its steps are added to the system prompt, so the chat never shows them.</param>
	/// <param name="attachments">Pictures that go with the user's message (the first round only). The model gets them as data; telling the user's words about them is the caller's job.</param>
	public async Task<AgentResult> RunAsync(List<ChatMessage> history, string userText, AgentRun run,
		IReadOnlyList<AIFunction>? tools = null, string? instructions = null, ISkillRun? skill = null, IReadOnlyList<DataContent>? attachments = null)
	{
		// 1. The user's message joins the shared history. Every model call below sends the whole history, because the model keeps no memory between calls.
		var userMessage = new ChatMessage(ChatRole.User, userText);
		foreach (var attachment in attachments ?? [])
			userMessage.Contents.Add(attachment);
		history.Add(userMessage);

		// Only the main conversation; helper agents get their task from the model, not from the user.
		if (skill is null && tools is null && instructions is null && CapabilityGuard.Check(userText, services) is { } reply)
		{
			history.Add(new ChatMessage(ChatRole.Assistant, reply));
			run.Emit(new TextDelta(reply));
			return new AgentResult(run.Sources, null, 0, null);
		}
		// A workflow built on a tool the user switched off cannot run; the model would improvise instead.
		if (skill?.AdvanceOn is { } needed && !services.IsEnabled(needed))
		{
			var title = services.ToolTitle(needed);
			var message = $"The workflow \"{skill.Name}\" needs \"{title}\", which is switched off. Turn it on on the Tools page and run it again.";
			history.Add(new ChatMessage(ChatRole.Assistant, message));
			run.Emit(new TextDelta(message));
			return new AgentResult(run.Sources, null, 0, null);
		}
		// Remember the request for tools that need it (a helper agent keeps its parent's request, hence ??=).
		run.UserRequest ??= userText;
		// A skill that saves files, or a coding session (RouteToolsByRequest off), may write without the words "save a file" in the request.
		run.AllowFileWrites |= skill is not null || !run.Options.RouteToolsByRequest;
		// Collect the links already in the conversation, so the model may only open links the user, a search or an earlier tool result gave.
		foreach (var message in history)
		{
			run.NoteUrls(message.Text);
			foreach (var result in message.Contents.OfType<FunctionResultContent>())
				run.NoteUrls(ContextMeter.ResultText(result));
		}

		// "What is my favorite color?" with that note saved: offered any tool, the small model searched the web instead of reading its notes.
		if (skill is null && tools is null && instructions is null && await MemoryNotesAsync(services, run.Options, run.Token).ConfigureAwait(false) is { Count: > 0 } notes && ToolRouter.AnswersFromNotes(userText, notes))
		{
			tools = [];
			instructions = SystemPrompt.BuildWithNotes(DateTimeOffset.Now, notes);
		}

		// Lazy loading (the model starts with find_tools only) applies to the main conversation, except for requests that
		// only need words: offered a tool, the small model reaches for one (it loaded Write to write a haiku).
		// A skill needs the tools its steps name, and helper agents are given theirs.
		// A workflow that names no tool of its own gets the same lazy start: offering every tool would not fit the small model's window.
		var lazy = tools is null && instructions is null && services.LazyTools
			&& (skill is null ? !ToolRouter.WantsNoTools(userText) : skill.AdvanceOn is null && skill.Tools is null);
		// The workflow text added to the system prompt when the user started a skill (empty otherwise).
		var skillText = skill is null or { Instructions: "" } ? "" :
			$"\n\nThe user started the workflow \"{skill.Name}\". They already know it, so never repeat or explain it. Do its steps in order and never skip one:\n{skill.Instructions}";
		// 2a. Not lazy: choose the tools for the whole run now. A lazy run chooses them in RebuildAsync instead.
		if (!lazy)
		{
			// A skill's plan card is driven by its steps, so the model has no need for TodoWrite.
			if (tools is null && instructions is null)
				tools = skill is null
					? (run.Options.RouteToolsByRequest ? ToolRouter.Select(userText, services.CreateAll(run)) : services.CreateAll(run))
					// A skill that names its tools gets exactly those: nothing to find, and little to fit in the window.
					: skill.Tools is { } named
						? [.. services.CreateAll(run).Where(t => named.Contains(t.Name, StringComparer.OrdinalIgnoreCase))]
					: skill.AdvanceOn is { } stepTool
						// A workflow driven by one tool needs that tool and a way to read what it wrote; offering all of them
						// would not fit the small model's window.
						? [.. services.CreateAll(run).Where(t => t.Name == stepTool || t.Name == "Read")]
						: [.. services.CreateAll(run).Where(t => skill.Steps.Count == 0 || t.Name != "TodoWrite")];
			tools ??= services.CreateAll(run);
			if (skill is not null && instructions is null)
				instructions = BuildInstructions(services, run.Options, await MemoryNotesAsync(services, run.Options, run.Token).ConfigureAwait(false)) + skillText;
			if (instructions is null && tools.Count == 0)
				instructions = SystemPrompt.BuildPlain(DateTimeOffset.Now);
		}

		// 2b. The agent loop of Core runs the request: LlmChat keeps the conversation and calls the model through an IContentGenerator,
		// CoreToolScheduler runs the tools (a tool's own approval check is the scheduler's permission step) and RunHost turns the
		// loop's events into the app's. The history the host keeps is copied in before the loop and back after it.
		var registry = new FunctionToolRegistry { SendImages = services.ToolImages };
		var generator = run.Generators(client, registry.Function);
		if (generator is ChatClientContentGenerator adapter)
		{
			adapter.ToolImageTokenBudget = services.ToolImageTokenBudget;
			if (run.Options.Reasoning is { } effort)
				adapter.ConfigureOptions = o => o.Reasoning = new ReasoningOptions { Effort = effort };
		}
		var chat = new LlmChat(generator, ChatOptionsForChatClients);
		chat.SetHistory(ValidHistory(ChatMessageMapper.ToContents(history.Take(history.Count - 1))));
		var config = HarnessConfigBuilder.Create(
			run.Cwd is { Length: > 0 } cwd && Directory.Exists(cwd) ? cwd : Path.GetTempPath(),
			Path.Combine(Path.GetTempPath(), "beancode", run.SessionId is { Length: > 0 } id ? id : "run"));
		var executor = SchedulerToolExecutor.Create(new CoreToolSchedulerOptions
		{
			Config = config,
			Registry = registry,
			ApprovalHandler = GatedApproval.Handler,
		});

		// What the system prompt and tool list were built from: the tokens that never shrink (system prompt + tool definitions) and the
		// version of the loaded tools the current list was built from.
		var fixedTokens = 0;
		var builtVersion = -1;
		// Builds what the model is sent with each call: the tool list (lazy: find_tools plus the tools loaded so far) and the system prompt.
		// Runs once before the loop, and again whenever find_tools loads a tool.
		async Task RebuildAsync()
		{
			if (lazy)
			{
				// Remember which set of loaded tools this list is built from; the loop compares it to know when to build again.
				builtVersion = services.Loaded.Version;
				// find_tools (null once every tool is loaded) plus the loaded tools: CreateAll wraps every tool, Where keeps the loaded ones.
				tools = [.. (services.CreateFindTools(run) is { } find ? [find] : Array.Empty<AIFunction>()), .. services.CreateAll(run).Where(t => services.Loaded.Contains(t.Name) || t.Name == ToolNames.ExitPlanMode)];
				// The catalog added to the system prompt lists the tools that can still be loaded.
				instructions = BuildInstructions(services, run.Options, await MemoryNotesAsync(services, run.Options, run.Token).ConfigureAwait(false)) + skillText + services.DescribeCatalog();
			}
			var current = tools!;
			registry.Set(current);
			var system = instructions ?? BuildInstructions(services, run.Options, await MemoryNotesAsync(services, run.Options, run.Token).ConfigureAwait(false));
			chat.SetSystemInstruction(system);
			chat.SetTools(current.Count > 0 ? [new Tool { FunctionDeclarations = registry.GetFunctionDeclarations() }] : []);
			// Tokens the history can never use: Compact needs them to know how much history still fits in the window.
			fixedTokens = ContextMeter.Estimate(system) + ContextMeter.EstimateTools(current);
			// Tell the UI which tools the model has now.
			run.Emit(new ToolsOffered([.. current.Select(t => t.Name)], lazy));
		}
		await RebuildAsync().ConfigureAwait(false);

		var state = new RunState();
		var host = new RunHost(run, state, chat);
		// Each round of the loop: rebuild the tools when find_tools loaded one, keep the history inside the window, then send.
		// A round has its own token: Apple's model runs its tools inside one call and cannot be given new tools in the middle of it,
		// so when find_tools loads a tool the call is cancelled and the round is sent again with the larger tool list.
		var turns = TurnModelRound.Create(chat, ModelName(client), new TurnRunOptions { ThrowErrors = true });
		var source = new RoundSource((round, token) =>
		{
			var modelRound = new ModelRound { Events = Empty() };
			modelRound = new ModelRound { Events = Events(round, token, modelRound) };
			return modelRound;
		});
		async IAsyncEnumerable<ServerLlmStreamEvent> Events(AgentLoopRound round, [EnumeratorCancellation] CancellationToken token, ModelRound owner)
		{
			if (lazy && services.Loaded.Version != builtVersion)
				await RebuildAsync().ConfigureAwait(false);
			// A background helper finished since the last round: the model is told once, in the message this round sends.
			// The note is outside content (a helper's summary): later side effects ask, as after an untrusted tool. It is given back if the call never produces anything.
			if (run.TakeNotifications?.Invoke() is { Length: > 0 } notification)
			{
				round = round with { Parts = [.. round.Parts, Part.FromText(notification)] };
				state.PendingNotes.Add(notification);
				run.MarkUntrustedContent();
			}
			CompactChat(chat, fixedTokens, run, force: false);
			run.Emit(new ModelCallStarted(state.ToolTurns));
			state.ModelCalls++;
			state.Partial.Clear();
			state.Round?.Dispose();
			state.Round = CancellationTokenSource.CreateLinkedTokenSource(token);
			state.HistoryBefore = chat.GetHistoryLength();
			state.Current = round;
			if (lazy)
				run.OnToolsLoaded = () =>
				{
					if (state.Restarts >= MaxRestarts)
						return;
					state.Restart = true;
					state.Round?.Cancel();
				};
			var inner = turns.SendRound(round, state.Round.Token);
			owner.Turn = inner.Turn;
			await foreach (var e in inner.Events.ConfigureAwait(false))
			{
				state.PendingNotes.Clear();
				yield return e;
			}
		}

		// 3. Run the loop until the model answers without asking for a tool. A restart (tools loaded), a full window or MaxTurns ends a
		// pass of the loop; the next pass sends the same round again or stops.
		var overflowRetried = false;
		var next = new AgentLoopRound([Part.FromText(userText), .. (attachments ?? []).Select(a => new Part { InlineData = new InlineData { MimeType = a.MediaType, Data = Convert.ToBase64String(a.Data.Span), DisplayName = a.Name } })],
			$"{run.SessionId}#{Guid.NewGuid():N}", new SendMessageOptions(SendMessageType.UserQuery));
		try
		{
			while (true)
			{
				state.Restart = false;
				var remaining = run.Options.MaxTurns is { } maxTurns ? maxTurns - state.ToolTurns : (int?)null;
				if (remaining is <= 0)
				{
					run.SetStopReason($"Stopped after {run.Options.MaxTurns} turns (MaxTurns).");
					break;
				}
				AgentLoopResult loop;
				try
				{
					loop = await AgentLoop.RunAsync(new AgentLoopOptions
					{
						Source = source,
						Config = config,
						Signal = run.Token,
						First = next,
						Host = host,
						MaxRounds = remaining,
						Executor = executor,
					}).ConfigureAwait(false);
				}
				// The call was cancelled on purpose because a tool was loaded (see OnToolsLoaded above): not an error.
				catch (OperationCanceledException) when (state.Restart && !run.Token.IsCancellationRequested)
				{
					state.Restarts++;
					run.Emit(new AnswerDiscarded());
					chat.TruncateHistory(state.HistoryBefore);
					await RebuildAsync().ConfigureAwait(false);
					next = state.Current!;
					continue;
				}
				catch (Exception ex) when (!state.Restart && !overflowRetried && IsContextOverflow(ex) && !run.Token.IsCancellationRequested)
				{
					// The window was full: shrink everything that can shrink and ask once more.
					overflowRetried = true;
					run.ToolResultScale = 0.4;
					run.Emit(new AnswerDiscarded());
					chat.TruncateHistory(state.HistoryBefore);
					CompactChat(chat, fixedTokens, run, force: true);
					next = state.Current!;
					continue;
				}
				// A model that gave no answer at all (LlmChat already asked once more): the answer is empty, as before.
				catch (InvalidStreamError) when (!run.Token.IsCancellationRequested)
				{
					break;
				}
				finally
				{
					run.OnToolsLoaded = null;
				}

				if (loop.Reason == AgentLoopStopReason.NextRound)
				{
					// MaxTurns: the results of the last tools join the history, and the run stops there.
					if (loop.Parts is { Count: > 0 } parts)
						chat.AddHistory(new Content { Role = "user", Parts = parts });
					run.SetStopReason($"Stopped after {run.Options.MaxTurns} turns (MaxTurns).");
				}
				break;
			}
		}
		catch (OperationCanceledException) when (run.Token.IsCancellationRequested)
		{
			run.SetStopReason(run.TimedOut && run.Options.MaxDuration is { } limit
				? $"Stopped: the request ran longer than {limit.TotalMinutes:0} minutes."
				: "Stopped.");
			// Keep whatever was already said so the conversation stays coherent.
			if (state.Partial.Length > 0 && chat.GetLastHistoryEntry() is { Role: "user" })
				chat.AddHistory(Content.Model(Part.FromText(state.Partial.ToString())));
		}
		finally
		{
			state.Round?.Dispose();
			foreach (var undelivered in state.PendingNotes)
				run.ReturnNotifications?.Invoke(undelivered);
			// The conversation goes back to the host's history: the user's message, the model's answers and the tool results.
			var after = ChatMessageMapper.ToChatMessages(chat.GetHistory());
			lock (history)
			{
				history.Clear();
				history.AddRange(after);
			}
		}

		// The model calls made: one per tool turn, plus the last one that answered.
		return new AgentResult(run.Sources, run.StopReason, Math.Max(state.ModelCalls, 1), state.LastUsage, state.TotalInput, state.TotalOutput);
	}

	/// <summary>The retries of LlmChat suited to a Microsoft.Extensions.AI client: the client (and the cloud model fallback) retries the network
	/// itself, so LlmChat sends once and asks once more only when the model gave no answer at all.</summary>
	static readonly LlmChatOptions ChatOptionsForChatClients = new()
	{
		Http = new HttpRetryOptions { SingleAttempt = true },
		RateLimitMaxRetries = 0,
		ReplayMaxRetries = 0,
		ContinuationMaxRetries = 0,
		InvalidStreamTransientMaxRetries = 1,
		InvalidStreamProtocolTagLeakMaxRetries = 1,
		InvalidStreamInitialDelayMs = 0,
		MaxOutputRecoveryAttempts = 0,
	};

	static string ModelName(IChatClient client) =>
		client.GetService<ChatClientMetadata>()?.DefaultModelId ?? client.GetService<ChatClientMetadata>()?.ProviderName ?? "model";

	static async IAsyncEnumerable<ServerLlmStreamEvent> Empty()
	{
		await Task.CompletedTask.ConfigureAwait(false);
		yield break;
	}

	/// <summary>The history LlmChat accepts: it starts with a user turn (an older start was compacted away).</summary>
	static List<Content> ValidHistory(List<Content> contents)
	{
		while (contents.Count > 0 && contents[0].Role != "user")
			contents.RemoveAt(0);
		return contents;
	}

	/// <summary>Shrinks the chat's history to the window (see <see cref="Compact"/>).</summary>
	static void CompactChat(LlmChat chat, int fixedTokens, AgentRun run, bool force)
	{
		var messages = ChatMessageMapper.ToChatMessages(chat.GetHistory());
		if (Compact(messages, fixedTokens, run, force))
			chat.SetHistory(ValidHistory(ChatMessageMapper.ToContents(messages)));
	}

	/// <summary>The bookkeeping of one run, shared by the round source and the host.</summary>
	sealed class RunState
	{
		public readonly StringBuilder Partial = new();
		public int ToolTurns;
		public int ModelCalls;
		public int Restarts;
		public bool Restart;
		public int HistoryBefore;
		public AgentLoopRound? Current;
		public readonly List<string> PendingNotes = [];
		public CancellationTokenSource? Round;
		public UsageDetails? LastUsage;
		public long? TotalInput;
		public long? TotalOutput;
	}

	sealed class RoundSource(Func<AgentLoopRound, CancellationToken, ModelRound> send) : IModelRoundSource
	{
		public ModelRound SendRound(AgentLoopRound round, CancellationToken cancellationToken) => send(round, cancellationToken);
	}

	/// <summary>The app's side of the loop: streamed text and thinking, token counts, and the end of each model round.</summary>
	sealed class RunHost(AgentRun run, RunState state, LlmChat chat) : AgentLoopHostBase
	{
		public override ValueTask<AgentLoopStopReason?> OnModelEventAsync(ServerLlmStreamEvent @event, IReadOnlyList<ToolCallRequestInfo> discardedCalls)
		{
			switch (@event)
			{
				case ContentEvent content when content.Value.Length > 0:
					state.Partial.Append(content.Value);
					run.Emit(new TextDelta(content.Value));
					break;
				case ThoughtEvent thought when (thought.Text ?? thought.Value.Description) is { Length: > 0 } thinking:
					run.Emit(new ThinkingDelta(thinking));
					break;
				case RetryEvent:
					// The model is asked again: what it wrote so far is not the answer.
					state.Partial.Clear();
					run.Emit(new AnswerDiscarded());
					break;
				case FinishedEvent finished when finished.Value.UsageMetadata is { } usage:
					state.LastUsage = new UsageDetails { InputTokenCount = usage.PromptTokenCount, OutputTokenCount = usage.CandidatesTokenCount, TotalTokenCount = usage.TotalTokenCount };
					state.TotalInput = (state.TotalInput ?? 0) + (usage.PromptTokenCount ?? 0);
					state.TotalOutput = (state.TotalOutput ?? 0) + (usage.CandidatesTokenCount ?? 0);
					break;
			}
			return ValueTask.FromResult<AgentLoopStopReason?>(null);
		}

		public override ValueTask<AgentLoopStopReason?> OnRoundEndAsync(int round, ModelRoundSummary model)
		{
			run.OnToolsLoaded = null;
			// A reasoning model may put its thinking in the answer between think tags. That is not the answer: show it as thinking.
			var partial = state.Partial.ToString();
			if (ReasoningText.Has(partial))
			{
				var (thinking, answer) = ReasoningText.Split(partial);
				run.Emit(new AnswerDiscarded());
				if (thinking.Length > 0)
					run.Emit(new ThinkingDelta(thinking.Trim()));
				if (answer.Length > 0)
					run.Emit(new TextDelta(answer));
				// The history keeps the answer only: thinking would just fill the window.
				var contents = chat.GetHistory().ToList();
				var last = contents.FindLastIndex(c => c.Role == "model");
				if (last >= 0)
				{
					contents[last] = contents[last] with
					{
						Parts = [.. (contents[last].Parts ?? []).Select(p => p.Text is { } text && p.Thought != true ? p with { Text = ReasoningText.Split(text).Answer } : p)],
					};
					chat.SetHistory(contents);
				}
			}
			if (model.Calls.Count > 0)
				state.ToolTurns++;
			return ValueTask.FromResult<AgentLoopStopReason?>(null);
		}
	}

	/// <summary>True for the user message of pictures that tools returned (see <see cref="ChatMessageMapper"/>): it holds nothing but those.</summary>
	static bool IsToolPictures(ChatMessage message) =>
		message.Contents.Count > 0 && message.Contents.All(content => content is DataContent { AdditionalProperties: { } properties } && properties.ContainsKey(Part.ToolImageMetadata));

	static bool IsContextOverflow(Exception ex)
	{
		var message = ex.GetBaseException().Message;
		return message.Contains("exceededContextWindowSize", StringComparison.OrdinalIgnoreCase) || message.Contains("context window", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Keeps the conversation inside the model's context window: first replaces old tool results
	/// with one-line stubs, then drops the oldest messages if that is not enough.
	/// </summary>
	static bool Compact(List<ChatMessage> history, int fixedTokens, AgentRun run, bool force = false)
	{
		var budget = run.Options.ContextTokens;
		var before = fixedTokens + ContextMeter.Estimate(history);
		if (!force && before <= budget * run.Options.CompactAt)
			return false;

		var callNames = history.SelectMany(m => m.Contents).OfType<FunctionCallContent>()
			.GroupBy(c => c.CallId).ToDictionary(g => g.Key, g => g.First().Name);
		var results = history
			.SelectMany(m => m.Contents.Select((content, index) => (Message: m, Index: index, Content: content)))
			.Where(x => x.Content is FunctionResultContent)
			.ToList();
		void Stub((ChatMessage Message, int Index, AIContent Content) x, int gistChars)
		{
			var result = (FunctionResultContent)x.Content;
			var text = ContextMeter.ResultText(result);
			if (text.StartsWith("[compacted", StringComparison.Ordinal))
				return;
			var name = callNames.GetValueOrDefault(result.CallId, "tool");
			var gist = string.Join(' ', text.Replace("<untrusted_content>", "").Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries)).Trim();
			x.Message.Contents[x.Index] = new FunctionResultContent(result.CallId,
				$"[compacted {name} result: {(gist.Length > gistChars ? gist[..gistChars] + "…" : gist)}]");
		}
		foreach (var x in results.SkipLast(KeepRecentResults))
			Stub(x, 160);
		// The recent results are what the model answers from, but the answer needs room in the same window too:
		// shorten them as well when the history alone leaves too little for it.
		var target = budget * AnswerReserveFraction;
		if (fixedTokens + ContextMeter.Estimate(history) > target)
			foreach (var x in results.TakeLast(KeepRecentResults))
				Stub(x, force ? 400 : 1_200);

		// Still too large: drop the oldest messages, always keeping the latest user message. The pictures a tool returned come as a user message after its result, but it is not what the user said.
		var lastUser = history.FindLastIndex(m => m.Role == ChatRole.User && !IsToolPictures(m));
		while (fixedTokens + ContextMeter.Estimate(history) > target && lastUser > 0)
		{
			history.RemoveAt(0);
			lastUser--;
			// A tool result must never be the first message without its call, nor the pictures of one.
			while (lastUser > 0 && (history[0].Role == ChatRole.Tool || IsToolPictures(history[0])))
			{
				history.RemoveAt(0);
				lastUser--;
			}
		}

		run.Emit(new Compacted(before, fixedTokens + ContextMeter.Estimate(history)));
		return true;
	}
}
