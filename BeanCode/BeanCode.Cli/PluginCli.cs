using System.Text.Json;
using System.Text.Json.Nodes;
using BeanCode.Sdk;

namespace BeanCode.Cli;

/// <summary>
/// <c>beancode plugin …</c>: marketplaces and plugins, like <c>claude plugin …</c>. It needs no model and opens no session. The files it writes are
/// BeanCode's own (<c>~/.beancode/plugins</c> and the <c>enabledPlugins</c>/<c>extraKnownMarketplaces</c> of the settings files); a change takes
/// effect in the next session or after <c>/reload-plugins</c>.
/// </summary>
static class PluginCli
{
    static readonly JsonSerializerOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string HelpText() => """
        Usage: beancode plugin <command> [options]

        Marketplaces and plugins, in the format of Claude Code. A change takes effect in the next session, or after /reload-plugins.

        Commands:
          marketplace add <source> [--scope user|project|local] [--sparse <dir>...]
                                    add a marketplace: owner/repo (GitHub), a git URL, an https URL of a marketplace.json, or a folder
          marketplace list          the marketplaces that were added
          marketplace remove <name> [--scope s]
                                    remove a marketplace and uninstall the plugins installed from it (alias: rm)
          marketplace update [name] fetch the newest version of a marketplace, or of all of them
          install <plugin>[@<marketplace>] [--scope user|project|local] [--marketplace <source>] [-y]
                                    install a plugin and turn it on (alias: i). -y answers yes to the question about the
                                    commands it runs (needed when stdin or stdout is not a terminal)
          uninstall <plugin> [--scope s] [--keep-data]
                                    uninstall a plugin from a scope (default user; alias: remove)
          enable <plugin> [--scope s]   turn a plugin on
          disable <plugin> [--scope s]  turn a plugin off; disable -a turns every plugin off
          list [--available]        the installed plugins (with --available, also what the marketplaces list)
          update <plugin> [--scope s]   fetch the newest version of a plugin
          details <plugin|folder>   what a plugin brings, and what BeanCode does not run
          validate <path>           check a plugin.json or marketplace.json (exit 1 on errors; --strict also on warnings)

        Every command takes --json: one machine-readable line on stdout, with the same exit code.
        Files: ~/.beancode/plugins (or $BEANCODE_CONFIG_DIR/plugins), and enabledPlugins in ~/.beancode/settings.json,
        .beancode/settings.json (project) and .beancode/settings.local.json (local).
        """;

    public static async Task<int> RunAsync(IReadOnlyList<string> args, TextReader stdin, TextWriter stdout, TextWriter stderr, CliEnvironment environment, CancellationToken ct)
    {
        var words = new List<string>();
        var flags = new HashSet<string>(StringComparer.Ordinal);
        var values = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        string[] takesValue = ["--scope", "-s", "--marketplace", "--sparse"];
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (takesValue.Contains(arg))
            {
                if (i + 1 >= args.Count)
                    return await UsageAsync(stderr, $"{arg} needs a value").ConfigureAwait(false);
                var key = arg == "-s" ? "--scope" : arg;
                if (!values.TryGetValue(key, out var list))
                    values[key] = list = [];
                list.Add(args[++i]);
                // --sparse takes every word until the next option.
                while (key == "--sparse" && i + 1 < args.Count && !args[i + 1].StartsWith('-'))
                    list.Add(args[++i]);
            }
            else if (arg.StartsWith('-') && arg.Length > 1)
                flags.Add(arg switch { "-y" => "--yes", "-a" => "--all", "-h" => "--help", _ => arg });
            else
                words.Add(arg);
        }
        if (words.Count == 0 || flags.Contains("--help") || words[0] == "help")
        {
            await stdout.WriteLineAsync(HelpText()).ConfigureAwait(false);
            return words.Count == 0 && !flags.Contains("--help") ? CliExitCodes.Usage : CliExitCodes.Completed;
        }
        var unknown = flags.Except(["--json", "--yes", "--all", "--keep-data", "--available", "--strict", "--help"]).ToList();
        if (unknown.Count > 0)
            return await UsageAsync(stderr, $"unknown option {unknown[0]}").ConfigureAwait(false);

