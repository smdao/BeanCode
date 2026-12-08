using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Tools;

/// <summary>File tools beyond plain text: regex search, notebooks, images (OCR), PDF page ranges, merge and split.</summary>
internal static partial class ReadTools
{
	public static AIFunction CreateMergePdf(Workspace workspace, IDeviceActions device) => new ToolFunction(
		"merge_pdf",
		"Combine several PDF files from the workspace into one new PDF, in the order given.",
		"""
		{"type":"object","properties":{
		 "paths":{"type":"array","items":{"type":"string"},"description":"PDF files to combine, in order"},
		 "output":{"type":"string","description":"Name of the new PDF, for example merged.pdf"}},
		 "required":["paths","output"]}
		""",
		(args, _) =>
		{
			var paths = args.StringList("paths");
			if (paths.Count < 2)
				return Task.FromResult("Error: give at least two PDF files in 'paths'");
			var inputs = paths.Select(p => workspace.Resolve(p)).ToList();
			foreach (var input in inputs.Where(i => !File.Exists(i)))
				return Task.FromResult($"Error: {workspace.Relative(input)} was not found.");
			var output = OutputPath(workspace, args.Required("output"));
			var pages = device.MergePdfs(inputs, output);
			return Task.FromResult($"Created {workspace.Relative(output)} with {pages} page(s) from {inputs.Count} PDF files.");
		});

	public static AIFunction CreateSplitPdf(Workspace workspace, IDeviceActions device) => new ToolFunction(
		"split_pdf",
		"Copy some pages of a workspace PDF into a new PDF. pages looks like 3, 2-5 or 1,4,7-9.",
		"""
		{"type":"object","properties":{
		 "path":{"type":"string","description":"The PDF to take pages from"},
		 "pages":{"type":"string","description":"Pages to keep, for example 2-5"},
		 "output":{"type":"string","description":"Name of the new PDF, for example part.pdf"}},
		 "required":["path","pages","output"]}
		""",
		(args, _) =>
		{
			var input = workspace.Resolve(args.Required("path"));
			if (!File.Exists(input))
				return Task.FromResult("Error: PDF not found. Use Glob to see available files.");
			var output = OutputPath(workspace, args.Required("output"));
			var count = device.ExtractPdfPages(input).Count;
			var indexes = ParsePages(args.Required("pages"), count);
			device.SplitPdf(input, indexes, output);
			return Task.FromResult($"Created {workspace.Relative(output)} with {indexes.Count} page(s) (pages {string.Join(",", indexes.Select(i => i + 1))} of {count}).");
		});

	static string OutputPath(Workspace workspace, string name)
	{
		var path = name.Trim();
		if (!path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
			path += ".pdf";
		var full = workspace.Resolve(path);
		if (File.Exists(full))
			throw new ToolArgumentException($"{workspace.Relative(full)} already exists; choose another output name");
		Directory.CreateDirectory(Path.GetDirectoryName(full)!);
		return full;
	}

	// ---- import a file from outside the workspace ----

}
