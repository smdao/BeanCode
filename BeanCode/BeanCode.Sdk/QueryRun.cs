using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.AI;

namespace BeanCode.Sdk;

/// <summary>The state and callbacks of one <c>AgentClient.QueryAsync</c> call: the channel the worker writes to, the text collected so far, and the worker itself.</summary>
/// <remarks>It runs on the worker's threads, so everything it shares is a lock, a concurrent collection or the channel.</remarks>
internal sealed class QueryRun
{
	readonly AgentClient _agent;
	string _sent;				   // what the model sees as the user's message; a long prompt in it is replaced by its digest when the worker starts
	readonly string? _longPrompt;  // the prompt as typed, when it is too long for the window (_sent starts with it); otherwise null
	readonly SkillStart? _skill;
	readonly string? _loopText;
	readonly QueryOptions? _options;
	readonly CancellationToken _token;
	readonly IReadOnlyList<DataContent>? _images;  // pictures sent with the prompt; the model gets them with the first message only
	readonly StringBuilder _answer = new();   // all the text the model wrote in this query; becomes ResultMessage.Result
	readonly StringBuilder _pending = new();  // text since the last tool call or model call, not yet sent as an AssistantMessage
	readonly StringBuilder _thinking = new(); // reasoning text, same rule as `_pending`
	int _toolCalls;
	readonly Stopwatch _stopwatch = Stopwatch.StartNew();
	readonly string _model;
	readonly ConcurrentDictionary<string, JsonObject> _inputs = new(); // tool input by call id, to report a declined call
	readonly ConcurrentDictionary<string, (string Tool, Stopwatch Clock)> _clocks = new(); // running time by call id, for progress messages
	readonly ConcurrentQueue<PermissionDenial> _denials = new();	   // calls the user or a hook declined, reported in the result
	readonly List<SessionRecord> _toolLog = [];						// tool calls to write to the session file

	/// <summary>
	/// Captures what the worker needs: the message to send, the skill run, the texts to strip from the history afterwards, the options and the token that stops the run.
	/// </summary>
	/// <param name="agent">The client that owns the conversation, history, tools and options.</param>
	/// <param name="sent">The text the model sees as the user's message.</param>
	/// <param name="skill">The skill the user started for this query (its arguments are filled in and its commands run when the worker starts), or null.</param>
	/// <param name="loopText">Loop instructions to add to the end of the message, stripped from the history afterwards.</param>
	/// <param name="options">The query options, used to find the loop run.</param>
	/// <param name="token">Stops the agent when cancelled.</param>
	/// <param name="longPrompt">The prompt, when it is too long for the model's window (see <see cref="LongPrompt"/>); <paramref name="sent"/> starts with it. Otherwise null.</param>
	/// <param name="images">The pictures sent with the prompt, or null.</param>
	public QueryRun(AgentClient agent, string sent, SkillStart? skill, string? loopText, QueryOptions? options, CancellationToken token, string? longPrompt = null, IReadOnlyList<DataContent>? images = null)
	{
		_agent = agent;
		_sent = sent;
		_longPrompt = longPrompt;
		_skill = skill;
		_loopText = loopText;
		_options = options;
		_token = token;
		_images = images;
		_model = agent.ModelName();
	}

	/// <summary>How many times Stop hooks may send the model back to work in one query.</summary>
	const int MaxStopRounds = 8;

	/// <summary>True for a turn started by the notes of finished helpers.</summary>
	public bool UntrustedStart { get; init; }

	public Channel<AgentMessage> Channel { get; } = System.Threading.Channels.Channel.CreateUnbounded<AgentMessage>(new UnboundedChannelOptions { SingleReader = true });

	/// <summary>
	/// Sends the current task list to the caller as a PlanMessage. Subscribed to the task board while a query runs.
	/// </summary>
	public void PublishPlan() => Channel.Writer.TryWrite(new PlanMessage(_agent._tasks.Steps));

	/// <summary>
	/// The worker runs the agent (the model call / tool call loop in AgentRunner.RunAsync). Whatever happens, it ends by writing one
	/// ResultMessage and completing the channel; that is what ends the read loop in QueryAsync.
	/// Starts RunAsync on the thread pool. It is not tied to the caller's token, so the worker can still finish the stream with a result when the caller cancels.
	/// </summary>
	/// <returns>The worker task; it ends after the result is written and the channel is completed.</returns>
	public Task StartWorker() => Task.Run(RunAsync, CancellationToken.None);