        var json = flags.Contains("--json");
        PluginScope? scope = null;
        if (values.TryGetValue("--scope", out var scopes))
        {
            scope = scopes[^1].Trim().ToLowerInvariant() switch
            {
                "user" => PluginScope.User,
                "project" => PluginScope.Project,
                "local" => PluginScope.Local,
                _ => null,
            };
            if (scope is null)
                return await UsageAsync(stderr, $"--scope must be user, project or local (got '{scopes[^1]}')").ConfigureAwait(false);
        }
        var configFolder = environment.ConfigFolder ?? Path.GetDirectoryName(SessionStore.DefaultRoot)!;
        var manager = new PluginManager(Path.Combine(configFolder, "plugins"), environment.SettingsPath ?? BeanCodeSettings.DefaultPath, environment.CurrentDirectory);
        string Arg(int index, string what) => words.Count > index ? words[index] : throw new UsageException($"{words[0]}{(words.Count > 1 && index > 1 ? " " + words[1] : "")} needs {what}");

        try
        {
            switch (words[0])
            {
                case "marketplace" or "marketplaces":
                    return await MarketplaceAsync(words.Count > 1 ? words[1] : "list").ConfigureAwait(false);
                case "install" or "i":
                    return await InstallAsync(Arg(1, "a plugin")).ConfigureAwait(false);
                case "uninstall" or "remove":
                {
                    var id = Arg(1, "a plugin");
                    var gone = manager.Uninstall(id, scope ?? PluginScope.User, flags.Contains("--keep-data"));
                    return await DoneAsync($"Uninstalled {id} (scope: {Name(scope ?? PluginScope.User)}).{(gone ? "" : " It is still installed in another scope.")}",
                        new JsonObject { ["ok"] = true, ["plugin"] = id, ["scope"] = Name(scope ?? PluginScope.User), ["removedEverywhere"] = gone }).ConfigureAwait(false);
                }
                case "enable" or "disable":
                {
                    var on = words[0] == "enable";
                    if (!on && flags.Contains("--all"))
                    {
                        var ids = manager.DisableAll(scope);
                        return await DoneAsync(ids.Count == 0 ? "No plugin to turn off." : $"Turned off {ids.Count} plugin(s): {string.Join(", ", ids)}.",
                            new JsonObject { ["ok"] = true, ["disabled"] = new JsonArray([.. ids.Select(i => (JsonNode)i)]) }).ConfigureAwait(false);
                    }
                    var id = Arg(1, "a plugin");
                    var written = manager.SetEnabled(id, on, scope);
                    return await DoneAsync($"{(on ? "Turned on" : "Turned off")} {id} (scope: {Name(written)}). It applies to the next session, or after /reload-plugins.",
                        new JsonObject { ["ok"] = true, ["plugin"] = id, ["enabled"] = on, ["scope"] = Name(written) }).ConfigureAwait(false);
                }
                case "list":
                    return await ListAsync().ConfigureAwait(false);
                case "update":
                {
                    var id = Arg(1, "a plugin");
                    var updated = await manager.UpdateAsync(id, scope, ct).ConfigureAwait(false);
                    return await DoneAsync(updated is null ? $"{id} is up to date." : $"Updated {id} to {updated.Version}. Start a new session or type /reload-plugins to use it.",
                        new JsonObject { ["ok"] = true, ["plugin"] = id, ["updated"] = updated is not null, ["version"] = updated?.Version }).ConfigureAwait(false);
                }
                case "details":
                    return await DetailsAsync(manager.Details(Arg(1, "a plugin"))).ConfigureAwait(false);
                case "validate":
                    return await ValidateAsync(PluginManager.Validate(Arg(1, "a path"))).ConfigureAwait(false);
                default:
                    return await UsageAsync(stderr, $"unknown plugin command '{words[0]}'; see beancode plugin --help").ConfigureAwait(false);
            }
        }
        catch (UsageException e)
        {
            return await UsageAsync(stderr, e.Message).ConfigureAwait(false);
        }
        catch (Exception e) when (e is PluginException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            if (json)
                await stdout.WriteLineAsync(new JsonObject { ["ok"] = false, ["error"] = e.Message }.ToJsonString(Compact)).ConfigureAwait(false);
            else
                await stderr.WriteLineAsync("error: " + e.Message).ConfigureAwait(false);
            return CliExitCodes.Error;
        }

