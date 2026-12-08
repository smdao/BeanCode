using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.Core.Tools;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using BeanCode.Harness.Providers.OpenAI;
using BeanCode.Harness.EssentialsAI;
using Microsoft.Extensions.AI;

namespace BeanCode.Sdk;

/// <summary>
/// Everything an <see cref="AgentClient"/> needs: the model, a folder to work in and what the agent may do. The names follow
/// <c>ClaudeAgentOptions</c> of the Claude Agent SDK.
/// </summary>
public sealed class AgentClientOptions
{
	/// <summary>
	/// The model: any Microsoft.Extensions.AI chat client (OpenAI, Azure, Ollama, Anthropic...), or <see cref="AgentModels.OpenAICompatible"/>.
	/// Leave null to use the on-device Apple Intelligence model, which needs no key, server or other package
	/// (Apple builds of the SDK only). With Apple Intelligence, <see cref="Runtime"/> and <see cref="LazyToolLoading"/>
	/// default to the settings its 4K-token window needs.
	/// </summary>
	public IChatClient? ChatClient { get; init; }

	/// <summary>
	/// The model as an <see cref="IAgentModel"/>: Apple Intelligence, a BitNet build or an OpenAI-compatible server, each with the limits
	/// and tool loading that suit it (see <see cref="AgentModels"/>). Ignored when <see cref="ChatClient"/> is set.
	/// <see cref="Runtime"/> and <see cref="LazyToolLoading"/> still win over the model's own defaults.
	/// </summary>
	public IAgentModel? Model { get; init; }

	/// <summary>
	/// Makes the chat client for a model name, for a helper agent that asks for another model (the <c>model</c> of the Agent tool or of an agent file). Return null or throw
	/// <see cref="ArgumentException"/> for a name that is not known: the helper is then not started and the model is told. Without it, a helper can only use the conversation's model.
	/// A client that is <see cref="IDisposable"/> is disposed when the helper is done.
	/// </summary>
	public Func<string, IChatClient?>? ModelResolver { get; init; }

	/// <summary>
	/// Chat with the cloud model chosen with <see cref="AgentClient.Models"/> (<see cref="ChooseModel"/>), moving on its own to another model
	/// of the same kind when its free quota runs out (see <see cref="ModelHub"/>). Ignored when <see cref="ChatClient"/> or <see cref="Model"/> is set.
	/// </summary>
	public bool UseCloudModels { get; init; }

	/// <summary>
	/// The cloud models (providers, the model in use, quota) to use. Null makes one in the data folder that knows no API keys; a host that
	/// keeps keys passes its own hub, made with a key callback. Read only when the client is created: <see cref="AgentClient.Configure"/> keeps the first one.
	/// </summary>
	public ModelHub? Models { get; init; }

	/// <summary>The folder the file tools work in (<c>cwd</c>). Created if missing. Defaults to ./.crewdaemon/workspace.</summary>
	public string? WorkspacePath { get; init; }

	/// <summary>Where notes, schedules and other agent state are kept. Defaults to ./.crewdaemon.</summary>
	public string? DataPath { get; init; }

	/// <summary>Folders outside the workspace the file tools may also use (<c>add_dirs</c>). Read each time a tool runs.</summary>
	public Func<IReadOnlyList<string>>? ExtraFolders { get; init; }

	/// <summary>Web search engine for WebSearch. Defaults to DuckDuckGo, which needs no key.</summary>
	public ISearchProvider? SearchProvider { get; init; }

	/// <summary>Screen, share sheet, notifications, PDF and OCR support. Leave null for a program with no screen.</summary>
	public IDeviceActions? Device { get; init; }

	/// <summary>
	/// Turns notes into vectors, so the notes saved with remember are also found by meaning (see <see cref="ITextEmbedder"/>). Null (default):
	/// notes are found by their words only. It is read each time the notes are used, so <see cref="AgentClient.Configure"/> can supply one that became ready later.
	/// </summary>
	public ITextEmbedder? Embedder { get; init; }

	/// <summary>
	/// The built-in tools that exist (<c>tools</c>): names such as "Read", "Glob", "WebSearch", or ending in * . Null (default) is all of them.
	/// To add tools of your own, put them in an in-process MCP server: <see cref="McpSdkServer"/> in <see cref="McpServers"/>.
	/// </summary>
	public IReadOnlyCollection<string>? Tools { get; init; }

	/// <summary>
	/// Tools that run without asking the user (<c>allowed_tools</c>). They are still available to the model; this only skips
	/// the permission check. Built-in names ("Edit"), an MCP tool ("mcp__files__list"), a whole server ("mcp__files") or "mcp__files__*".
	/// </summary>
	public IReadOnlyCollection<string>? AllowedTools { get; init; }

	/// <summary>Tools the agent must not use (<c>disallowed_tools</c>), built-in or MCP. Same names as <see cref="AllowedTools"/>.</summary>
	public IReadOnlyCollection<string> DisallowedTools { get; init; } = [];

