namespace Prague.Generated.Tests.Codegen;

using Microsoft.CodeAnalysis;
using NUnit.Framework;

/// <summary>How a <c>[DataCache(DeriveIndexes = true)]</c> call is traced to its cache by a name that no generator has written yet.</summary>
[TestFixture]
public class DerivedIndexesGeneratorTests {
	private const string Stock = "[Prague.Core.DataCache(DeriveIndexes = true)] public partial class Stock { [Prague.Core.DataCacheKey] public int Id { get; set; } public int Level { get; set; } }";
	private const string Use = "static class Use { static object Run(StockCache c) => c.Query().WithLevel(1); }";

	private static string? Uses(string source, out Compilation output, out Diagnostic[] reported) {
		output = PragueCacheIndexesGeneratorTests.Run(source, OutputKind.DynamicallyLinkedLibrary, out reported);
		reported = reported.Where(static d => d.Id != "CACHE070").ToArray();
		return PragueCacheIndexesGeneratorTests.Text(output, "PragueIndexUses.g.cs");
	}

	[TestCase("namespace Outer { namespace Inner { " + Stock + Use + " } }", "Outer.Inner", TestName = "InNestedNamespaceBlocks")]
	[TestCase("namespace Outer.Mid { namespace Inner { " + Use + " } " + Stock + " }", "Outer.Mid", TestName = "InTheNamespaceAround")]
	[TestCase("namespace Far { " + Stock + " } namespace Near { " + Stock + " } namespace App { static class Use { static object Run(Far.StockCache c) => c.Query().WithLevel(1); } }", "Far", TestName = "ByItsFullName")]
	[TestCase("namespace A { " + Stock + " } namespace A.B { " + Stock + Use + " }", "A.B", TestName = "TheInnermostHidesTheOuter")]
	[TestCase("namespace Far { " + Stock + " } namespace A { using Far; " + Stock + Use + " }", "A", TestName = "TheEnclosingOneHidesAnImportedOne")]
	[TestCase("namespace A { " + Stock + " } namespace Far { " + Stock + " } namespace A.B { using Far; " + Use + " }", "Far", TestName = "AnImportInsideHidesTheOuter")]
	[TestCase("namespace A { using StockCache = Far.StockCache; " + Use + " } namespace Far { " + Stock + " }", "Far", TestName = "ByAnAlias")]
	public void ACacheNamedInSource_IsTheOneTheCompilerMeans(string source, string expected) {
		var uses = Uses(source, out _, out var reported);

		Assert.That(reported, Is.Empty);
		Assert.That(uses, Does.Contain($"typeof(global::{expected}.StockCache), \"Level\""));
		Assert.That(uses!.Split("[assembly:"), Has.Length.EqualTo(2), "one use");
	}

	[Test]
	public void AMemberNamedKey_IsWhatWithKeyFilters() {
		Uses("""
			namespace Sample; using Prague.Core;
			[DataCache(DeriveIndexes = true)] public partial class Setting { [DataCacheKey] public int Id { get; set; } public string Key { get; set; } = ""; }
			static class Use { static object Run(SettingCache c) => (c.Query().WithKey("a"), c.Query().WithId(1), c.Prepare().WithKey("a"), c.Prepare().WithId(1)); }
			""", out var output, out var reported);

		Assert.That(reported, Is.Empty);
		Assert.That(output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
	}

	[Test]
	public void AForeignKeyToAClassWithoutACache_DoesNotStopTheGenerator() {
		Uses("""
			namespace Sample; using Prague.Core;
			public class Plain { public int Id { get; set; } }
			[DataCache(DeriveIndexes = true)] public partial class Visit { [DataCacheKey] public int Id { get; set; } [DataCacheForeignKey<Plain>] public int PlainId { get; set; } }
			static class Use { static object Run(VisitCache c) => c.Query().JoinWithPlain(b => b.WithLevel(1)); }
			""", out _, out var reported);

		Assert.That(reported.Select(static d => d.Id), Has.None.EqualTo("CS8785"), string.Join("\n", reported.Select(static d => d.ToString())));
	}

	[Test]
	public void AMemberWithItsOwnKeySet_GetsNoDerivedOne() {
		var uses = Uses("""
			namespace Sample; using Prague.Core;
			[DataCache(DeriveIndexes = true)] public partial class Memo { [DataCacheKey] public int Id { get; set; }
				[DataCacheHasValueIndex, DataCacheHasNotValueIndex] public string? Note { get; set; } public string? Other { get; set; } }
			static class Use { static object Run(MemoCache c) => (c.Query().WithNote(), c.Query().WithoutNote(), c.Query().WithOther()); }
			""", out _, out _);

		Assert.That(uses, Does.Contain("\"Other\"").And.Not.Contain("\"Note\""));
	}
}