	/// <summary>
	/// Steps: run the agent; trim the loop and skill text from the saved history; close the plan card if its work is done; build the result
	/// (also for cancel and failure); stop watching the plan; handle /loop stop; save the session; write the result and complete the channel.
	/// </summary>
	/// <returns>A task that always finishes normally: errors become an error result.</returns>
	private async Task RunAsync()
	{
		var agent = _agent;
		ResultMessage result;
		// Every debug-log line written by this query carries the session id (several sessions of one app write to one file).
		using var logMark = BeanCode.Harness.Core.Diagnostics.DebugLogger.ForSession(agent._sessionId);
		try
		{
			using var run = new AgentRun(agent._chat, agent._host, agent._runtime, Emit, _token) { Hooks = agent._hooks, SessionId = agent._sessionId, Cwd = agent.Workspace.Root, Generators = agent.CreateGenerator, TakeNotifications = agent.TakeNotes, ReturnNotifications = agent.ReturnNotes, Nested = agent.NestedInstructions,
				NestedSkills = agent.Skills.Sources.ProjectSkills ? agent.Skills.OnFileTouched : null };
			// A turn that starts from a note about a helper reads text a helper wrote from outside content: side effects after it ask, as after an untrusted tool.
			if (UntrustedStart)
				run.MarkUntrustedContent();
			var runner = new AgentRunner(agent._chat, agent._services);
			// A prompt too big for the window is read in pieces first: the conversation keeps the digest, and the workspace file has the whole text.
			if (_longPrompt is not null && _sent.StartsWith(_longPrompt, StringComparison.Ordinal))
			{
				var digest = await LongPrompt.DigestAsync(_longPrompt, agent._chat, agent._runtime, agent.Workspace,
					note => Channel.Writer.TryWrite(new ToolProgressMessage("long-prompt", "LongPrompt", note, false, _stopwatch.Elapsed.TotalSeconds)), _token).ConfigureAwait(false);
				_sent = digest + _sent[_longPrompt.Length..];
			}
			var (skillRun, skillTail, kept) = await StartSkillAsync(run).ConfigureAwait(false);
			_sent += (skillTail ?? "") + (_loopText ?? "");
			var finished = await runner.RunAsync(agent._history, _sent, run, skill: skillRun, attachments: _images).ConfigureAwait(false);
			// The Stop hooks, as in Claude Code: one that blocks with a reason (exit code 2, or "decision": "block") makes the model go on, with the
			// reason as the next message. The hook is told when the model already went on because of it, so it can let it stop.
			for (var round = 0; round < MaxStopRounds && finished.StopReason is null && agent._hooks?.Stop is { Count: > 0 } stopHooks; round++)
			{
				var verdict = await HookRunner.RunAsync(stopHooks, new StopInput(agent._sessionId, agent.Workspace.Root, round > 0), null, null, null, _token).ConfigureAwait(false);
				if (!verdict.Continue || verdict.PermissionDecision != HookPermission.Deny || string.IsNullOrWhiteSpace(verdict.PermissionDecisionReason))
					break;
				var more = await runner.RunAsync(agent._history, "Stop hook feedback:\n" + verdict.PermissionDecisionReason, run).ConfigureAwait(false);
				finished = more with { ModelCalls = finished.ModelCalls + more.ModelCalls };
			}
			// The loop's instructions were only for this run: the history keeps what the user's prompt said. A skill's instructions stay, as in
			// Claude Code, so a follow-up message still has them: a plain skill's are already in the message, a workflow's (sent in the system
			// prompt) are added to it. The transcript and the session show only the user's words (SkillText).
			var tail = _loopText ?? "";
			if (tail.Length > 0 || kept is not null)
				lock (agent._history)
				{
					// The agent loop rebuilds the history from its own copy, so the message is found by its text rather than its position.
					var index = agent._history.FindLastIndex(m => m.Role == ChatRole.User && m.Text == _sent);
					if (index >= 0)
						agent._history[index] = new ChatMessage(ChatRole.User, _sent[..^tail.Length] + kept);
				}
			string text;
			lock (_answer)
				text = _answer.ToString();
			// The plan card closes once its work is over: when every step is ticked, or when a skill's run ends
			// (its steps are only stages of that run). A plan the model left unfinished otherwise stays.
			if (finished.StopReason is null && text.Length > 0 && agent._tasks.Steps is { Count: > 0 } steps && (skillRun is not null || steps.All(s => s.Status == PlanStatus.Done)))
				agent._tasks.Clear();
			FlushText();
			result = Build(text, false, null, finished.StopReason, finished.ModelCalls, finished);
			// The prompt's tokens count for the skill that ran in it (the Stats tab's "7d tokens").
			if (_tokensFor is { } skillName)
				agent.Skills.RecordTokens(skillName, (finished.TotalInputTokens ?? 0) + (finished.TotalOutputTokens ?? 0));
		}
		// A cancelled or failed run still produces a result (with what the model wrote so far), never an exception for the caller.
		catch (OperationCanceledException)
		{
			FlushText();
			result = Build(_answer.ToString(), true, "The query was cancelled.", "Stopped.", 0, null);
		}
		catch (Exception ex)
		{
			FlushText();
			result = Build(_answer.ToString(), true, ex.GetBaseException().Message, null, 0, null);
		}
		// Clean-up after the run: stop watching the task list, forget this run's loop, then save the session and end the stream.
		agent._tasks.Changed -= PublishPlan;
		agent._loop = null;
		// /loop stop while this run was going: the loop is over, whatever the agent scheduled.
		if (_options?.Loop is { } running && agent._stoppedLoops.TryRemove(running.Id, out _))
		{
			agent.Cron.Remove(running.Id);
			running.StoppedByUser = true;
		}
		agent.SaveSession(result, _toolLog.Count == 0 ? null : [.. _toolLog]);
		Channel.Writer.TryWrite(result);
		Channel.Writer.TryComplete();
	}