	/// <summary>How tools are allowed to run (<c>permission_mode</c>). Can also be changed on the client between queries.</summary>
	public PermissionMode PermissionMode { get; set; } = PermissionMode.Default;

	/// <summary>
	/// Start with one tool, find_tools, and let the model load the others it needs. Saves context for models with a
	/// small window. Null (default): on for Apple Intelligence, off for other models, which can take every tool at once.
	/// </summary>
	public bool? LazyToolLoading { get; set; }

	/// <summary>Called when the agent asks the user a question (AskUserQuestion). Return null to decline. Default: declines.</summary>
	public Func<string, IReadOnlyList<string>?, CancellationToken, Task<string?>>? OnAskUser { get; init; }

	/// <summary>
	/// Called before a tool that needs approval runs (<c>can_use_tool</c>): the tool's name, its arguments and a context.
	/// Return <see cref="PermissionResultAllow"/> (optionally with changed arguments) or <see cref="PermissionResultDeny"/>.
	/// Default: denies.
	/// </summary>
	public CanUseToolCallback? CanUseTool { get; init; }

	/// <summary>
	/// MCP servers whose tools the agent can use (<c>mcp_servers</c>), by name: <see cref="McpHttpServer"/> or an
	/// in-process <see cref="McpSdkServer"/> holding your own tools. Connected at the first query. Tools appear as mcp__SERVER__TOOL and,
	/// like every tool that changes things, ask for approval unless the mode or <see cref="AllowedTools"/> says otherwise.
	/// </summary>
	public IReadOnlyDictionary<string, McpServerConfig>? McpServers { get; init; }

	/// <summary>Code that runs before and after each tool and when a prompt is sent (<c>hooks</c>, see <see cref="AgentHooks"/>).</summary>
	public AgentHooks? Hooks { get; init; }

	/// <summary>Helper agents you define, by name (<c>agents</c>). The model starts one with the Agent tool.</summary>
	public IReadOnlyDictionary<string, AgentDefinition>? Agents { get; init; }

	/// <summary>Text added to the end of the system prompt: a persona, house rules or facts about your project.</summary>
	public string? AppendSystemPrompt { get; init; }

	/// <summary>
	/// The BEANCODE.md instruction files to read, and auto-memory (see <see cref="InstructionFilesOptions"/>). Null: none. They are read when the client
	/// is created and again when it starts over (<see cref="AgentClient.Reset"/>), and shown after <see cref="AppendSystemPrompt"/>.
	/// </summary>
	public InstructionFilesOptions? InstructionFiles { get; init; }

	/// <summary>
	/// Where skills are read from (see <see cref="SkillSourcesOptions"/>): the person's folder, the project's <c>.beancode/skills</c> (only for a folder
	/// the person trusts) and the workspace's older <c>skills</c> folder. Null: the built-in skills and the workspace's <c>skills</c> folder, as before.
	/// </summary>
	public SkillSourcesOptions? SkillSources { get; init; }

	/// <summary>
	/// Plugins (see <see cref="PluginOptions"/>): the installed ones that are on, and folders for this session only. Their skills, agents, command hooks
	/// and MCP servers join the session's. Null: no plugins.
	/// </summary>
	public PluginOptions? Plugins { get; init; }

	/// <summary>
	/// The folder of <c>memory.db</c>, the notes of the remember and recall tools; null: <see cref="DataPath"/>. A host that keeps a project's
	/// notes between runs while its other data is temporary (the command line's auto-memory) points it at a folder of its own.
	/// </summary>
	public string? MemoryFolder { get; init; }

	/// <summary>Also send the answer in pieces as <see cref="StreamEvent"/>s while it is written (<c>include_partial_messages</c>). Off by default.</summary>
	public bool IncludePartialMessages { get; init; }

	/// <summary>Price of the model, to fill <see cref="ResultMessage.TotalCostUsd"/>.</summary>
	public ModelPricing? Pricing { get; init; }

	/// <summary>Where conversations are kept. When set, the client saves the conversation after every query under its <see cref="AgentClient.SessionId"/>.</summary>
	public SessionStore? SessionStore { get; init; }

	/// <summary>
	/// Save conversations when <see cref="SessionStore"/> is null: the client then uses <c>SessionStore.ForProject(workspace)</c>, which is
	/// <c>~/.beancode/projects/&lt;workspace&gt;/</c>. Set false for a client that must write no session files (<c>--no-session-persistence</c>).
	/// </summary>
	public bool PersistSessions { get; init; } = true;

	/// <summary>
	/// Commands that only this host can run, because they need its screens or settings (<c>/model</c>, <c>/doctor</c>). They are
	/// listed with the SDK's own in /help and in <see cref="SystemInitMessage.SlashCommands"/>.
	/// </summary>
	public IReadOnlyList<SlashCommand>? Commands { get; init; }

	/// <summary>The id of a saved conversation in <see cref="SessionStore"/> to continue (<c>resume</c>).</summary>
	public string? Resume { get; init; }