        async Task<int> DoneAsync(string text, JsonObject result)
        {
            await stdout.WriteLineAsync(json ? result.ToJsonString(Compact) : text).ConfigureAwait(false);
            return CliExitCodes.Completed;
        }

        async Task<int> MarketplaceAsync(string action)
        {
            switch (action)
            {
                case "add":
                {
                    var source = Arg(2, "a source (owner/repo, a URL or a folder)");
                    var added = await manager.AddMarketplaceAsync(source, scope ?? PluginScope.User, values.GetValueOrDefault("--sparse"), ct).ConfigureAwait(false);
                    return await DoneAsync($"Added marketplace {added.Name} ({added.Plugins.Count} plugin(s); declared in {Name(scope ?? PluginScope.User)} settings).",
                        new JsonObject { ["ok"] = true, ["name"] = added.Name, ["source"] = added.Source, ["plugins"] = added.Plugins.Count }).ConfigureAwait(false);
                }
                case "list":
                {
                    var list = manager.ListMarketplaces();
                    if (json)
                        return await DoneAsync("", new JsonObject { ["marketplaces"] = new JsonArray([.. list.Select(m => (JsonNode)MarketplaceJson(m))]) }).ConfigureAwait(false);
                    if (list.Count == 0)
                        return await DoneAsync("No marketplaces. Add one with beancode plugin marketplace add <source>, for example anthropics/claude-plugins-official.", []).ConfigureAwait(false);
                    var text = new System.Text.StringBuilder($"{list.Count} marketplace(s):");
                    foreach (var m in list)
                        text.Append($"\n  {m.Name} — {m.Kind} {m.Source}; {m.Plugins.Count} plugin(s); declared in {(m.DeclaredIn.Count == 0 ? "no settings" : string.Join(", ", m.DeclaredIn.Select(Name)))}; updated {m.LastUpdated}{(m.Error is { } e ? $"\n    error: {e}" : "")}");
                    return await DoneAsync(text.ToString(), []).ConfigureAwait(false);
                }
                case "remove" or "rm":
                {
                    var name = Arg(2, "a marketplace name");
                    var removed = manager.RemoveMarketplace(name, scope);
                    var text = $"Removed marketplace {name}." + (removed.Count == 0 ? ""
                        : $"\nAlso uninstalled {removed.Count} plugin(s) from this marketplace: {string.Join(", ", removed)}.\nTheir data was deleted. To use a plugin again, add the marketplace back and install the plugin again.");
                    return await DoneAsync(text, new JsonObject { ["ok"] = true, ["name"] = name, ["uninstalled"] = new JsonArray([.. removed.Select(r => (JsonNode)r)]) }).ConfigureAwait(false);
                }
                case "update":
                {
                    var results = await manager.UpdateMarketplacesAsync(words.Count > 2 ? words[2] : null, ct).ConfigureAwait(false);
                    var failed = results.Where(r => r.Error is not null).ToList();
                    if (json)
                        await stdout.WriteLineAsync(new JsonObject { ["ok"] = failed.Count == 0, ["marketplaces"] = new JsonArray([.. results.Select(r => (JsonNode)MarketplaceJson(r))]) }.ToJsonString(Compact)).ConfigureAwait(false);
                    else
                        foreach (var r in results)
                            await (r.Error is null ? stdout : stderr).WriteLineAsync(r.Error is null ? $"Updated marketplace {r.Name}." : $"error: {r.Name}: {r.Error}").ConfigureAwait(false);
                    return failed.Count == 0 ? CliExitCodes.Completed : CliExitCodes.Error;
                }
                default:
                    return await UsageAsync(stderr, $"unknown marketplace command '{action}'; use add, list, remove or update").ConfigureAwait(false);
            }
        }