	/// <summary>
	/// Starts the skill the user named, the way the Skill tool starts one: arguments and variables filled in, its shell commands run (each asked
	/// about like run_shell_command), its allowed-tools granted for this run. A workflow (steps) goes to the system prompt; a plain skill follows the
	/// user's words in the message; a skill with <c>context: fork</c> runs in a helper first and the message carries its report.
	/// </summary>
	/// <returns>The workflow run (or null), the block to add to the message, and the block to keep in the history for a workflow.</returns>
	/// <exception cref="SkillFailedException">A shell command of the skill was refused or failed.</exception>
	private async Task<(SkillRun? Run, string? Tail, string? Kept)> StartSkillAsync(AgentRun run)
	{
		if (_skill is not { } start)
			return (null, null, null);
		var skill = start.Skill;
		var services = _agent._services;
		var prepared = await SkillTool.PrepareAsync(skill, start.Body, start.Arguments, run, services, _token).ConfigureAwait(false);
		_agent.Skills.RecordUse(skill.Name);
		_tokensFor = skill.Name;
		_agent.OnSkillInvoked(skill.Name, prepared);
		SkillTool.Grant(skill, run, services);
		var agent = skill.Context == "fork" && _agent.IsToolEnabled(ToolNames.Agent) ? ToolTable.CreateByName(ToolNames.Agent, run, services) : null;
		run.UserStartedSkills[skill.Name] = agent is null ? prepared : null;
		if (agent is not null)
		{
			var arguments = new Dictionary<string, object?> { ["prompt"] = prepared, ["description"] = $"Skill {skill.Name}", ["subagent_type"] = skill.Agent ?? "general-purpose" };
			if (skill.Model is { Length: > 0 } model && !model.Equals("inherit", StringComparison.OrdinalIgnoreCase))
				arguments["model"] = model;
			var report = await agent.InvokeAsync(new AIFunctionArguments(arguments), _token).ConfigureAwait(false);
			return (null, SkillText.Block(skill.Name, ": it ran in a helper agent, whose report follows. Tell the user the outcome", report as string ?? report?.ToString() ?? ""), null);
		}
		if (skill.Steps is { Count: > 0 } || skill.AdvanceOn is not null)
			return (new SkillRun(skill.Name, prepared, skill.Steps ?? [], skill.AdvanceOn, skill.Tools), null,
				SkillText.Block(skill.Name, ": the workflow the user started", prepared));
		// A plain skill is the task itself: at the end of the message a small model does it; in the system prompt it answered the input as if
		// it were chat ("Hello Marie! I like sports too").
		return (new SkillRun(skill.Name, "", [], null, skill.Tools), SkillText.Block(skill.Name, ". Do this with the text above. Use only the tools you have.", prepared), null);
	}

