using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using BeanCode.Sdk;
using Xunit;

namespace BeanCode.Tests;

/// <summary>
/// Keeps BeanCode in the shape of its architecture diagram (BeanCode/.docs/architecture/BeanCode-architecture.html): BeanCode.Cli, BeanCode.Sdk,
/// BeanCode.Shell and BeanCode.Harness, whose seven projects are the boxes of the diagram, each with the folders the box shows. BeanCode.Sdk is
/// what a host (BeanBot) uses.
/// </summary>
public class ArchitectureTests
{
	static string TestDir([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

	static string BeanCodeDir => Path.GetFullPath(Path.Combine(TestDir(), "..", "BeanCode"));

	static string HarnessDir => Path.Combine(BeanCodeDir, "BeanCode.Harness");

	/// <summary>The boxes inside BeanCode.Harness and the folders each box shows.</summary>
	static readonly Dictionary<string, string[]> Boxes = new()
	{
		["Core"] = ["Agent", "Chat"],
		["Providers"] = ["OpenAI"],
		["Tools"] = ["BuiltIn", "Web", "Pdf", "Plan", "Agents", "Schedule", "Device"],
		["EssentialsAI"] = ["Adapter", "Platforms/AppleIntelligence", "Platforms/GeminiNano", "Platforms/WindowsAI"],
		["Mcp"] = ["Servers", "Status"],
		["VectorMemory"] = ["Store", "Engine", "Notes"],
		["Skills"] = ["Skills", "SkillRun"],
	};

	/// <summary>The project references each box may have (inside BeanCode.Harness).</summary>
	static readonly Dictionary<string, string[]> References = new()
	{
		["Core"] = [],
		["Providers"] = ["Core"],
		["EssentialsAI"] = ["Core"],
		["Mcp"] = ["Core"],
		["VectorMemory"] = ["Core"],
		["Skills"] = ["Core"],
		["Tools"] = ["Core", "VectorMemory", "Skills", "Mcp", "BeanCode.Shell"],
	};

	[Fact]
	public void BeanCode_has_exactly_Cli_Sdk_Shell_and_Harness()
	{
		var folders = Directory.GetDirectories(BeanCodeDir).Select(n => Path.GetFileName(n)!).Where(n => !n.StartsWith('.')).OrderBy(n => n).ToList();
		Assert.Equal(["BeanCode.Cli", "BeanCode.Harness", "BeanCode.Sdk", "BeanCode.Shell"], folders);
	}

	[Fact]
	public void Every_box_is_a_project_with_its_folders()
	{
		foreach (var (box, folders) in Boxes)
		{
			Assert.True(File.Exists(Path.Combine(HarnessDir, box, $"BeanCode.Harness.{box}.csproj")), $"BeanCode.Harness.{box}.csproj is missing");
			foreach (var folder in folders)
				Assert.True(Directory.EnumerateFiles(Path.Combine(HarnessDir, box, folder), "*.*", SearchOption.AllDirectories).Any(f => !f.Contains("/bin/") && !f.Contains("/obj/")),
					$"{box}/{folder} has no files");
		}
		var boxes = Directory.GetDirectories(HarnessDir).Select(n => Path.GetFileName(n)!).Where(n => n is not ("bin" or "obj")).OrderBy(n => n).ToList();
		Assert.Equal(Boxes.Keys.OrderBy(n => n).ToList(), boxes);
		Assert.Empty(Directory.GetFiles(HarnessDir, "*.cs*"));
	}

	[Fact]
	public void Boxes_reference_only_what_the_diagram_allows()
	{
		foreach (var (box, allowed) in References)
		{
			var project = XDocument.Load(Path.Combine(HarnessDir, box, $"BeanCode.Harness.{box}.csproj"));
			var used = project.Descendants("ProjectReference").Select(r => Path.GetFileNameWithoutExtension(r.Attribute("Include")!.Value).Replace("BeanCode.Harness.", "")).ToList();
			var extra = used.Except(allowed).ToList();
			Assert.True(extra.Count == 0, $"BeanCode.Harness.{box} references {string.Join(", ", extra)}");
		}
	}

	[Fact]
	public void Sdk_references_only_the_harness_boxes_it_exposes()
	{
		string[] allowed = ["Core", "Providers", "Tools", "EssentialsAI", "Mcp", "VectorMemory", "Skills"];
		var project = XDocument.Load(Path.Combine(BeanCodeDir, "BeanCode.Sdk", "BeanCode.Sdk.csproj"));
		var used = project.Descendants("ProjectReference")
			.Select(r => Path.GetFileNameWithoutExtension(r.Attribute("Include")!.Value.Replace('\\', '/')).Replace("BeanCode.Harness.", "")).ToList();
		Assert.Equal(allowed.OrderBy(n => n).ToList(), used.OrderBy(n => n).ToList());
	}

	[Fact]
	public void Shell_references_only_Core_and_gives_its_tool_to_Tools()
	{
		var shell = XDocument.Load(Path.Combine(BeanCodeDir, "BeanCode.Shell", "BeanCode.Shell.csproj"));
		Assert.Equal(["BeanCode.Harness.Core"], shell.Descendants("ProjectReference").Select(r => Path.GetFileNameWithoutExtension(r.Attribute("Include")!.Value.Replace('\\', '/'))).ToList());
		Assert.True(File.Exists(Path.Combine(BeanCodeDir, "BeanCode.Shell", "ShellTool.cs")), "the run_shell_command tool lives in BeanCode.Shell");
	}

	/// <summary>A phone cannot run commands: Tools takes BeanCode.Shell into the computer builds only (net10.0, Mac Catalyst), never iOS or Android.</summary>
	[Fact]
	public void Only_the_computer_builds_of_Tools_reference_Shell()
	{
		var tools = XDocument.Load(Path.Combine(HarnessDir, "Tools", "BeanCode.Harness.Tools.csproj"));
		var reference = Assert.Single(tools.Descendants("ProjectReference"), r => r.Attribute("Include")!.Value.Contains("BeanCode.Shell"));
		Assert.Equal("'$(BeanCodeShell)' == 'true'", reference.Parent!.Attribute("Condition")?.Value);
		var flag = Assert.Single(tools.Descendants("BeanCodeShell"));
		var condition = flag.Parent!.Attribute("Condition")!.Value;
		Assert.Contains("== ''", condition);
		Assert.Contains("'maccatalyst'", condition);
		Assert.DoesNotContain("ios'", condition.Replace("maccatalyst", ""));
		Assert.DoesNotContain("android", condition);
		Assert.Contains("net10.0-ios", tools.Descendants("TargetFrameworks").Select(e => e.Value).Aggregate((a, b) => a + b));
		Assert.Contains("net10.0-android", tools.Descendants("TargetFrameworks").Select(e => e.Value).Aggregate((a, b) => a + b));
	}

	[Fact]
	public void Cli_uses_BeanCode_through_the_sdk_only()
	{
		var project = XDocument.Load(Path.Combine(BeanCodeDir, "BeanCode.Cli", "BeanCode.Cli.csproj"));
		var used = project.Descendants("ProjectReference").Select(r => Path.GetFileNameWithoutExtension(r.Attribute("Include")!.Value.Replace('\\', '/'))).ToList();
		Assert.Equal(["BeanCode.Sdk"], used);
	}

	[Fact]
	public void Sdk_public_types_are_in_the_sdk_namespace()
	{
		var outside = typeof(AgentClient).Assembly.GetExportedTypes().Where(t => t.Namespace != "BeanCode.Sdk").Select(t => t.FullName).ToList();
		Assert.True(outside.Count == 0, "Public types of BeanCode.Sdk belong to the namespace BeanCode.Sdk: " + string.Join(", ", outside));
	}

	/// <summary>The SDK the host sees: every public type of the namespace BeanCode.Sdk, in whichever box it lives.</summary>
	[Fact]
	public void Public_surface_matches_the_approved_list()
	{
		var assemblies = new[] { "BeanCode.Sdk", "BeanCode.Harness.Core", "BeanCode.Harness.Providers", "BeanCode.Harness.Tools", "BeanCode.Harness.EssentialsAI",
			"BeanCode.Harness.Mcp", "BeanCode.Harness.VectorMemory", "BeanCode.Harness.Skills" }.Select(Assembly.Load);
		var actual = assemblies.SelectMany(a => a.GetExportedTypes()).Where(t => t.Namespace == "BeanCode.Sdk")
			.Select(t => t.FullName!).OrderBy(n => n, StringComparer.Ordinal).ToList();
		var file = Path.Combine(TestDir(), "PublicApi.approved.txt");

		if (Environment.GetEnvironmentVariable("UPDATE_APPROVED_API") == "1")
		{
			File.WriteAllLines(file, actual);
			return;
		}

		var approved = File.ReadAllLines(file).Where(l => l.Length > 0).ToList();
		var added = actual.Except(approved).ToList();
		var removed = approved.Except(actual).ToList();
		Assert.True(added.Count == 0 && removed.Count == 0,
			$"The public API changed. Added: [{string.Join(", ", added)}]. Removed: [{string.Join(", ", removed)}]. " +
			"If that is intended, run the tests once with UPDATE_APPROVED_API=1 and commit PublicApi.approved.txt.");
	}
}
