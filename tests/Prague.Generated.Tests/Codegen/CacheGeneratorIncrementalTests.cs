namespace Prague.Generated.Tests.Codegen;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using Prague.Codegen;

/// <summary>
///   The generator's outputs stay cached across an edit that cannot change them, and re-run after one that can: in the
///   cache's declaration, in a type a member reaches in another file, or a new subclass of a polymorphic member.
/// </summary>
[TestFixture]
public class CacheGeneratorIncrementalTests {
	private const string Order = """
		namespace Sample;
		using Prague.Core;

		[DataCache]
		public partial class Order {
			[DataCacheKey] public int Id { get; set; }
			[DataCacheIndex] public int CustomerId { get; set; }
			public Address Ship { get; set; } = new();
			public Payment? Payment { get; set; }
		}
		""";

	private const string Address = """
		namespace Sample;

		public class Address {
			public string City { get; set; } = "";
		}
		""";

	private const string Payment = """
		namespace Sample;

		public abstract class Payment {
			public decimal Amount { get; set; }
		}

		public sealed class Card : Payment {
			public string Last4 { get; set; } = "";
		}
		""";

	private const string Helper = """
		namespace Sample;

		public static class Helper {
			public static int Twice(int x) => x * 2;
		}
		""";

	[Test]
	public void AMethodBodyElsewhere_LeavesEveryOutputCached() {
		var (driver, compilation) = FirstRun();
		var edited = Replace(compilation, "Helper.cs", Helper.Replace("x * 2", "x + x"));

		Assert.That(Reasons(driver.RunGenerators(edited)), Is.All.EqualTo(IncrementalStepRunReason.Cached));
	}

	[Test]
	public void ANewFileWithoutTypesTheCachesReach_LeavesEveryOutputCached() {
		var (driver, compilation) = FirstRun();
		var edited = compilation.AddSyntaxTrees(Parse("Other.cs", "namespace Sample; public static class Other { public static void Run() { } }"));

		Assert.That(Reasons(driver.RunGenerators(edited)), Is.All.EqualTo(IncrementalStepRunReason.Cached));
	}

	[Test]
	public void TheCacheDeclaration_ReRuns() {
		var (driver, compilation) = FirstRun();
		var edited = Replace(compilation, "Order.cs", Order.Replace("[DataCacheIndex] public int CustomerId", "[DataCacheIndex(DataCacheIndexType.Range)] public int CustomerId"));

		Assert.That(Reasons(driver.RunGenerators(edited)), Does.Contain(IncrementalStepRunReason.Modified));
	}

	[Test]
	public void ATypeAMemberReaches_InAnotherFile_ReRuns() {
		var (driver, compilation) = FirstRun();
		var edited = Replace(compilation, "Address.cs", Address.Replace("public string City", "public string Zip { get; set; } = \"\";\n\tpublic string City"));

		Assert.That(Reasons(driver.RunGenerators(edited)), Does.Contain(IncrementalStepRunReason.Modified));
	}

	[Test]
	public void ANewSubclassOfAPolymorphicMember_ReRuns() {
		var (driver, compilation) = FirstRun();
		var edited = compilation.AddSyntaxTrees(Parse("Cash.cs", "namespace Sample; public sealed class Cash : Payment { }"));

		Assert.That(Reasons(driver.RunGenerators(edited)), Does.Contain(IncrementalStepRunReason.Modified));
	}

	[Test]
	public void AMemberOfASubclassOfAPolymorphicMember_ReRuns() {
		var (driver, compilation) = FirstRun();
		var edited = Replace(compilation, "Payment.cs", Payment.Replace("public string Last4", "public string Brand { get; set; } = \"\";\n\tpublic string Last4"));

		Assert.That(Reasons(driver.RunGenerators(edited)), Does.Contain(IncrementalStepRunReason.Modified));
	}

