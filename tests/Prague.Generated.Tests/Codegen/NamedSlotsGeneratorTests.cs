namespace Prague.Generated.Tests.Codegen;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using Prague.Codegen;

/// <summary>
///   The named-slot output on edge cases: rows two chains name differently, names <c>JoinResult</c> already declares,
///   numbering past a table whose name ends in a digit, <c>string.Join</c> in a callback, the per-assembly namespace,
///   and no output below C# 14. The output must compile.
/// </summary>
[TestFixture]
public class NamedSlotsGeneratorTests {
	private const string Source = """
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

		[DataCache]
		public partial class Award : IDataCacheItem<int, Award> {
			[DataCacheKey] public int Id { get; set; }
			[DataCacheForeignKey<Author>(DataCacheJoinType.ManyToOne)] public int AuthorId { get; set; }
		}

		[DataCache]
		public partial class Size : IDataCacheItem<int, Size> {
			[DataCacheKey] public int Id { get; set; }
			[DataCacheForeignKey<Author>(DataCacheJoinType.OneToOne)] public int AuthorId { get; set; }
		}

		[DataCache]
		public partial class Category : IDataCacheItem<int, Category> {
			[DataCacheKey] public int Id { get; set; }
			[DataCacheForeignKey<Category>(DataCacheJoinType.ManyToOne)] public int ParentId { get; set; }
		}

		[DataCache]
		public partial class Category2 : IDataCacheItem<int, Category2> {
			[DataCacheKey] public int Id { get; set; }
			[DataCacheForeignKey<Category>(DataCacheJoinType.OneToOne)] public int CategoryId { get; set; }
		}

		[DataCache]
		public partial class SizeNote : IDataCacheItem<int, SizeNote> {
			[DataCacheKey] public int Id { get; set; }
			[DataCacheForeignKey<Size>(DataCacheJoinType.ManyToOne)] public int SizeId { get; set; }
		}

		[DataCache]
		public partial class SizeTag : IDataCacheItem<int, SizeTag> {
			[DataCacheKey] public int Id { get; set; }
			[DataCacheForeignKey<Size>(DataCacheJoinType.ManyToOne)] public int SizeId { get; set; }
		}

		[DataCache]
		public partial class @event : IDataCacheItem<int, @event> {
			[DataCacheKey] public int Id { get; set; }
			[DataCacheForeignKey<Author>(DataCacheJoinType.OneToOne)] public int AuthorId { get; set; }
		}

		public static class Uses {
			public static void Run(AuthorCache authors, CategoryCache categories) {
				authors.Query().CountJoinWithBook().Execute();
				authors.Query().CountJoinWithAward().Execute();
				authors.Query().JoinWithBook(b => b.WithId(string.Join(",", "1").Length)).Execute();
				authors.Query().JoinWithSize().Execute();
				categories.Query().JoinWithCategory().JoinWithCategory2().Execute();
			}

			// A keyword type is lowercase, and a lowercase JoinWith{T} is no join: it can only be a row's root.
			public static void Keyword(eventCache events) => events.Query().JoinWithAuthor().Execute();

			public static void Unnamed(SizeCache sizes) {
				sizes.Query().CountJoinWithSizeNote().Execute();
				sizes.Query().CountJoinWithSizeTag().Execute();
			}

			public static void Sixteen(AuthorCache authors)
				=> authors.Query()
					.JoinWithBook().JoinWithBook().JoinWithBook().JoinWithBook().JoinWithBook().JoinWithBook().JoinWithBook().JoinWithBook()
					.JoinWithBook().JoinWithBook().JoinWithBook().JoinWithBook().JoinWithBook().JoinWithBook().JoinWithBook().JoinWithBook()
					.Execute();
		}
		""";

	private const string CountRow = "global::Prague.Core.JoinResult<global::Sample.Author, int>";

	[Test]
	public void ACountRowTwoChainsReach_KeepsOnlyTheNamesTheyShare() {
		var block = Block(Slots(LanguageVersion.Preview).Text, CountRow);

		Assert.That(block, Does.Contain("Author => row.Left;"));
		Assert.That(block, Does.Not.Contain("BookCount").And.Not.Contain("AwardCount"));
	}

	[Test]
	public void AStringJoinInACallback_DoesNotDropTheChain()
		=> Assert.That(Block(Slots(LanguageVersion.Preview).Text, "global::Prague.Core.JoinResult<global::Sample.Author, global::Prague.Core.QueryResults<global::Sample.Book>>"),
			Does.Contain("Books => row.Right;"));

