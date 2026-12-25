namespace Prague.Generated.Tests.Codegen;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using Prague.Codegen;

/// <summary>
///   The indexes derived for <c>[PragueCache]</c> caches from the filters and joins a project calls: what a project
///   records, and what an executable registers for itself and for a library it references. The caches here have praguec's
///   names and signatures and no bodies, so only the generated text is checked; praguec's own tests run the real ones.
/// </summary>
[TestFixture]
public class PragueCacheIndexesGeneratorTests {
	private const string Caches = """
		namespace Sample;
		using System;
		using Prague.Core;

		public class Order {
			public long Id { get; init; }
			public long CustomerId { get; init; }
			public int Stock { get; init; }
			public string? Note { get; init; }
			[DataCacheUnique] public string Number { get; init; } = "";
			public PragueList<int> Codes { get; init; }
			public PragueArray<string>? Tags { get; init; }
		}

		[PragueCache]
		public class OrderCache : IDataCache<OrderCache, long, Order> {
			public static object CreateDerivedForeignKeyIndexCustomerId(InMemoryDataCache<long, Order> cache) => null!;
		}
		[PragueCache]
		public class CustomerCache : IDataCache<CustomerCache, long, Order>;
		public class PlainCache : IDataCache<PlainCache, long, Order>;

		public class Query<TCache>;

		public static class OrderCacheQueryExtensions {
			extension(Query<OrderCache> q) {
				public Query<OrderCache> WithCustomerId(long value) => q;
				public Query<OrderCache> WithKey(long value) => q;
				[PragueGeneratedJoin(typeof(OrderCache), "CustomerId", PragueRelation.ManyToOne)]
				public Query<OrderCache> JoinWithCustomer() => q;
				[PragueGeneratedJoin(typeof(CustomerCache), "Id", PragueRelation.OneToOne)]
				public Query<OrderCache> JoinWithTwin() => q;
			}
		}

		public static class OrderCacheDerivedQueryExtensions {
			extension(Query<OrderCache> q) {
				public Query<OrderCache> WithStock(int value) => q;
				public Query<OrderCache> WithStock<TBounds>(Func<RangeQueryBuilder<int>, TBounds> bounds) => q;
				public Query<OrderCache> WithoutStock(int value) => q;
				public Query<OrderCache> WithNote() => q;
				public Query<OrderCache> WithoutNote() => q;
				public Query<OrderCache> WithNumber(string value) => q;
				public Query<OrderCache> WithCodes(int value) => q;
				public Query<OrderCache> WithTags(string value) => q;
			}
		}

		public static class PlainCacheDerivedQueryExtensions {
			public static Query<PlainCache> WithStock(this Query<PlainCache> q, int value) => q;
		}

		""";

	[TestCase("q.WithStock(1)", "Stock\", global::Prague.Core.DerivedIndexUse.Equality, static c => c.CacheKeyValueListIndex(static (key, doc) => doc.Stock)")]
	[TestCase("q.WithStock(b => b.Gte(from))", "Stock\", global::Prague.Core.DerivedIndexUse.Range, static c => c.CacheRangeIndex(static (key, doc) => doc.Stock)")]
	[TestCase("q.WithStock(b => b.Gte(1).Lt(5))", "TryAddDerivedWindow<int>(\"Stock\", (global::Prague.Core.RangeValueType)2, (int)((int)(1)), (global::Prague.Core.RangeValueType)1, (int)((int)(5))")]
	[TestCase("q.WithoutStock(3)", "TryAddDerivedNotEqual<int>(\"Stock\", (int)((int)(3)), static (key, doc) => doc.Stock != (int)((int)(3)))")]
	[TestCase("q.WithNote()", "Note\", global::Prague.Core.DerivedIndexUse.HasValue, static c => c.AddKeySetIndex(static (key, doc) => doc.Note is not null)")]
	[TestCase("q.WithoutNote()", "Note\", global::Prague.Core.DerivedIndexUse.NoValue, static c => c.AddKeySetIndex(static (key, doc) => !(doc.Note is not null))")]
	[TestCase("q.WithNumber(\"a\")", "Number\", global::Prague.Core.DerivedIndexUse.Equality, static c => c.AddKeyValueIndex(static (key, doc) => doc.Number)")]
	[TestCase("q.WithCodes(1)", "CacheCollectionSymmetricKeyValueListIndex<int>(static (key, doc) => global::Prague.Core.PragueCollectionsMarshal.AsArray(doc.Codes))")]
	[TestCase("q.WithTags(\"a\")", "doc.Tags is { } items ? global::Prague.Core.PragueCollectionsMarshal.AsArray(items) : global::System.Array.Empty<string>()")]
	[TestCase("q.WithCustomerId(1)", "static c => global::Sample.OrderCache.CreateDerivedForeignKeyIndexCustomerId(c)")]
	[TestCase("q.JoinWithCustomer()", "static c => global::Sample.OrderCache.CreateDerivedForeignKeyIndexCustomerId(c)")]
	public void AnExecutable_RegistersTheIndexACallUses(string call, string expected) {
		var output = Run(Caches + Use(call), OutputKind.ConsoleApplication);

		Assert.That(Text(output, "PragueCacheIndexRegistrations.g.cs"), Does.Contain(expected));
		Assert.That(Text(output, "PragueDerivedIndexRegistrations.g.cs"), Is.Null, "the [DataCache] reader leaves these caches alone");
	}