	/// <summary>
	/// Text the model wrote since the last tool call or model call becomes an AssistantMessage once it is complete.
	/// Returns the text collected so far and empties it, under a lock because tools and helper agents write from other threads.
	/// </summary>
	/// <returns>The text collected since the last flush (possibly empty).</returns>
	private string TakePending()
	{
		lock (_pending)
		{
			var text = _pending.ToString();
			_pending.Clear();
			return text;
		}
	}

	/// <summary>
	/// Same as TakePending, for the reasoning text.
	/// </summary>
	/// <returns>The reasoning text collected since the last flush (possibly empty).</returns>
	private string TakeThinking()
	{
		lock (_thinking)
		{
			var text = _thinking.ToString();
			_thinking.Clear();
			return text;
		}
	}

	/// <summary>
	/// Writes any collected reasoning and text as one AssistantMessage (reasoning first), skipping blank parts. Called before a new model call and at the end.
	/// </summary>
	private void FlushText()
	{
		var thought = TakeThinking();
		var text = TakePending();
		List<ContentBlock> blocks = [];
		if (thought.Trim().Length > 0)
			blocks.Add(new ThinkingBlock(thought.Trim()));
		if (text.Trim().Length > 0)
			blocks.Add(new TextBlock(text));
		if (blocks.Count > 0)
			Channel.Writer.TryWrite(new AssistantMessage(blocks, _model));
	}

	/// <summary>
	/// The one place where the agent's internal events (AgentEvents.cs) become the public message stream. It runs on the
	/// worker's threads, so everything it touches is a lock, a concurrent collection or the channel.
	/// Mapping: ModelCallStarted flushes text; TextDelta and ThinkingDelta collect text (and stream it if partial messages are on); AnswerDiscarded
	/// clears the answer; ToolStarted, ToolProgress and ToolCompleted become tool messages and keep input, timing, denials and the tool log; ToolsOffered and
	/// Compacted become info messages. Finally, a finished helper ticks the next step of a skill that advances on the Agent tool.
	/// </summary>
	/// <param name="e">The internal event from the agent run.</param>
	private void Emit(AgentEvent e)
	{
		switch (e)
		{
			case ModelCallStarted call:
				FlushText();
				Channel.Writer.TryWrite(new ModelCallMessage(call.Turn));
				break;
			case TextDelta delta:
				lock (_answer)
					_answer.Append(delta.Text);
				lock (_pending)
					_pending.Append(delta.Text);
				if (_agent._options.IncludePartialMessages)
					Channel.Writer.TryWrite(new StreamEvent(delta.Text));
				break;
			case ThinkingDelta thought:
				lock (_thinking)
					_thinking.Append(thought.Text);
				if (_agent._options.IncludePartialMessages)
					Channel.Writer.TryWrite(new StreamEvent(thought.Text, IsThinking: true));
				break;
			case AnswerDiscarded:
				lock (_answer)
					_answer.Clear();
				TakePending();
				TakeThinking();
				Channel.Writer.TryWrite(new AnswerResetMessage());
				break;
			case ToolStarted started:
				{
					var input = started.InputJson ?? new JsonObject();
					_inputs[started.CallId] = input;
					_clocks[started.CallId] = (started.ToolName, Stopwatch.StartNew());
					// Loading tools restarts the model call and drops the text, so keep it until we know.
					var findTools = started.ToolName == ToolCatalog.FindToolsName;
					var text = findTools ? "" : TakePending();
					var thought = findTools ? "" : TakeThinking();
					List<ContentBlock> blocks = [];
					if (thought.Trim().Length > 0)
						blocks.Add(new ThinkingBlock(thought.Trim()));
					if (text.Trim().Length > 0)
						blocks.Add(new TextBlock(text));
					blocks.Add(new ToolUseBlock(started.CallId, started.ToolName, input) { Description = started.Summary });
					Channel.Writer.TryWrite(new AssistantMessage(blocks, _model));
					break;
				}
			case ToolProgress progress:
				{
					var (tool, clock) = _clocks.GetValueOrDefault(progress.CallId, ("", Stopwatch.StartNew()));
					Channel.Writer.TryWrite(new ToolProgressMessage(progress.CallId, tool, progress.Message, progress.WaitingForUser, clock.Elapsed.TotalSeconds));
					break;
				}
			case ToolCompleted done:
				{
					Interlocked.Increment(ref _toolCalls);
					if (done.ToolName == ToolNames.Skill && done.Success && _inputs.GetValueOrDefault(done.CallId)?["skill"] is JsonValue started && started.TryGetValue<string>(out var startedName))
						_tokensFor = startedName.TrimStart('/');
					lock (_toolLog)
						_toolLog.Add(new SessionRecord("tool", DateTimeOffset.Now, Text: done.Summary, Name: done.ToolName, Ok: done.Success));
					var declined = done.Error?.StartsWith(InstrumentedTool.DeclinedPrefix, StringComparison.Ordinal) == true;
					if (declined)
						_denials.Enqueue(new PermissionDenial(done.ToolName, done.CallId, _inputs.GetValueOrDefault(done.CallId) ?? new JsonObject()));
					Channel.Writer.TryWrite(new UserMessage([new ToolResultBlock(done.CallId, done.Preview, !done.Success)
					{
						ToolName = done.ToolName,
						Description = done.Summary,
						Error = done.Error,
						Declined = declined,
						ResultLength = done.ResultLength,
						Duration = done.Duration,
					}]));
					break;
				}
			case ToolsOffered offered:
				Channel.Writer.TryWrite(new ToolsMessage(offered.Names, offered.Lazy));
				break;
			case Compacted compacted:
				Channel.Writer.TryWrite(new ContextCompactedMessage(compacted.TokensBefore, compacted.TokensAfter));
				break;
		}
		// A helper finished its stage of a skill: tick it and start the next.
		if (e is HelperFinished { Success: true } && _skill?.Skill.AdvanceOn == ToolNames.Agent)
			_agent.AdvanceSkillStep();
	}

