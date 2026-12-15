namespace Prague.Generated.Tests.Kafka;

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using Prague.Codegen;

/// <summary>
///   Runs <see cref="StringInternGenerator"/> on in-memory sources: the CACHE053/CACHE054/CACHE055 diagnostics, and the
///   formatter attribute appearing only when Prague.Kafka is referenced.
/// </summary>
[TestFixture]
public class StringInternGeneratorTests {
	private const string Usings = "using Prague.Core;\nnamespace Sample;\n";

	[Test]
	public void NonStringProperty_ReportsCache054() {
		var (diagnostics, _) = Run(Usings + "public partial class M { [DataCacheStringIntern(false)] public int Count { get; set; } }");

		Assert.That(Ids(diagnostics), Is.EqualTo(new[] { "CACHE054" }));
	}

	[Test]
	public void OptOutOnNonPartialProperty_ReportsCache053() {
		var (diagnostics, _) = Run(Usings + "public class M { [DataCacheStringIntern(false)] public string Name { get; set; } = \"\"; }");

		Assert.That(Ids(diagnostics), Is.EqualTo(new[] { "CACHE053" }));
	}

	[TestCase("[DataCacheStringIntern]")]
	[TestCase("[DataCacheStringIntern(true)]")]
	public void InternOnNonPartialProperty_ReportsCache053(string attribute) {
		var (diagnostics, _) = Run(Usings + "public class M { " + attribute + " public string Name { get; set; } = \"\"; }");

		Assert.That(Ids(diagnostics), Is.EqualTo(new[] { "CACHE053" }));
	}

	[Test]
	public void OptOut_WithKafka_EmitsFormatterAndCompiles() {
		var (diagnostics, compilation) = Run(
			Usings + "public partial class Outer<T> { public partial class M { [DataCacheStringIntern(false)] public partial string? Name { get; private set; } } }");

		Assert.That(Ids(diagnostics), Is.Empty);
		var generated = compilation.SyntaxTrees.Last().ToString();
		Assert.That(generated, Does.Contain("[global::MessagePack.MessagePackFormatter(typeof(global::Prague.Kafka.SerDe.PragueStringFormatter<,>))]"));
		Assert.That(generated, Does.Contain("private set => __prague_Name = value;"));
	}

	[Test]
	public void OptOut_WithoutKafka_EmitsPlainImplementation() {
		var (diagnostics, compilation) = Run(
			Usings + "public partial class M { [DataCacheStringIntern(false)] public partial string Name { get; set; } }",
			withKafka: false);

		Assert.That(Ids(diagnostics), Is.Empty);
		Assert.That(compilation.SyntaxTrees.Last().ToString(), Does.Not.Contain("MessagePack"));
	}

	[TestCase("[MessagePack.MessagePackObject]")]
	[TestCase("[MessagePack.MessagePackObject(AllowPrivate = true)]")]
	[TestCase("[MessagePack.MessagePackObject(SuppressSourceGeneration = false)]")]
	public void OptOut_OnSourceGeneratedKeyedType_ReportsCache055(string keyed) {
		var (diagnostics, _) = Run(
			Usings + keyed + " public partial class M { [MessagePack.Key(0)] [DataCacheStringIntern(false)] public partial string Name { get; set; } }");

		Assert.That(Ids(diagnostics), Is.EqualTo(new[] { "CACHE055" }));
		Assert.That(diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Warning));
	}

	[TestCase("[MessagePack.MessagePackObject(SuppressSourceGeneration = true)]", "[DataCacheStringIntern(false)]", "")]
	[TestCase("[MessagePack.MessagePackObject]", "[DataCacheStringIntern(true)]", "")]
	[TestCase("[MessagePack.MessagePackObject]", "[DataCacheStringIntern(false)]", "static ")]
	[TestCase("", "[DataCacheStringIntern(false)]", "")]
	public void OptOut_WhereItApplies_ReportsNothing(string keyed, string attribute, string modifiers) {
		var key = keyed.Length > 0 && modifiers.Length == 0 ? "[MessagePack.Key(0)] " : "";
		var (diagnostics, _) = Run(
			Usings + keyed + " public partial class M { " + key + attribute + " public " + modifiers + "partial string Name { get; set; } }");

		Assert.That(Ids(diagnostics), Is.Empty);
	}

	/// <summary>Runs the generator, then returns generator diagnostics plus every compile error of the result.</summary>
	private static (ImmutableArray<Diagnostic> Diagnostics, Compilation Compilation) Run(string source, bool withKafka = true) {
		// The test host's assembly list already holds Prague.Attributes, Prague.Kafka and MessagePack.
		var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
			.Split(Path.PathSeparator)
			.Where(path => withKafka || !IsKafkaStack(Path.GetFileName(path)))
			.Select(path => MetadataReference.CreateFromFile(path));

		var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
		var compilation = CSharpCompilation.Create("StringInternSample",
			[CSharpSyntaxTree.ParseText(source, parseOptions)],
			references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

		CSharpGeneratorDriver.Create([new StringInternGenerator().AsSourceGenerator()], parseOptions: parseOptions)
			.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);

		var errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error);
		return (generatorDiagnostics.AddRange(errors), output);
	}

	private static bool IsKafkaStack(string file)
		=> file.StartsWith("MessagePack", StringComparison.Ordinal) || file.StartsWith("Prague.Kafka", StringComparison.Ordinal);

	private static string[] Ids(ImmutableArray<Diagnostic> diagnostics) => diagnostics.Select(d => d.Id).ToArray();
}