	[Test]
	public void ANameJoinResultDeclares_StaysPositional() {
		var block = Block(Slots(LanguageVersion.Preview).Text, "global::Prague.Core.JoinResult<global::Sample.Author, global::Sample.Size?>");

		Assert.That(block, Does.Contain("Author => row.Left;"));
		Assert.That(block, Does.Not.Contain(" Size =>"));
	}

	[Test]
	public void Numbering_SkipsANameATableAlreadyHolds() {
		var block = Block(Slots(LanguageVersion.Preview).Text,
			"global::Prague.Core.JoinResult<global::Sample.Category, global::Sample.Category?, global::Sample.Category2?>");

		Assert.That(block, Does.Contain("Category => row.Left;"));
		Assert.That(block, Does.Contain("Category3 => row.Right;"));
		Assert.That(block, Does.Contain("Category2 => row.Right2;"));
	}

	[Test]
	public void TheSlots_LiveInTheAssemblysOwnNamespace_AndCompile() {
		var (text, errors) = Slots(LanguageVersion.Preview);

		Assert.That(text, Does.Contain("global using global::Prague.JoinSlots.Sample_Uses;"));
		Assert.That(text, Does.Contain("namespace Prague.JoinSlots.Sample_Uses {"));
		Assert.That(errors, Is.Empty);
	}

	[TestCase("fixed", "@fixed")]
	[TestCase("1st.App-Name", "_1st_App_Name")]
	public void AnAssemblyNameThatIsNoIdentifier_IsMadeOne(string assembly, string segment) {
		var (text, errors) = Slots(LanguageVersion.Preview, assembly);

		Assert.That(text, Does.Contain($"namespace Prague.JoinSlots.{segment} {{"));
		Assert.That(errors, Is.Empty);
	}

	[Test]
	public void AKeywordRootName_IsEscaped()
		=> Assert.That(Block(Slots(LanguageVersion.Preview).Text, "global::Prague.Core.JoinResult<global::Sample.@event, global::Sample.Author?>"),
			Does.Contain("@event => row.Left;"));

	[Test]
	public void ARowWithNoNamedSlot_GetsNoBlock()
		=> Assert.That(Slots(LanguageVersion.Preview).Text, Does.Not.Contain("JoinResult<global::Sample.Size, int>"));

	[Test]
	public void AChainPastSixteenSlots_StopsAtSixteen() {
		var text = Slots(LanguageVersion.Preview).Text!;
		var widest = text.Split('\n').Where(l => l.Contains("extension(in ")).Max(l => CountOf(l, "QueryResults<global::Sample.Book>"));

		Assert.That(widest, Is.EqualTo(15));
	}

	private static int CountOf(string text, string part) {
		var count = 0;
		for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal))
			count++;
		return count;
	}

	[Test]
	public void BelowCSharp14_NothingIsEmitted()
		=> Assert.That(Slots(LanguageVersion.CSharp13).Text, Is.Null);

	private static string Block(string? text, string row) {
		Assert.That(text, Is.Not.Null);
		var start = text!.IndexOf($"extension(in {row} row)", StringComparison.Ordinal);
		Assert.That(start, Is.GreaterThanOrEqualTo(0), $"no block for {row}");
		return text.Substring(start, text.IndexOf('}', start) - start);
	}

	private static (string? Text, string[] Errors) Slots(LanguageVersion version, string assembly = "Sample.Uses") {
		var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
			.Split(Path.PathSeparator)
			.Select(p => MetadataReference.CreateFromFile(p));
		var parseOptions = new CSharpParseOptions(version);
		var compilation = CSharpCompilation.Create(assembly,
			[CSharpSyntaxTree.ParseText(Source, parseOptions, "/repo/Sample.cs")],
			references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

		CSharpGeneratorDriver.Create([new CacheGenerator().AsSourceGenerator()], parseOptions: parseOptions)
			.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
		var slots = output.SyntaxTrees.FirstOrDefault(t => Path.GetFileName(t.FilePath) == "PragueJoinSlots.g.cs");
		if (slots is null)
			return (null, []);
		var errors = output.GetDiagnostics()
			.Where(d => d.Severity == DiagnosticSeverity.Error && d.Location.SourceTree == slots)
			.Select(d => d.ToString())
			.ToArray();
		return (slots.ToString(), errors);
	}
}
