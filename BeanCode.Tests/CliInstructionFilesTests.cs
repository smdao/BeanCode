using BeanCode.Cli;
using BeanCode.Cli.Tui;
using Microsoft.Extensions.AI;
using Xunit;

namespace BeanCode.Tests;

/// <summary>REQ-001 through the command line: trust decides which BEANCODE.md files a print run reads (TRUST-*), /memory as text (MEM-4), auto-memory (AUTO-*), and the trust store's format.</summary>
public class CliInstructionFilesTests : IDisposable
{
	readonly string _root = Path.Combine(Path.GetTempPath(), "beancode-cli-instr-" + Guid.NewGuid().ToString("N"));
	readonly string _workspace;
	readonly string _config;

	public CliInstructionFilesTests()
	{
		_workspace = Path.Combine(_root, "ws");
		_config = Path.Combine(_root, "config");
		Directory.CreateDirectory(_workspace);
		Directory.CreateDirectory(_config);
		File.WriteAllText(Path.Combine(_workspace, "BEANCODE.md"), "Project rule P.");
		File.WriteAllText(Path.Combine(_config, "BEANCODE.md"), "User rule U.");
	}

	public void Dispose() => Directory.Delete(_root, true);

	string TrustFile => Path.Combine(_config, "trusted-folders.json");

	async Task<(int Code, string Out, string Err, List<string?> Prompts, List<IReadOnlyList<string>> Tools)> RunAsync(Dictionary<string, string>? env = null, params string[] args)
	{
		var prompts = new List<string?>();
		var tools = new List<IReadOnlyList<string>>();
		var chat = new ScriptedModelChat(options =>
		{
			lock (prompts)
			{
				prompts.Add(options?.Instructions);
				tools.Add([.. options?.Tools?.Select(t => t.Name) ?? []]);
			}
			return [new TextContent("ok")];
		});
		var stdout = new StringWriter();
		var stderr = new StringWriter();
		var environment = new CliEnvironment
		{
			GetEnvironmentVariable = name => env is not null && env.TryGetValue(name, out var v) ? v : null,
			CurrentDirectory = _workspace,
			SessionsRoot = Path.Combine(_config, "projects"),
			SettingsPath = Path.Combine(_config, "settings.json"),
			ConfigFolder = _config,
			TrustStorePath = TrustFile,
			StdinIsTerminal = false,
			ChatClient = () => chat,
		};
		var code = await CliApp.RunAsync(["--model", "test-model", "--no-shell", "--print", .. args], new StringReader(""), stdout, stderr, CancellationToken.None, environment);
		return (code, stdout.ToString(), stderr.ToString(), prompts, tools);
	}

	[Fact]
	public async Task An_untrusted_folder_gives_only_the_users_own_file_unless_load_context_files_is_passed()
	{
		var untrusted = await RunAsync(null, "hi");
		Assert.Equal(0, untrusted.Code);
		Assert.Contains("User rule U.", untrusted.Prompts[0]);
		Assert.DoesNotContain("Project rule P.", untrusted.Prompts[0]);
		Assert.DoesNotContain("remember", untrusted.Tools[0]);

		var forced = await RunAsync(null, "--load-context-files", "hi");
		Assert.Contains("Project rule P.", forced.Prompts[0]);
		// The flag reads the files; it does not turn on auto-memory in a folder nobody trusted.
		Assert.DoesNotContain("remember", forced.Tools[0]);
	}

	[Fact]
	public async Task A_folder_trusted_before_gives_the_project_files_and_auto_memory_with_remember_and_recall()
	{
		new TrustStore(TrustFile).Trust(_workspace);

		var run = await RunAsync(null, "hi");

		Assert.Contains("Project rule P.", run.Prompts[0]);
		Assert.Contains("User rule U.", run.Prompts[0]);
		Assert.Contains("remember", run.Tools[0]);
		Assert.Contains("recall", run.Tools[0]);
	}

	[Fact]
	public async Task The_switches_turn_off_the_files_and_auto_memory()
	{
		new TrustStore(TrustFile).Trust(_workspace);

		var noFiles = await RunAsync(new() { ["BEANCODE_DISABLE_BEANCODE_MDS"] = "1" }, "hi");
		var noMemory = await RunAsync(new() { ["BEANCODE_DISABLE_AUTO_MEMORY"] = "1" }, "hi");
		File.WriteAllText(Path.Combine(_config, "settings.json"), """{ "autoMemoryEnabled": false, "beancodeMdExcludes": ["**/ws/BEANCODE.md"] }""");
		var settings = await RunAsync(null, "hi");

		Assert.DoesNotContain("Project rule P.", noFiles.Prompts[0]);
		Assert.DoesNotContain("User rule U.", noFiles.Prompts[0]);
		Assert.Contains("Project rule P.", noMemory.Prompts[0]);
		Assert.DoesNotContain("remember", noMemory.Tools[0]);
		Assert.DoesNotContain("remember", settings.Tools[0]);
		Assert.DoesNotContain("Project rule P.", settings.Prompts[0]);
		Assert.Contains("User rule U.", settings.Prompts[0]);
	}

	[Fact]
	public async Task Memory_lists_the_files_with_Claude_Codes_labels_without_calling_the_model()
	{
		new TrustStore(TrustFile).Trust(_workspace);

		var run = await RunAsync(null, "/memory");

		Assert.Empty(run.Prompts);
		Assert.True(run.Out.Contains("User instructions — Saved in " + Path.Combine(_config, "BEANCODE.md")), run.Out + "|" + run.Err);
		Assert.Contains("User instructions — Saved in " + Path.Combine(_config, "BEANCODE.md"), run.Out);
		Assert.Contains("Project instructions — Checked in at ./BEANCODE.md", run.Out);
		Assert.Contains("Auto-memory: on · 0 notes saved with remember (memory.db)", run.Out);
	}

	[Fact]
	public async Task A_large_file_is_still_read_and_the_warning_goes_to_stderr()
	{
		new TrustStore(TrustFile).Trust(_workspace);
		File.WriteAllText(Path.Combine(_workspace, "BEANCODE.md"), "Big. " + new string('x', 41_000));

		var run = await RunAsync(null, "hi");

		Assert.Contains("warning: Large " + Path.Combine(_workspace, "BEANCODE.md") + " will impact performance (41,005 chars > 40,000)", run.Err);
		Assert.Contains("Big. xxx", run.Prompts[0]);
	}

	[Fact]
	public void Trust_from_a_folder_above_stops_at_the_git_repository_and_old_files_still_read()
	{
		var repo = Path.Combine(_root, "work", "repo");
		var plain = Path.Combine(_root, "work", "plain", "deep");
		Directory.CreateDirectory(Path.Combine(repo, ".git"));
		Directory.CreateDirectory(Path.Combine(repo, "src"));
		Directory.CreateDirectory(plain);
		File.WriteAllText(TrustFile, $$"""{ "trustedFolders": ["{{Path.Combine(_root, "work").Replace("\\", "\\\\")}}"] }""");
		var store = new TrustStore(TrustFile);

		Assert.True(store.IsTrusted(plain));
		Assert.False(store.IsTrusted(repo));
		Assert.False(store.IsTrusted(Path.Combine(repo, "src")));
		store.Trust(repo);
		Assert.True(store.IsTrusted(Path.Combine(repo, "src")));

		Assert.False(store.ExternalImportsAsked(repo));
		store.AnswerExternalImports(repo, approved: true);
		Assert.True(store.ExternalImportsApproved(repo));
		Assert.True(store.ExternalImportsAsked(repo));
		Assert.True(new TrustStore(TrustFile).IsTrusted(plain));
	}
}