        async Task<int> InstallAsync(string plugin)
        {
            if (values.TryGetValue("--marketplace", out var sources))
            {
                var added = await manager.AddMarketplaceAsync(sources[^1], PluginScope.User, null, ct).ConfigureAwait(false);
                if (!plugin.Contains('@'))
                    plugin += "@" + added.Name;
            }
            var yes = flags.Contains("--yes");
            async Task<bool> ConfirmAsync(IReadOnlyList<PluginRisk> risks, CancellationToken token)
            {
                await stderr.WriteLineAsync($"{plugin} runs these commands on this machine, without asking each time:").ConfigureAwait(false);
                foreach (var risk in risks)
                    await stderr.WriteLineAsync($"  {(risk.Kind == "hook" ? "hook" : "MCP server")} {risk.Name}: {ConsoleText.Sanitize(risk.Command)}").ConfigureAwait(false);
                if (yes)
                    return true;
                if (!environment.StdinIsTerminal || !environment.CanRunInteractive)
                {
                    await stderr.WriteLineAsync("Not installed: pass -y to install it when stdin or stdout is not a terminal.").ConfigureAwait(false);
                    return false;
                }
                await stderr.WriteAsync("Install it? [y/N] ").ConfigureAwait(false);
                await stderr.FlushAsync(token).ConfigureAwait(false);
                var answer = (await stdin.ReadLineAsync(token).ConfigureAwait(false))?.Trim().ToLowerInvariant();
                return answer is "y" or "yes";
            }
            var installed = await manager.InstallAsync(plugin, scope ?? PluginScope.User, ConfirmAsync, ct).ConfigureAwait(false);
            return await DoneAsync($"Installed {installed.Id} {installed.Version} (scope: {Name(installed.Scope)}). It is on from the next session, or after /reload-plugins.",
                new JsonObject { ["ok"] = true, ["plugin"] = installed.Id, ["version"] = installed.Version, ["scope"] = Name(installed.Scope), ["installPath"] = installed.InstallPath }).ConfigureAwait(false);
        }

        async Task<int> ListAsync()
        {
            var list = manager.List();
            if (json)
            {
                var array = new JsonArray([.. list.Select(p => (JsonNode)PluginJson(p))]);
                if (flags.Contains("--available"))
                {
                    var available = new JsonArray();
                    foreach (var m in manager.ListMarketplaces())
                        foreach (var p in m.Plugins)
                            available.Add(new JsonObject { ["pluginId"] = p.Name + "@" + m.Name, ["name"] = p.Name, ["marketplaceName"] = m.Name, ["description"] = p.Description,
                                ["version"] = p.Version, ["source"] = p.SourceKind, ["installable"] = p.Installable });
                    return await DoneAsync("", new JsonObject { ["installed"] = array, ["available"] = available }).ConfigureAwait(false);
                }
                await stdout.WriteLineAsync(array.ToJsonString(Compact)).ConfigureAwait(false);
                return CliExitCodes.Completed;
            }
            var text = new System.Text.StringBuilder();
            if (list.Count == 0)
                text.Append("No plugins installed. Install one with beancode plugin install <plugin>@<marketplace>.");
            else
            {
                text.Append("Installed plugins:");
                foreach (var p in list)
                    text.Append($"\n  {p.Id} {p.Version} — {(p.Enabled ? "on" : "off")}, scope {Name(p.Scope)}\n    {p.InstallPath}");
            }
            if (flags.Contains("--available"))
                foreach (var m in manager.ListMarketplaces())
                {
                    text.Append($"\n\nIn {m.Name}:");
                    foreach (var p in m.Plugins)
                        text.Append($"\n  {p.Name}@{m.Name}{(p.Version is { } v ? " " + v : "")}{(p.Installable ? "" : $" (source \"{p.SourceKind}\": cannot be installed by BeanCode)")}{(p.Description is { } d ? " — " + d : "")}");
                }
            return await DoneAsync(text.ToString(), []).ConfigureAwait(false);
        }

