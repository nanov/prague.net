namespace Prague.Generated.Tests.Codegen;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using Prague.Codegen;

/// <summary>
///   CACHE058: a clock read written in a prepared chain can be read once, when the query is built — on the chain, in
///   a range bound, inside an <c>Or</c> / <c>If</c> branch, inside a join's filter callback (once when a frozen query
///   fuses the join). What runs per execution or per row (an argument selector, a <c>Where</c> predicate, a row's own
///   method), what is not prepared (an eager query, another library's <c>WithX</c>, another type's <c>Prepare</c>) and
///   a bound value that is not a clock stay quiet. Covered with the cache generated in the same project (every
///   generated type unbound) and referenced from another assembly (every type bound).
/// </summary>
[TestFixture]
public class PreparedClockReadDiagnosticsTests {
	private const string Model = """
		namespace Sample;
		using System;
		using Prague.Core;

		[DataCache]
		public partial class Visit {
			[DataCacheKey] public int Id { get; set; }
			[DataCacheIndex(DataCacheIndexType.Range)] public DateTime At { get; set; }
			[DataCacheIndex(DataCacheIndexType.Many)] public int Room { get; set; }
			[DataCacheIndex(DataCacheIndexType.Range)] public long Tick { get; set; }

			public bool WithStart(DateTime at) => At >= at;
		}

		public sealed class Fluent {
			public Fluent WithWhen(DateTime at) => this;
		}

		public sealed class SessionCache {
			public SessionCache Prepare() => this;
			public SessionCache WithExpiry(DateTime at) => this;
		}

		public struct Window { public DateTime Since; }

		public static class Helpers {
			// A user method named like a join that returns the builder it was given: still a filter callback.
			public static TBuilder JoinedTo<TBuilder>(this TBuilder builder) => builder;
			public static TBuilder JoinWithin<TBuilder>(this TBuilder builder) => builder;
		}
		""";

	private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

	private static readonly CSharpCompilationOptions CompilationOptions =
		new(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable);

