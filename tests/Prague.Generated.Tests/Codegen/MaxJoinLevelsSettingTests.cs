namespace Prague.Generated.Tests.Codegen;

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using NUnit.Framework;
using Prague.Codegen;

/// <summary>
///   <c>PragueMaxJoinLevels</c>: the generated <c>JoinWith{T}</c> family reaches the chain depth it names, clamped to
///   1..15; unset or unreadable is 15, the depth Core's chained join overloads reach.
/// </summary>
[TestFixture]
public class MaxJoinLevelsSettingTests {
	private const string Models = """
		namespace Sample;
		using Prague.Core;

		[DataCache]
		public partial class Author : IDataCacheItem<int, Author> {
			[DataCacheKey] public int Id { get; set; }
		}

		[DataCache]
		public partial class Book : IDataCacheItem<int, Book> {
			[DataCacheKey] public int Id { get; set; }
			[DataCacheForeignKey<Author>(DataCacheJoinType.ManyToOne)] public int AuthorId { get; set; }
		}
		""";

	[TestCase(null, 15)]
	[TestCase("2", 2)]
	[TestCase("1", 1)]
	[TestCase("0", 1)]
	[TestCase("40", 15)]
	[TestCase("deep", 15)]
	public void TheJoinLevels_FollowTheSetting(string? setting, int levels) {
		var author = GeneratedSource("Sample_Author.g.cs", setting);

		Assert.That(author, Does.Contain($"#region Level {levels - 1} join extensions"));
		Assert.That(author, Does.Not.Contain($"#region Level {levels} join extensions"));
	}

	private static string GeneratedSource(string hint, string? setting) {
		var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
			.Split(Path.PathSeparator)
			.Select(p => MetadataReference.CreateFromFile(p));
		var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
		var compilation = CSharpCompilation.Create("JoinLevels",
			[CSharpSyntaxTree.ParseText(Models, parseOptions, "/repo/Models.cs")],
			references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

		var options = new Options(setting is null ? new() : new() { ["build_property.PragueMaxJoinLevels"] = setting });
		var result = CSharpGeneratorDriver.Create([new CacheGenerator().AsSourceGenerator()], parseOptions: parseOptions, optionsProvider: options)
			.RunGenerators(compilation)
			.GetRunResult();
		return result.GeneratedTrees.Single(t => Path.GetFileName(t.FilePath) == hint).ToString();
	}

	private sealed class Options(Dictionary<string, string> global) : AnalyzerConfigOptionsProvider {
		public override AnalyzerConfigOptions GlobalOptions { get; } = new Values(global);

		public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => new Values(new());

		public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => new Values(new());
	}

	private sealed class Values(Dictionary<string, string> values) : AnalyzerConfigOptions {
		public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
	}
}
