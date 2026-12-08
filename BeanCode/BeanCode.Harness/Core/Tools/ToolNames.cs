namespace BeanCode.Harness.Core.Tools;

/// <summary>
/// Tool name constants (<c>tools/tool-names.ts:19-100</c>). Values are the upstream wire names.
/// The omni media-policy names are not ported (omni is a spec non-goal).
/// </summary>
public static class ToolNames
{
    public const string EXEC = "exec";
    public const string EDIT = "edit";
    public const string WRITE_FILE = "write_file";
    public const string READ_FILE = "read_file";
    public const string ZOOM_IMAGE = "zoom_image";
    public const string GREP = "grep_search";
    public const string GLOB = "glob";
    public const string SHELL = "run_shell_command";
    public const string TODO_WRITE = "todo_write";
    public const string MEMORY = "save_memory";
    public const string MANAGE_MEMORY = "manage_memory";
    public const string SEARCH_MEMORY = "search_memory";
    public const string AGENT = "agent";
    public const string SKILL = "skill";
    public const string EXIT_PLAN_MODE = "exit_plan_mode";
    public const string ENTER_PLAN_MODE = "enter_plan_mode";
    public const string WEB_FETCH = "web_fetch";
    public const string WEB_SEARCH = "web_search";
    public const string IMAGE_GEN = "image_gen";
    public const string LS = "list_directory";
    public const string LSP = "lsp";
    public const string ASK_USER_QUESTION = "ask_user_question";
    public const string CRON_CREATE = "cron_create";
    public const string CRON_LIST = "cron_list";
    public const string CRON_DELETE = "cron_delete";
    public const string AUTOFIX_PR = "autofix_pr";
    public const string LOOP_WAKEUP = "loop_wakeup";
    public const string CREATE_SUB_SESSION = "create_sub_session";
    public const string LIST_AGENTS = "list_agents";
    public const string TASK_STOP = "task_stop";
    public const string TASK_CREATE = "task_create";
    public const string TASK_UPDATE = "task_update";
    public const string TASK_LIST = "task_list";
    public const string TEAM_CREATE = "team_create";
    public const string TEAM_DELETE = "team_delete";
    public const string TEAM_PLAN_APPROVAL = "team_plan_approval";
    public const string REQUEST_SHUTDOWN = "request_shutdown";
    public const string SEND_MESSAGE = "send_message";
    public const string STRUCTURED_OUTPUT = "structured_output";
    public const string MONITOR = "monitor";
    public const string NOTEBOOK_EDIT = "notebook_edit";
    public const string TOOL_CALL = "tool_call";
    public const string TOOL_SEARCH = "tool_search";
    public const string READ_MCP_RESOURCE = "read_mcp_resource";
    public const string ADVISOR = "advisor";
    public const string ENTER_WORKTREE = "enter_worktree";
    public const string EXIT_WORKTREE = "exit_worktree";
    public const string WORKFLOW = "workflow";
    public const string ARTIFACT = "artifact";
    public const string RECORD_ARTIFACT = "record_artifact";
    public const string RECORD_SOURCE = "record_source";
    public const string REPORT_FINDINGS = "report_findings";
    public const string GET_GOAL = "get_goal";
    public const string UPDATE_GOAL = "update_goal";
    public const string PROPOSE_GOAL = "propose_goal";
    public const string DISPLAY_IMAGE = "display_image";

    /// <summary>
    /// Legacy tool names mapped to their current name (<c>ToolNamesMigration</c>). Kept for backward
    /// compatibility with old configurations and transcripts.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Migration { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["search_file_content"] = GREP,
        ["replace"] = EDIT,
        ["task"] = AGENT,
    };

    /// <summary>
    /// Resolves a tool name through the legacy-alias migration map to its canonical form
    /// (<c>canonicalToolName</c>). The single alias-resolution site.
    /// </summary>
    public static string CanonicalToolName(string toolName) =>
        Migration.TryGetValue(toolName, out var canonical) ? canonical : toolName;
}
