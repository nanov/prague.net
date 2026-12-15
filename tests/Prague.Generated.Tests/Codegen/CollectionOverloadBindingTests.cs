namespace Prague.Generated.Tests.Codegen;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using Prague.Codegen;

/// <summary>
///   The generated <c>With…(IReadOnlyCollection&lt;T&gt;)</c> overloads are overloads of last resort. An array,
///   an <see cref="ArraySegment{T}" /> and a <c>QueryResults&lt;T&gt;</c> all convert to a span <i>and</i> to a
///   read-only collection, so a plain collection overload would turn every such call — calls that compiled
///   before it existed — into CS0121. These tests compile consumer code against the generator's output at the
///   consumer's language version and read which overload each call bound.
/// </summary>
[TestFixture]
public class CollectionOverloadBindingTests {
	private const string Model = """
		namespace Sample;
		using Prague.Core;

		[DataCache]
		public partial class Rate {
			[DataCacheKey] public uint Pair { get; set; }
			[DataCacheIndex(DataCacheIndexType.Many)] public string Provider { get; set; } = "";
			[DataCacheIndex(DataCacheIndexType.Unique)] public string Code { get; set; } = "";
		}
		""";

	// Every call here compiled before the collection overloads existed.
	private const string ExistingCalls = """
		namespace Sample;
		using System;
		using System.Collections.Generic;
		using Prague.Core;

		public static class Calls {
			public static void Run(RateCache cache) {
				var names = new[] { "a", "b" };
				var segment = new ArraySegment<string>(names);
				var list = new List<string> { "a" };
				using var rows = cache.Query().WithProvider("a").ExecutePooled();
				using var results = rows.Map(r => r.Provider);

				cache.Query().WithProvider(names).Execute();
				cache.Query().WithProvider(segment).Execute();
				cache.Query().WithProvider(list).Execute();
				cache.Query().WithProvider(results).Execute();
				cache.Query().WithCode(names).Execute();
				cache.Query().WithPair(new uint[] { 1, 2 }).Execute();
				cache.Prepare().WithProvider(names).Build();
				cache.Prepare().WithProvider(segment).Build();
				cache.Prepare().WithCode(names).Build();
			}
		}
		""";

	private const string CollectionCalls = """
		namespace Sample;
		using System.Collections.Generic;
		using System.Collections.Immutable;
		using Prague.Core;

		public static class Calls {
			public static void Run(RateCache cache) {
				var set = new HashSet<string> { "a" };
				IReadOnlyCollection<string> readOnly = set;
				var immutable = ImmutableArray.Create("a");
				var keys = new Dictionary<string, int>().Keys;
				var pairs = new HashSet<uint> { 1 };
				var list = new List<string> { "a" };

				cache.Query().WithProvider(set).Execute();
				cache.Query().WithProvider(readOnly).Execute();
				cache.Query().WithProvider(immutable).Execute();
				cache.Query().WithProvider(keys).Execute();
				cache.Query().WithCode(set).Execute();
				cache.Query().WithPair(pairs).Execute();
				cache.Prepare().WithProvider(set).Build();
				cache.Prepare().WithProvider(list).Build();
				cache.Prepare().WithCode(set).Build();
			}
		}
		""";

	// A lazy sequence is not a collection: it would be run inside the cache query.
	private const string LazyCalls = """
		namespace Sample;
		using System.Collections.Generic;
		using System.Linq;
		using Prague.Core;

		public static class Calls {
			public static void Run(RateCache cache, IEnumerable<string> lazy, IQueryable<string> query) {
				cache.Query().WithProvider(lazy).Execute();
				cache.Query().WithProvider(query).Execute();
			}
		}
		""";

