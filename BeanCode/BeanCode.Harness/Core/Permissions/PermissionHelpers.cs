using System.Text.Json;
using System.Text.Json.Nodes;
using BeanCode.Harness.Core.Tools;

namespace BeanCode.Harness.Core.Permissions;

// TODO(port): S-50 injectPermissionRulesIfMissing, persistPermissionOutcome and the url-to-domain extraction of buildPermissionCheckContext — skipped because "always allow" persistence is not ported (plan A-11) and there is no web tool

/// <summary>Shared permission-evaluation helpers (<c>core/permission-helpers.ts</c>).</summary>
public static class PermissionHelpers
{
    /// <summary>
    /// Builds the rule-matching context from the raw parameters of a tool call (<c>buildPermissionCheckContext</c>): <c>command</c>, the working directory
    /// from <c>directory</c>, the file path from <c>file_path</c> (else <c>notebook_path</c>, else <c>path</c>, a relative <c>path</c>/<c>directory</c>
    /// resolved against <paramref name="targetDir"/>) and the literal specifier from <c>skill</c> / <c>subagent_type</c> / <c>server_name</c>.
    /// </summary>
    public static PermissionCheckContext BuildPermissionCheckContext(
        string toolName,
        JsonObject toolParams,
        string targetDir,
        IReadOnlyList<string>? toolAliases = null)
    {
        ArgumentNullException.ThrowIfNull(toolParams);

        // `'command' in toolParams ? String(toolParams['command'])`
        string? command = toolParams.ContainsKey("command") ? JsString(toolParams["command"]) : null;
        var cwd = StringParam(toolParams, "directory") is { } directory ? Resolve(directory, targetDir) : null;

        var filePath = StringParam(toolParams, "file_path");
        filePath ??= StringParam(toolParams, "notebook_path");
        if (filePath is null && StringParam(toolParams, "path") is { } path)
        {
            // LS uses absolute paths; grep/glob may be relative to the target directory
            filePath = Resolve(path, targetDir);
        }

        var specifier = StringParam(toolParams, "skill") ?? StringParam(toolParams, "subagent_type") ?? StringParam(toolParams, "server_name");

        return new PermissionCheckContext
        {
            ToolName = toolName,
            ToolAliases = toolAliases,
            Command = command,
            Cwd = cwd,
            FilePath = filePath,
            Specifier = specifier,
            ToolParams = toolParams,
        };
    }

    /// <summary>
    /// L4: evaluates the permission rules over the intrinsic permission of the tool. The rules are consulted only when the default is not <c>deny</c>
    /// (a deny at L3 is final: no rule and no mode can lift it) <b>and</b> some rule is relevant; a <c>default</c> answer leaves the L3 permission alone.
    /// <c>PmForcedAsk</c> is true when an explicit ask rule decided, so "always allow" must not be offered.
    /// </summary>
    public static async Task<(PermissionDecision FinalPermission, bool PmForcedAsk)> EvaluatePermissionRulesAsync(
        IPermissionManager? pm,
        PermissionDecision defaultPermission,
        PermissionCheckContext pmCtx)
    {
        var finalPermission = defaultPermission;
        var pmForcedAsk = false;
        if (pm is not null && defaultPermission != PermissionDecision.Deny && pm.HasRelevantRules(pmCtx))
        {
            var decision = await pm.EvaluateAsync(pmCtx).ConfigureAwait(false);
            if (decision != PermissionDecision.Default)
            {
                finalPermission = decision;

                // an explicit ask rule outranks any allow rule, so "always allow" cannot help
                if (decision == PermissionDecision.Ask && pm.HasMatchingAskRule(pmCtx))
                {
                    pmForcedAsk = true;
                }
            }
        }

        return (finalPermission, pmForcedAsk);
    }

    private static string? StringParam(JsonObject parameters, string name) =>
        parameters.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    // `path.isAbsolute(p) ? p : path.resolve(targetDir, p)`
    private static string Resolve(string path, string targetDir) =>
        Path.IsPathRooted(path) ? path : Path.GetFullPath(path, string.IsNullOrEmpty(targetDir) ? Directory.GetCurrentDirectory() : targetDir);

    /// <summary>JavaScript's <c>String(value)</c> for a JSON value.</summary>
    private static string JsString(JsonNode? node) => node switch
    {
        null => "null",
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        JsonValue value when value.GetValueKind() == JsonValueKind.True => "true",
        JsonValue value when value.GetValueKind() == JsonValueKind.False => "false",
        JsonValue value => value.ToJsonString(),
        JsonArray array => string.Join(',', array.Select(JsString)),
        _ => "[object Object]",
    };
}