	[Test]
	public void AnEditAboveAMemberInAnotherPartialPart_MovesItsDiagnosticsWithIt() {
		const string more = "namespace Sample;\n\npublic partial class Order {\n\tpublic string Note { get; set; } = \"\";\n}\n";
		var (driver, compilation) = FirstRun(("Order.More.cs", more));
		var edited = Replace(compilation, "Order.More.cs", more.Replace("\tpublic string Note", "\t// moved down a line\n\tpublic string Note"));

		Assert.That(Reasons(driver.RunGenerators(edited)), Does.Contain(IncrementalStepRunReason.Modified));
	}

	private const string Shared = """
		namespace Shared;

		public abstract class Tender {
			public decimal Amount { get; set; }
		}

		public abstract class CardTender : Tender {
			public string Network { get; set; } = "";
		}

		public sealed class Wallet {
			public Tender? Preferred { get; set; }
		}
		""";

	private const string Till = """
		namespace Sample;
		using Prague.Core;

		[DataCache]
		public partial class Till {
			[DataCacheKey] public int Id { get; set; }
			public Shared.Tender? Tender { get; set; }
		}
		""";

	[TestCase("Shared.Tender", TestName = "AMemberOfASubclass_OfABaseFromAReferencedAssembly_ReRuns")]
	[TestCase("Shared.CardTender", TestName = "AMemberOfASubclass_ThroughAReferencedIntermediate_ReRuns")]
	public void AMemberOfASubclass_OfAReferencedBase_ReRuns(string baseType) {
		var voucher = $"namespace Sample;\n\npublic sealed class Voucher : {baseType} {{\n\tpublic string Code {{ get; set; }} = \"\";\n}}\n";
		var (driver, compilation) = RunWithShared(("Till.cs", Till), ("Voucher.cs", voucher));
		var edited = Replace(compilation, "Voucher.cs", voucher.Replace("public string Code", "public string Issuer { get; set; } = \"\";\n\tpublic string Code"));

		Assert.That(Reasons(driver.RunGenerators(edited)), Does.Contain(IncrementalStepRunReason.Modified));
	}

	[Test]
	public void AMemberOfASubclass_OfAReferencedTypesMember_ReRuns() {
		const string purse = """
			namespace Sample;
			using Prague.Core;

			[DataCache]
			public partial class Purse {
				[DataCacheKey] public int Id { get; set; }
				public Shared.Wallet? Wallet { get; set; }
			}
			""";
		const string voucher = "namespace Sample;\n\npublic sealed class Voucher : Shared.Tender {\n\tpublic string Code { get; set; } = \"\";\n}\n";
		var (driver, compilation) = RunWithShared(("Purse.cs", purse), ("Voucher.cs", voucher));
		var edited = Replace(compilation, "Voucher.cs", voucher.Replace("public string Code", "public string Issuer { get; set; } = \"\";\n\tpublic string Code"));

		Assert.That(Reasons(driver.RunGenerators(edited)), Does.Contain(IncrementalStepRunReason.Modified));
	}

	[Test]
	public void ANewSubclassOfTheCacheType_ReRuns() {
		var (driver, compilation) = FirstRun();
		var edited = compilation.AddSyntaxTrees(Parse("RushOrder.cs", "namespace Sample; public class RushOrder : Order { }"));

		Assert.That(Reasons(driver.RunGenerators(edited)), Does.Contain(IncrementalStepRunReason.Modified));
	}

	[Test]
	public void AClassWithTheSameSimpleNameAsAPolymorphicMember_StaysCached() {
		const string other = "namespace Other;\n\npublic abstract class Payment { }\n\npublic sealed class Coupon : Payment {\n\tpublic string Code { get; set; } = \"\";\n}\n";
		var (driver, compilation) = FirstRun(("Other.cs", other));
		var edited = Replace(compilation, "Other.cs", other.Replace("public string Code", "public string Issuer { get; set; } = \"\";\n\tpublic string Code"));

		Assert.That(Reasons(driver.RunGenerators(edited)), Is.All.EqualTo(IncrementalStepRunReason.Cached));
	}