	[TestCase("cache.Prepare().WithAt(static rb => rb.Gt(DateTime.UtcNow)).BuildFrozen();", "DateTime.UtcNow")]
	[TestCase("cache.Prepare().WithAt(static rb => rb.Gte(DateTime.Now.AddMinutes(-5)).Lt(DateTime.Now)).Build();", "DateTime.Now")]
	[TestCase("cache.Prepare().Or(static b => b.WithAt(static rb => rb.Gt(DateTimeOffset.UtcNow.UtcDateTime)), static b => b.WithRoom(1)).BuildFrozen();", "DateTimeOffset.UtcNow")]
	[TestCase("var p = cache.Prepare(); p.WithAt(static rb => rb.Gt(DateTime.UtcNow)).BuildFrozen();", "DateTime.UtcNow")]
	[TestCase("cache.Prepare().WithRoom(1).JoinMany(cache, rooms, static q => q.WithAt(static rb => rb.Gt(DateTime.UtcNow))).BuildFrozen();", "DateTime.UtcNow")]
	[TestCase("cache.Prepare<Window>().If(static a => a.Since > default(DateTime), static b => b.WithAt(static rb => rb.Gt(DateTime.UtcNow))).BuildFrozen();", "DateTime.UtcNow")]
	[TestCase("cache.Prepare().JoinOne(cache, static q => q.WithAt(static rb => rb.Gt(DateTime.Today))).BuildFrozen();", "DateTime.Today")]
	[TestCase("cache.Prepare().WithRoom(1).JoinMany(cache, rooms, static q => q.WithAt(static rb => rb.Gt(DateTime.UtcNow)).JoinedTo()).BuildFrozen();", "DateTime.UtcNow")]
	[TestCase("cache.Prepare().WithRoom(1).JoinMany(cache, rooms, static q => q.WithAt(static rb => rb.Gt(DateTime.UtcNow)).JoinWithin()).BuildFrozen();", "DateTime.UtcNow")]
	[TestCase("cache.Prepare().WithAt(static rb => rb.Gt(TimeProvider.System.GetUtcNow().UtcDateTime)).BuildFrozen();", "TimeProvider.System.GetUtcNow()")]
	[TestCase("cache.Prepare().WithTick(static rb => rb.Gt(System.Diagnostics.Stopwatch.GetTimestamp())).BuildFrozen();", "System.Diagnostics.Stopwatch.GetTimestamp()")]
	[TestCase("cache.Prepare().WithTick(static rb => rb.Gt(Environment.TickCount64)).BuildFrozen();", "Environment.TickCount64")]
	public void ClockReadInAPreparedChain_Warns(string statement, string read) {
		var diagnostics = Run(statement);
		Assert.That(diagnostics.Select(d => d.Id), Is.EqualTo(new[] { "CACHE058" }));
		Assert.That(diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Warning));
		Assert.That(diagnostics[0].GetMessage(), Does.StartWith($"'{read}"));
	}

	[TestCase("cache.Query().WithAt(static rb => rb.Gt(DateTime.UtcNow)).Execute();")]
	[TestCase("cache.Prepare().WithAt(static rb => rb.Gt(new DateTime(2026, 1, 1))).BuildFrozen();")]
	[TestCase("var since = new DateTime(2026, 1, 1); cache.Prepare().WithAt(rb => rb.Gt(since)).BuildFrozen();")]
	[TestCase("cache.Prepare().WithRoom(1).Where(static v => v.At > DateTime.UtcNow).BuildFrozen();")]
	[TestCase("cache.Prepare<Window>().WithAt(static a => a.Since, static a => DateTime.UtcNow).BuildFrozen();")]
	[TestCase("cache.Prepare().WithRoom(1).Where(static v => v.WithStart(DateTime.UtcNow)).BuildFrozen();")]
	[TestCase("var f = new Fluent(); f.WithWhen(DateTime.UtcNow);")]
	[TestCase("var s = new SessionCache(); s.Prepare().WithExpiry(DateTime.UtcNow);")]
	// A nested join's continuation (its callback joins again) runs per execution: the clock is read every time.
	[TestCase("cache.Prepare().WithRoom(1).JoinMany(cache, rooms, q => q.WithAt(static rb => rb.Gt(DateTime.UtcNow)).JoinOne(cache)).BuildFrozen();")]
	[TestCase("cache.Prepare().WithRoom(1).JoinMany(cache, rooms, q => { var b = q.WithAt(static rb => rb.Gt(DateTime.UtcNow)); return b.JoinOne(cache); }).BuildFrozen();")]
	public void NoClockReadOrNotPrepared_StaysQuiet(string statement)
		=> Assert.That(Run(statement).Select(d => d.Id), Is.Empty);

	[Test]
	public void EveryClockReadInTheChain_IsReported()
		=> Assert.That(Run("cache.Prepare().WithAt(static rb => rb.Gt(DateTime.UtcNow)).WithTick(static rb => rb.Lt(Environment.TickCount64)).BuildFrozen();")
			.Select(d => d.GetMessage().Split('\'')[1]), Is.EquivalentTo(new[] { "DateTime.UtcNow", "Environment.TickCount64" }));

	// A cache from another assembly binds: a join callback's builder is then the same type eager or prepared.
	[TestCase("cache.Prepare().WithRoom(1).JoinMany(cache, rooms, static q => q.WithAt(static rb => rb.Gt(DateTime.UtcNow))).BuildFrozen();", 1)]
	[TestCase("cache.Prepare().WithRoom(1).JoinMany(cache, rooms, static q => q.WithRoom(2).WithAt(static rb => rb.Gt(DateTime.UtcNow))).BuildFrozen();", 1)]
	[TestCase("cache.Prepare().WithAt(static rb => rb.Gt(DateTime.UtcNow)).BuildFrozen();", 1)]
	[TestCase("cache.Query().WithRoom(1).JoinMany(cache, rooms, static q => q.WithAt(static rb => rb.Gt(DateTime.UtcNow))).Execute();", 0)]
	[TestCase("cache.Prepare().WithRoom(1).Where(static v => v.WithStart(DateTime.UtcNow)).BuildFrozen();", 0)]
	[TestCase("var s = new SessionCache(); s.Prepare().WithExpiry(DateTime.UtcNow);", 0)]
	public void CacheFromAReferencedAssembly(string statement, int expected) {
		var (diagnostics, errors) = RunAgainstReference(statement);
		Assert.That(errors, Is.Empty);
		Assert.That(diagnostics, Has.Length.EqualTo(expected));
	}

	/// <summary>On the source tree, not an external file: what <c>#pragma warning disable</c> and per-file severities need.</summary>
	[Test]
	public void ReportedInSource() {
		var (diagnostics, _) = RunAgainstReference("cache.Prepare().WithAt(static rb => rb.Gt(DateTime.UtcNow)).BuildFrozen();");
		Assert.That(diagnostics.Single().Location.IsInSource, Is.True);
		Assert.That(diagnostics.Single().Location.SourceTree!.FilePath, Is.EqualTo("/repo/src/App/Usage.cs"));
	}

	private static Diagnostic[] Run(string statement) {
		var trees = new[] { Model, Usage(statement) }.Select((s, i) => CSharpSyntaxTree.ParseText(s, ParseOptions, $"/repo/src/App/Source{i}.cs"));
		var compilation = CSharpCompilation.Create("PreparedClock", trees, References(), CompilationOptions);
		CSharpGeneratorDriver.Create([new CacheGenerator().AsSourceGenerator()], parseOptions: ParseOptions)
			.RunGeneratorsAndUpdateCompilation(compilation, out _, out var diagnostics);
		return diagnostics.Where(d => d.Id == "CACHE058").ToArray();
	}

	private static (Diagnostic[] Diagnostics, string[] Errors) RunAgainstReference(string statement) {
		var model = CSharpCompilation.Create("PreparedClockModel", [CSharpSyntaxTree.ParseText(Model, ParseOptions, "/repo/src/Model/Model.cs")],
			References(), CompilationOptions);
		CSharpGeneratorDriver.Create([new CacheGenerator().AsSourceGenerator()], parseOptions: ParseOptions)
			.RunGeneratorsAndUpdateCompilation(model, out var generatedModel, out _);
		using var image = new MemoryStream();
		var emitted = generatedModel.Emit(image);
		Assert.That(emitted.Success, Is.True, string.Join("\n", emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));

		var usage = CSharpSyntaxTree.ParseText(Usage(statement), ParseOptions, "/repo/src/App/Usage.cs");
		var app = CSharpCompilation.Create("PreparedClockApp", [usage], References().Append(MetadataReference.CreateFromImage(image.ToArray())),
			CompilationOptions);
		CSharpGeneratorDriver.Create([new CacheGenerator().AsSourceGenerator()], parseOptions: ParseOptions)
			.RunGeneratorsAndUpdateCompilation(app, out var output, out var diagnostics);
		var errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()).ToArray();
		return (diagnostics.Where(d => d.Id == "CACHE058").ToArray(), errors);
	}

	private static string Usage(string statement) => $$"""
		namespace Sample;
		using System;
		using Prague.Core;

		public static class Queries {
			public static void Build(VisitCache cache, CacheKeyValueListIndex<int, Visit, int> rooms) {
				{{statement}}
			}
		}
		""";

	private static IEnumerable<MetadataReference> References()
		=> ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
			.Split(Path.PathSeparator)
			.Select(p => MetadataReference.CreateFromFile(p));
}