	/// <summary>
	/// The final message of every query: the answer, cost (when Pricing is set), token usage, turns, time and the denied calls.
	/// `text` is the answer, `error` is added to the errors list, `turns` is the number of model calls, and `finished` (null after cancel or failure) supplies
	/// token usage and sources. Cost is computed only when Pricing is set and the model reported input tokens.
	/// </summary>
	/// <param name="text">The answer text.</param>
	/// <param name="isError">True when the run failed or was cancelled.</param>
	/// <param name="error">An error message to list in the result, or null.</param>
	/// <param name="stopReason">Why the run stopped early, or null when it ended normally.</param>
	/// <param name="turns">The number of model calls.</param>
	/// <param name="finished">The runner's result for token usage and sources; null after a cancel or failure.</param>
	/// <returns>The final message of the query.</returns>
	// The skill the prompt's tokens are counted for: the last one started in it.
	string? _tokensFor;

	private ResultMessage Build(string text, bool isError, string? error, string? stopReason, int turns, AgentResult? finished)
	{
		var usage = finished is { LastCallUsage: not null } or { TotalInputTokens: not null }
			? new ResultUsage((int?)finished.TotalInputTokens, (int?)finished.TotalOutputTokens, (int?)finished.LastCallUsage?.InputTokenCount)
			: null;
		double? cost = _agent._options.Pricing is { } price && usage is { InputTokens: not null }
			? (usage.InputTokens.Value * price.InputUsdPerMillionTokens + (usage.OutputTokens ?? 0) * price.OutputUsdPerMillionTokens) / 1_000_000d
			: null;
		return new ResultMessage(AgentClient.SubtypeFor(isError, stopReason), text, isError, _agent._sessionId, turns, _stopwatch.Elapsed, usage, cost, [.. _denials], error is null ? [] : [error])
		{
			StopReason = stopReason,
			ToolCalls = _toolCalls,
			Sources = finished?.Sources ?? [],
		};
	}
}

/// <summary>A skill the user started with <c>/name</c> (or a host named in <see cref="QueryOptions.Skill"/>): the skill, its instructions and the words given with it.</summary>
internal sealed record SkillStart(Skill Skill, string Body, string Arguments);