	/// <summary>A first run with <see cref="Shared" /> referenced as an emitted image, as a package is.</summary>
	private static (GeneratorDriver Driver, Compilation Compilation) RunWithShared(params (string Path, string Source)[] extra) {
		var shared = CSharpCompilation.Create("Shared", [Parse("Shared.cs", Shared)], References(),
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
		// A compilation reference would keep the base types' syntax, so they would look declared in source.
		using var image = new MemoryStream();
		Assert.That(shared.Emit(image).Success, Is.True);
		var (driver, compilation) = FirstRun(extra);
		compilation = compilation.AddReferences(MetadataReference.CreateFromImage(image.ToArray()));
		return (driver.RunGenerators(compilation), compilation);
	}

	[Test]
	public void AnEditAboveTheCache_MovesItsDiagnosticsWithIt() {
		var (driver, compilation) = FirstRun();
		var edited = Replace(compilation, "Order.cs", "// a comment above the declaration\n" + Order);

		Assert.That(Reasons(driver.RunGenerators(edited)), Does.Contain(IncrementalStepRunReason.Modified));
	}

	private const string Show = """
		namespace Sample;
		using Prague.Core;

		[DataCache(DeriveIndexes = true)]
		public partial class Show {
			[DataCacheKey] public int Id { get; set; }
			public int Status { get; set; }
			public string Venue { get; set; } = "";
		}
		""";

	private const string ShowQueries = """
		namespace Sample;
		using Prague.Core;

		public static class ShowQueries {
			public static FrozenQuery<NoArgs, Show> Open(ShowCache shows) => shows.Prepare().WithStatus(1).BuildFrozen();
		}
		""";

	[Test]
	public void DerivedIndexes_AMethodBodyElsewhere_LeavesEveryOutputCached() {
		var (driver, compilation) = FirstRun(("Show.cs", Show), ("ShowQueries.cs", ShowQueries));
		var edited = Replace(compilation, "Helper.cs", Helper.Replace("x * 2", "x + x"));

		Assert.That(Reasons(driver.RunGenerators(edited)), Is.All.EqualTo(IncrementalStepRunReason.Cached));
	}

	[Test]
	public void DerivedIndexes_ANewQuery_ReRuns() {
		var (driver, compilation) = FirstRun(("Show.cs", Show), ("ShowQueries.cs", ShowQueries));
		var edited = Replace(compilation, "ShowQueries.cs", ShowQueries.Replace("WithStatus(1)", "WithVenue(\"Club\")"));

		Assert.That(Reasons(driver.RunGenerators(edited)), Does.Contain(IncrementalStepRunReason.Modified));
	}

	private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

	private static (GeneratorDriver Driver, Compilation Compilation) FirstRun(params (string Path, string Source)[] extra) {
		var references = References();
		var compilation = CSharpCompilation.Create("IncrementalSample",
			[Parse("Order.cs", Order), Parse("Address.cs", Address), Parse("Payment.cs", Payment), Parse("Helper.cs", Helper),
				..extra.Select(file => Parse(file.Path, file.Source))],
			references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
		GeneratorDriver driver = CSharpGeneratorDriver.Create([new CacheGenerator().AsSourceGenerator()], parseOptions: ParseOptions,
			driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
		driver = driver.RunGenerators(compilation);
		Assert.That(driver.GetRunResult().GeneratedTrees, Is.Not.Empty);
		return (driver, compilation);
	}

	private static IEnumerable<MetadataReference> References()
		=> ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
			.Split(Path.PathSeparator)
			.Select(p => MetadataReference.CreateFromFile(p));

	private static SyntaxTree Parse(string path, string source) => CSharpSyntaxTree.ParseText(source, ParseOptions, path);

	private static Compilation Replace(Compilation compilation, string path, string source)
		=> compilation.ReplaceSyntaxTree(compilation.SyntaxTrees.Single(t => t.FilePath == path), Parse(path, source));

	/// <summary>Why each source output ran, or did not, in the driver's last run.</summary>
	private static List<IncrementalStepRunReason> Reasons(GeneratorDriver driver) {
		var reasons = driver.GetRunResult().Results.Single().TrackedOutputSteps
			.SelectMany(step => step.Value)
			.SelectMany(step => step.Outputs)
			.Select(output => output.Reason)
			.ToList();
		Assert.That(reasons, Is.Not.Empty);
		return reasons;
	}
}