        async Task<int> DetailsAsync(PluginDetails details)
        {
            if (json)
                return await DoneAsync("", new JsonObject
                {
                    ["id"] = details.Id, ["name"] = details.Name, ["version"] = details.Version, ["path"] = details.Path,
                    ["skills"] = Array(details.Skills), ["agents"] = Array(details.Agents), ["hooks"] = Array(details.Hooks), ["mcpServers"] = Array(details.McpServers),
                    ["ignored"] = Array(details.Ignored), ["warnings"] = Array(details.Warnings),
                }).ConfigureAwait(false);
            var text = new System.Text.StringBuilder(details.Name + (details.Version is { } version ? " " + version : ""));
            if (details.Description is { } description)
                text.Append($"\n  Description: {description}");
            text.Append($"\n  Source: {(details.Id.Length > 0 ? details.Id : details.Path)}\n  Folder: {details.Path}\n\nWhat it brings");
            void Part(string title, IReadOnlyList<string> items)
            {
                text.Append($"\n  {title} ({items.Count}){(items.Count == 0 ? "" : "  " + string.Join(", ", items.Take(20)))}");
            }
            Part("Skills", details.Skills);
            Part("Agents", details.Agents);
            Part("Hooks", details.Hooks);
            Part("MCP servers", details.McpServers);
            if (details.Ignored.Count > 0)
                text.Append("\n\nNot run by BeanCode\n  ").Append(string.Join("\n  ", details.Ignored));
            if (details.Warnings.Count > 0)
                text.Append("\n\nProblems\n  ").Append(string.Join("\n  ", details.Warnings));
            return await DoneAsync(text.ToString(), []).ConfigureAwait(false);
        }

        async Task<int> ValidateAsync(PluginValidation result)
        {
            var failed = !result.Ok || flags.Contains("--strict") && result.Warnings.Count > 0;
            if (json)
                await stdout.WriteLineAsync(new JsonObject { ["ok"] = !failed, ["path"] = result.Path, ["kind"] = result.Kind, ["errors"] = Array(result.Errors), ["warnings"] = Array(result.Warnings) }.ToJsonString(Compact)).ConfigureAwait(false);
            else
            {
                await stdout.WriteLineAsync($"Validating {result.Kind}: {result.Path}").ConfigureAwait(false);
                foreach (var error in result.Errors)
                    await stdout.WriteLineAsync("  ✘ " + error).ConfigureAwait(false);
                foreach (var warning in result.Warnings)
                    await stdout.WriteLineAsync("  ❯ " + warning).ConfigureAwait(false);
                await stdout.WriteLineAsync(failed ? "✘ Validation failed" : result.Warnings.Count > 0 ? "✔ Validation passed with warnings" : "✔ Validation passed").ConfigureAwait(false);
            }
            return failed ? CliExitCodes.Error : CliExitCodes.Completed;
        }
    }

    static JsonArray Array(IEnumerable<string> items) => new([.. items.Select(i => (JsonNode)i)]);

    static string Name(PluginScope scope) => scope.ToString().ToLowerInvariant();

    static JsonObject MarketplaceJson(MarketplaceInfo m) => new()
    {
        ["name"] = m.Name,
        ["source"] = m.Kind,
        ["location"] = m.Source,
        ["installLocation"] = m.InstallLocation,
        ["lastUpdated"] = m.LastUpdated,
        ["declaredIn"] = Array(m.DeclaredIn.Select(Name)),
        ["plugins"] = m.Plugins.Count,
        ["error"] = m.Error,
    };

    static JsonObject PluginJson(InstalledPluginInfo p)
    {
        var o = new JsonObject
        {
            ["id"] = p.Id,
            ["version"] = p.Version,
            ["scope"] = Name(p.Scope),
            ["enabled"] = p.Enabled,
            ["installPath"] = p.InstallPath,
            ["installedAt"] = p.InstalledAt,
            ["lastUpdated"] = p.LastUpdated,
        };
        if (p.ProjectPath is { } project)
            o["projectPath"] = project;
        if (p.GitCommitSha is { } sha)
            o["gitCommitSha"] = sha;
        if (p.McpServers.Count > 0)
            o["mcpServers"] = Array(p.McpServers);
        return o;
    }

    static async Task<int> UsageAsync(TextWriter stderr, string message)
    {
        await stderr.WriteLineAsync("error: " + message).ConfigureAwait(false);
        await stderr.WriteLineAsync("Run beancode plugin --help for usage.").ConfigureAwait(false);
        return CliExitCodes.Usage;
    }

    sealed class UsageException(string message) : Exception(message);
}
