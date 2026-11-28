namespace Prague.Generated.Tests.Codegen;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using Prague.Codegen;

/// <summary>
///   The generated code compiles in a project without ImplicitUsings: it names what it uses itself instead of
///   relying on the consumer's global usings.
/// </summary>
[TestFixture]
public class CacheGeneratorUsingsTests {
	private const string Items = """
		namespace Sample;
		using Prague.Core;

		[DataCache]
		[DataCacheTopic("sample.rate.v1")]
		public partial class Rate : IDataCacheItem<uint, Rate> {
			[DataCacheKey] public uint Pair { get; set; }
			[DataCacheIndex(DataCacheIndexType.Many)] public string Provider { get; set; } = "";
			[DataCacheIndex(DataCacheIndexType.Unique)] public string Code { get; set; } = "";
			[DataCacheIndex(DataCacheIndexType.Range)] public long EffectiveFromUnixMs { get; set; }
			public string Source { get; set; } = "";
		}
		""";

	[Test]
	public void CompilesWithoutImplicitUsings() {
		var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
			.Split(Path.PathSeparator)
			.Select(p => MetadataReference.CreateFromFile(p));
		var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
		var compilation = CSharpCompilation.Create("NoImplicitUsings",
			[CSharpSyntaxTree.ParseText(Items, parseOptions, "/repo/src/App/Rate.cs")],
			references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

		CSharpGeneratorDriver.Create([new CacheGenerator().AsSourceGenerator()], parseOptions: parseOptions)
			.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

		var errors = output.GetDiagnostics()
			.Where(d => d.Severity == DiagnosticSeverity.Error)
			.Select(d => d.Id + " " + Path.GetFileName(d.Location.SourceTree?.FilePath) + ": " + d.GetMessage())
			.Distinct();
		Assert.That(errors, Is.Empty);
	}
}
