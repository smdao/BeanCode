using BeanCode.Harness.Core.Agent;
using Microsoft.Extensions.AI;
namespace BeanCode.Sdk;

/// <summary>How tools are allowed to run, with the same meaning as <c>permission_mode</c> in the Claude Agent SDK.</summary>
public enum PermissionMode
{
	/// <summary>Ask for tools that change things (edit a file, schedule a task...), and for any change that follows content read from the web or a file.</summary>
	Default,

	/// <summary>Like <see cref="Default"/>, but changes to workspace files (Write, Edit, PDF tools) run without asking.</summary>
	AcceptEdits,

	/// <summary>The agent may only read and plan. Tools that change things are refused until the user approves the plan with ExitPlanMode.</summary>
	Plan,

	/// <summary>Never ask. Use it only in a place where nothing can be harmed.</summary>
	BypassPermissions,
}