	/// <summary>With <see cref="Resume"/>: continue the saved conversation under a new session id, leaving the saved one as it is (<c>fork_session</c>).</summary>
	public bool ForkSession { get; init; }

	/// <summary>
	/// Offer run_shell_command (BeanCode.Shell): the model may run commands in the workspace folder, each asked for like any tool that changes
	/// things. For a program on a computer, such as BeanCode.Cli; a phone cannot run commands. Off by default.
	/// </summary>
	public bool ShellCommands { get; init; }

	/// <summary>
	/// Runs the commands of run_shell_command. Used only when <see cref="ShellCommands"/> is true; null uses BeanCode.Shell's own process executor.
	/// A host that must not start processes itself (an app with its own process runner) passes its executor here.
	/// </summary>
	public IShellExecutor? ShellExecutor { get; init; }

	/// <summary>
	/// Send the pictures a tool result carries (<see cref="ToolResultWithImages"/>, for example a screenshot of a browser tool) to the model, as a user message after the tool results. On by default;
	/// a host whose model takes no images turns it off, and the model then gets the text of the results only.
	/// </summary>
	public bool ToolImages { get; init; } = true;

	/// <summary>
	/// How many estimated tokens of the pictures tools returned (<see cref="ToolResultWithImages"/>) stay as pictures in the conversation the model is sent. The newest picture always stays; once the newest ones take
	/// more than this, each older picture is sent as a line of text that says what it showed, such as <c>[earlier screenshot of Notes]</c>, and does not come back as a picture. A picture counts as
	/// <see cref="ToolImage.EstimatedTokens"/> or 1,500 tokens when its tool gave none. The pictures the user attached to a message are not counted. Default 6,000.
	/// </summary>
	public int ToolImageTokenBudget { get; init; } = 6_000;

	/// <summary>Limits and context settings of the agent loop. Null (default): <see cref="AgentOptions.ForAppleIntelligence"/> for Apple Intelligence, otherwise <see cref="AgentOptions.ForOpenAICompatible"/>.</summary>
	public AgentOptions? Runtime { get; init; }

	/// <summary>
	/// A set of tool names the user chose "always allow" for, shared by several clients (a parent session and its linked sessions, never another group): an answer given in one is
	/// not asked again in the others. Null (default): the client keeps its own set. It is safe for many threads to write.
	/// </summary>
	public System.Collections.Concurrent.ConcurrentDictionary<string, byte>? SharedAlwaysAllowed { get; init; }

	/// <summary>A short name for this client's session, for logs and approval prompts (a linked session's name). Null for none.</summary>
	public string? SessionName { get; init; }

	/// <summary>Set by <see cref="SessionManager"/> for a linked session: its restrictions and its view of the group. Null for every other client.</summary>
	internal LinkedChild? Child { get; init; }

	/// <summary>The options of a linked session: the same model, folders and callbacks as this client, with the changes the manager makes.</summary>
	internal AgentClientOptions CopyForChild(LinkedChild child, CanUseToolCallback? canUseTool, Func<string, IReadOnlyList<string>?, CancellationToken, Task<string?>>? onAskUser,
		System.Collections.Concurrent.ConcurrentDictionary<string, byte> alwaysAllowed, string name, PermissionMode mode, bool? lazy, string dataPath, string workspacePath, bool allowEdits, IReadOnlyCollection<string>? tools) => new()
	{
		ChatClient = ChatClient,
		Model = Model,
		ModelResolver = ModelResolver,
		UseCloudModels = UseCloudModels,
		Models = Models,
		WorkspacePath = workspacePath,
		DataPath = dataPath,
		ExtraFolders = ExtraFolders,
		SearchProvider = SearchProvider,
		Device = Device,
		Embedder = Embedder,
		Tools = tools,
		AllowedTools = AllowedTools,
		DisallowedTools = DisallowedTools,
		PermissionMode = mode,
		LazyToolLoading = lazy,
		OnAskUser = onAskUser,
		CanUseTool = canUseTool,
		// A server that is switched on in a linked session means a connection per session, and its tools may write: only an editing session gets them.
		McpServers = allowEdits ? McpServers : null,
		// Plugins bring MCP servers and command hooks too: only an editing session gets them.
		Plugins = allowEdits ? Plugins : null,
		Hooks = Hooks,
		Agents = Agents,
		AppendSystemPrompt = AppendSystemPrompt,
		InstructionFiles = InstructionFiles,
		MemoryFolder = MemoryFolder,
		IncludePartialMessages = false,
		Pricing = Pricing,
		SessionStore = SessionStore,
		PersistSessions = PersistSessions,
		Commands = null,
		ShellCommands = ShellCommands,
		ShellExecutor = ShellExecutor,
		ToolImages = ToolImages,
		ToolImageTokenBudget = ToolImageTokenBudget,
		Runtime = Runtime,
		SharedAlwaysAllowed = alwaysAllowed,
		SessionName = name,
		Child = child,
	};
}
