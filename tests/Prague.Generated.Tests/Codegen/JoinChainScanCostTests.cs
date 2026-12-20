namespace Prague.Generated.Tests.Codegen;

using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using NUnit.Framework;
using Prague.Codegen;

/// <summary>
///   What the named-slot join-chain scan costs per edit, over this project's own sources: the generator's full run, then
///   twenty edits in a file full of joins, timed through the driver's step tracking. Explicit: a measurement, not a check.
/// </summary>
[TestFixture, Explicit]
public class JoinChainScanCostTests {
	[Test]
	public void ChainScanCostPerEdit() {
		var root = Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "../../../"));
		var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
		var trees = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
			.Where(p => !p.Contains("/obj/") && !p.Contains("/bin/"))
			.Select(p => CSharpSyntaxTree.ParseText(File.ReadAllText(p), parseOptions, p))
			.ToList();
		var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
			.Split(Path.PathSeparator)
			.Select(p => MetadataReference.CreateFromFile(p));
		var compilation = CSharpCompilation.Create("Spike", trees, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

		GeneratorDriver driver = CSharpGeneratorDriver.Create([new CacheGenerator().AsSourceGenerator()], parseOptions: parseOptions,
			driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));

		var watch = Stopwatch.StartNew();
		driver = driver.RunGenerators(compilation);
		var full = watch.Elapsed;
		Report("full", driver, full);

		// Typing in a method body of a file with joins: a comment, then a changed literal, ten times each.
		var target = trees.First(t => t.ToString().Contains(".JoinWith", StringComparison.Ordinal));
		var text = target.ToString();
		var at = text.IndexOf(".JoinWith", StringComparison.Ordinal);
		var current = compilation;
		var previous = target;
		var times = new List<TimeSpan>();
		var scans = new List<TimeSpan>();
		for (var i = 0; i < 20; i++) {
			var edited = previous.WithChangedText(previous.GetText().WithChanges(new TextChange(new TextSpan(at, 0), i % 2 == 0 ? $"/*{i}*/" : "")));
			if (i % 2 == 1)
				edited = previous.WithChangedText(SourceText.From(text));
			current = current.ReplaceSyntaxTree(previous, edited);
			previous = edited;
			watch.Restart();
			driver = driver.RunGenerators(current);
			times.Add(watch.Elapsed);
			scans.Add(ScanTime(driver));
		}
		times.Sort();
		scans.Sort();
		TestContext.Out.WriteLine($"edit: median run {times[times.Count / 2].TotalMilliseconds:F1} ms (min {times[0].TotalMilliseconds:F1}), median chain scan {scans[scans.Count / 2].TotalMilliseconds:F2} ms (max {scans[^1].TotalMilliseconds:F2})");
	}

	private static void Report(string label, GeneratorDriver driver, TimeSpan run) {
		var result = driver.GetRunResult().Results[0];
		var sites = result.TrackedSteps.TryGetValue("JoinChains", out var steps) ? steps.Length : 0;
		TestContext.Out.WriteLine($"{label}: run {run.TotalMilliseconds:F0} ms, chain scan {ScanTime(driver).TotalMilliseconds:F1} ms over {sites} join calls, outputs {result.GeneratedSources.Length}");
	}

	private static TimeSpan ScanTime(GeneratorDriver driver) {
		var result = driver.GetRunResult().Results[0];
		var total = TimeSpan.Zero;
		if (result.TrackedSteps.TryGetValue("JoinChains", out var steps))
			foreach (var step in steps)
				total += step.ElapsedTime;
		return total;
	}
}