	[TestCase(LanguageVersion.CSharp12)]
	[TestCase(LanguageVersion.CSharp13)]
	[TestCase(LanguageVersion.CSharp14)]
	public void ExistingCalls_BindTheOverloadTheyBoundBefore(LanguageVersion version) {
		var bound = Bind(version, ExistingCalls, out var errors);

		Assert.That(errors, Is.Empty);
		Assert.Multiple(() => {
			Assert.That(bound["Query().WithProvider(names)"], Is.EqualTo("System.ReadOnlySpan<string>"));
			Assert.That(bound["Query().WithProvider(segment)"], Is.EqualTo("System.ReadOnlySpan<string>"));
			Assert.That(bound["Query().WithProvider(list)"], Is.EqualTo("System.Collections.Generic.List<string>?"));
			Assert.That(bound["Query().WithProvider(results)"], Is.EqualTo("System.ReadOnlySpan<string>"));
			Assert.That(bound["Query().WithCode(names)"], Is.EqualTo("System.ReadOnlySpan<string>"));
			Assert.That(bound["Query().WithPair(new uint[] { 1, 2 })"], Is.EqualTo("System.ReadOnlySpan<uint>"));
			Assert.That(bound["Prepare().WithProvider(names)"], Is.EqualTo("string[]"));
			Assert.That(bound["Prepare().WithProvider(segment)"], Is.EqualTo("System.ReadOnlyMemory<string>"));
			Assert.That(bound["Prepare().WithCode(names)"], Is.EqualTo("string[]"));
		});
	}

	[TestCase(LanguageVersion.CSharp13)]
	[TestCase(LanguageVersion.CSharp14)]
	public void CollectionCalls_BindTheCollectionOverload(LanguageVersion version) {
		var bound = Bind(version, CollectionCalls, out var errors);

		Assert.That(errors, Is.Empty);
		Assert.That(bound.Values, Is.All.StartsWith("System.Collections.Generic.IReadOnlyCollection<"));
		Assert.That(bound, Has.Count.EqualTo(9));
	}

	// Applying [OverloadResolutionPriority] needs C# 13, so below it the collection overloads are left out
	// rather than emitted without the priority: the existing calls matter more than the new ones.
	[Test]
	public void BelowCSharp13_TheCollectionOverloadsAreNotEmitted() {
		Bind(LanguageVersion.CSharp12, CollectionCalls, out var errors);

		Assert.That(errors, Is.Not.Empty);
		Assert.That(errors, Has.None.Contains("CS9202"), "the generated code itself must stay valid C# 12");
	}

	[Test]
	public void LazySequences_DoNotCompile() {
		Bind(LanguageVersion.CSharp14, LazyCalls, out var errors);

		Assert.That(errors.Count(e => e.Contains("Calls.cs")), Is.EqualTo(2), string.Join(Environment.NewLine, errors));
	}

	// Maps each `cache.<Query|Prepare>().With…(arg)` call to the type of the parameter its argument bound.
	private static Dictionary<string, string> Bind(LanguageVersion version, string calls, out List<string> errors) {
		var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
			.Split(Path.PathSeparator)
			.Select(p => MetadataReference.CreateFromFile(p));
		var parseOptions = new CSharpParseOptions(version);
		var callsTree = CSharpSyntaxTree.ParseText(calls, parseOptions, "/repo/src/App/Calls.cs");
		var compilation = CSharpCompilation.Create("CollectionOverloads",
			[CSharpSyntaxTree.ParseText(Model, parseOptions, "/repo/src/App/Rate.cs"), callsTree],
			references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

		CSharpGeneratorDriver.Create([new CacheGenerator().AsSourceGenerator()], parseOptions: parseOptions)
			.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

		errors = output.GetDiagnostics()
			.Where(d => d.Severity == DiagnosticSeverity.Error)
			.Select(d => d.Id + " " + Path.GetFileName(d.Location.SourceTree?.FilePath) + ": " + d.GetMessage())
			.Distinct()
			.ToList();

		var model = output.GetSemanticModel(callsTree);
		var bound = new Dictionary<string, string>();
		foreach (var invocation in callsTree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()) {
			if (invocation.Expression is not MemberAccessExpressionSyntax { Name.Identifier.Text: var name } access || !name.StartsWith("With"))
				continue;
			if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method)
				continue;
			// "cache.Query().WithProvider(names)" → "Query().WithProvider(names)"
			var call = access.Expression.ToString().Replace("cache.", "") + "." + name + invocation.ArgumentList;
			if (call.Contains("WithProvider(\"a\")"))
				continue;
			bound[call] = method.Parameters[^1].Type.ToDisplayString();
		}

		return bound;
	}
}