	[TestCase("q.WithKey(1)", TestName = "TheKey_NeedsNoIndex")]
	[TestCase("q.JoinWithTwin()", TestName = "AJoinOnTheKey_NeedsNoIndex")]
	[TestCase("new Query<PlainCache>().WithStock(1)", TestName = "ACacheWithoutTheAttribute_IsLeftAlone")]
	public void NoIndexToDerive_EmitsNothing(string call) {
		var output = Run(Caches + Use(call), OutputKind.ConsoleApplication);

		Assert.That(Text(output, "PragueCacheIndexUses.g.cs"), Is.Null);
		Assert.That(Text(output, "PragueCacheIndexRegistrations.g.cs"), Is.Null);
	}

	[Test]
	public void WithoutAConstant_IsReported() {
		Run(Caches + Use("q.WithoutStock(from)"), OutputKind.ConsoleApplication, out var diagnostics);

		Assert.That(diagnostics.Select(d => d.Id), Is.EqualTo(new[] { "CACHE057" }));
	}

	[Test]
	public void ALibrary_Records_AndTheExecutableThatReferencesIt_Registers() {
		const string calls = "q.WithStock(1).WithStock(1).WithStock(b => b.Gt(7)).WithoutStock(3).JoinWithCustomer()";
		var library = Run(Caches + Use(calls), OutputKind.DynamicallyLinkedLibrary);

		Assert.That(Text(library, "PragueCacheIndexRegistrations.g.cs"), Is.Null, "only an executable registers");
		Assert.That(Text(library, "PragueCacheIndexUses.g.cs")!.Split('\n').Count(l => l.StartsWith("[assembly:", StringComparison.Ordinal)), Is.EqualTo(4), "each use once");

		var app = Run("System.Console.WriteLine();", OutputKind.ConsoleApplication, out _, library.ToMetadataReference());
		var registered = Text(app, "PragueCacheIndexRegistrations.g.cs");

		Assert.That(registered, Is.EqualTo(Text(Run(Caches + Use(calls), OutputKind.ConsoleApplication), "PragueCacheIndexRegistrations.g.cs")));
		Assert.That(Text(app, "PragueCacheIndexUses.g.cs"), Is.Null);
	}

	private static string Use(string call) => $"public static class Uses {{ public static object Run(Query<OrderCache> q, int from) => {call}; }}";

	internal static string? Text(Compilation output, string file)
		=> output.SyntaxTrees.FirstOrDefault(t => Path.GetFileName(t.FilePath) == file)?.ToString();

	private static Compilation Run(string source, OutputKind kind) => Run(source, kind, out _);

	internal static Compilation Run(string source, OutputKind kind, out Diagnostic[] diagnostics, params MetadataReference[] more) {
		var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
			.Split(Path.PathSeparator)
			// This project's own recorded uses would be registered too.
			.Where(p => !Path.GetFileName(p).StartsWith("Prague.Generated.Tests", StringComparison.Ordinal))
			.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
			.Concat(more);
		var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
		var compilation = CSharpCompilation.Create("Sample.Uses" + kind,
			[CSharpSyntaxTree.ParseText(source, parseOptions, "/repo/Sample.cs")],
			references,
			new CSharpCompilationOptions(kind, nullableContextOptions: NullableContextOptions.Enable));

		CSharpGeneratorDriver.Create([new CacheGenerator().AsSourceGenerator()], parseOptions: parseOptions)
			.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var reported);
		diagnostics = reported.ToArray();
		return output;
	}
}
