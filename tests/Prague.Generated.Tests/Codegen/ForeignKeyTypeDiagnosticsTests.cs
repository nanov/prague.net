namespace Prague.Generated.Tests.Codegen;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using Prague.Codegen;

/// <summary>
///   A foreign key whose type cannot key the referenced cache reports one diagnostic and nothing else:
///   the generator emits no index or join over it, so the error is not buried under the errors of joins
///   that cannot bind. An enum over the referenced key type is accepted.
/// </summary>
[TestFixture]
public class ForeignKeyTypeDiagnosticsTests {
	private const string Target = """
		namespace Sample;
		using Prague.Core;

		[DataCache]
		public partial class Currency {
			[DataCacheKey] public ushort Number { get; set; }
		}

		public enum CurrencyCode : ushort { Usd = 840 }
		public enum WideCode : int { Usd = 840 }
		""";

	[TestCase("public CurrencyCode Quote { get; set; }", null)]
	[TestCase("public WideCode Quote { get; set; }", "CACHE009")]
	[TestCase("public int Quote { get; set; }", "CACHE009")]
	[TestCase("public System.Collections.Generic.List<CurrencyCode> Quote { get; set; } = new();", "CACHE049")]
	[TestCase("[DataCacheIndex(DataCacheIndexType.Many)] public CurrencyCode Quote { get; set; }", "CACHE052")]
	[TestCase("[DataCacheIndex(DataCacheIndexType.Range)] public CurrencyCode Quote { get; set; }", "CACHE052")]
	public void ForeignKeyProperty_ReportsOnlyItsOwnDiagnostic(string quoteProperty, string? expected) =>
		AssertOnly("ManyToOne", quoteProperty, expected);

	[TestCase("public CurrencyCode Quote { get; set; }", null)]
	[TestCase("[DataCacheIndex(DataCacheIndexType.Unique)] public CurrencyCode Quote { get; set; }", "CACHE052")]
	[TestCase("public WideCode Quote { get; set; }", "CACHE009")]
	public void OneToOneForeignKeyProperty_ReportsOnlyItsOwnDiagnostic(string quoteProperty, string? expected) =>
		AssertOnly("OneToOne", quoteProperty, expected);

	// Warnings count too: an enum FK with an explicit Many index must not also get CACHE042's
	// "will upgrade the index", which contradicts CACHE052's "remove it".
	// CACHE070 is on every [DataCache] class and has its own tests.
	private static void AssertOnly(string joinType, string quoteProperty, string? expected) {
		var source = $$"""
			namespace Sample;
			using Prague.Core;

			[DataCache]
			public partial class Rate {
				[DataCacheKey] public int Id { get; set; }

				[DataCacheForeignKey<Currency>(DataCacheJoinType.{{joinType}})]
				{{quoteProperty}}
			}
			""";

		var (generatorDiagnostics, compileErrors) = Run(Target, source);

		var ids = generatorDiagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).Where(static d => d.Id != "CACHE070").Select(d => d.Id).ToArray();
		Assert.That(ids, expected is null ? Is.Empty : Is.EqualTo(new[] { expected }), "generator diagnostics");
		Assert.That(compileErrors, Is.Empty, "compile errors in generated code");
	}

	private static (Diagnostic[] Generator, string[] CompileErrors) Run(params string[] sources) {
		var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
			.Split(Path.PathSeparator)
			.Select(p => MetadataReference.CreateFromFile(p));
		var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
		var trees = sources.Select((s, i) => CSharpSyntaxTree.ParseText(s, parseOptions, $"/repo/src/App/Source{i}.cs"));
		var compilation = CSharpCompilation.Create("ForeignKeyTypes", trees, references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

		CSharpGeneratorDriver.Create([new CacheGenerator().AsSourceGenerator()], parseOptions: parseOptions)
			.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);

		var compileErrors = output.GetDiagnostics()
			.Where(d => d.Severity == DiagnosticSeverity.Error && d.Location.SourceTree?.FilePath.EndsWith(".g.cs") == true)
			.Select(d => d.Id + " " + Path.GetFileName(d.Location.SourceTree!.FilePath) + ": " + d.GetMessage())
			.Distinct()
			.ToArray();
		return (generatorDiagnostics.ToArray(), compileErrors);
	}
}
