namespace Prague.Generated.Tests.Codegen;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using Prague.Codegen;

/// <summary>
///   CACHE058: a clock read written in a prepared chain can be read once, when the query is built — on the chain, in
///   a range bound, inside an <c>Or</c> / <c>If</c> branch, inside a join's filter callback (once when a frozen query
///   fuses the join). What runs per execution or per row (an argument selector, a <c>Where</c> predicate, a row's own
///   method), what is not prepared (an eager query, another library's <c>WithX</c>) and a bound value that is not a
///   clock stay quiet.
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

		public struct Window { public DateTime Since; }
		""";

	[TestCase("cache.Prepare().WithAt(static rb => rb.Gt(DateTime.UtcNow)).BuildFrozen();", "DateTime.UtcNow")]
	[TestCase("cache.Prepare().WithAt(static rb => rb.Gte(DateTime.Now.AddMinutes(-5)).Lt(DateTime.Now)).Build();", "DateTime.Now")]
	[TestCase("cache.Prepare().Or(static b => b.WithAt(static rb => rb.Gt(DateTimeOffset.UtcNow.UtcDateTime)), static b => b.WithRoom(1)).BuildFrozen();", "DateTimeOffset.UtcNow")]
	[TestCase("var p = cache.Prepare(); p.WithAt(static rb => rb.Gt(DateTime.UtcNow)).BuildFrozen();", "DateTime.UtcNow")]
	[TestCase("cache.Prepare().WithRoom(1).JoinMany(cache, rooms, static q => q.WithAt(static rb => rb.Gt(DateTime.UtcNow))).BuildFrozen();", "DateTime.UtcNow")]
	[TestCase("cache.Prepare<Window>().If(static a => a.Since > default(DateTime), static b => b.WithAt(static rb => rb.Gt(DateTime.UtcNow))).BuildFrozen();", "DateTime.UtcNow")]
	[TestCase("cache.Prepare().JoinOne(cache, static q => q.WithAt(static rb => rb.Gt(DateTime.Today))).BuildFrozen();", "DateTime.Today")]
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
	public void NoClockReadOrNotPrepared_StaysQuiet(string statement)
		=> Assert.That(Run(statement).Select(d => d.Id), Is.Empty);

	[Test]
	public void EveryClockReadInTheChain_IsReported()
		=> Assert.That(Run("cache.Prepare().WithAt(static rb => rb.Gt(DateTime.UtcNow)).WithTick(static rb => rb.Lt(Environment.TickCount64)).BuildFrozen();")
			.Select(d => d.GetMessage().Split('\'')[1]), Is.EquivalentTo(new[] { "DateTime.UtcNow", "Environment.TickCount64" }));

	private static Diagnostic[] Run(string statement) {
		var usage = $$"""
			namespace Sample;
			using System;
			using Prague.Core;

			public static class Queries {
				public static void Build(VisitCache cache, CacheKeyValueListIndex<int, Visit, int> rooms) {
					{{statement}}
				}
			}
			""";
		var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
			.Split(Path.PathSeparator)
			.Select(p => MetadataReference.CreateFromFile(p));
		var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
		var trees = new[] { Model, usage }.Select((s, i) => CSharpSyntaxTree.ParseText(s, parseOptions, $"/repo/src/App/Source{i}.cs"));
		var compilation = CSharpCompilation.Create("PreparedClock", trees, references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

		CSharpGeneratorDriver.Create([new CacheGenerator().AsSourceGenerator()], parseOptions: parseOptions)
			.RunGeneratorsAndUpdateCompilation(compilation, out _, out var diagnostics);
		return diagnostics.Where(d => d.Id == "CACHE058").ToArray();
	}
}
