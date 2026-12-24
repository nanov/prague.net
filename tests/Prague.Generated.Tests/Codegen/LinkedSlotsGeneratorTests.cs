namespace Prague.Generated.Tests.Codegen;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using Prague.Codegen;

/// <summary>
///   The names of a linked join row's slots, read from the row type of a <c>[PragueGeneratedJoin]</c> call. The joins
///   here only have the shape of praguec's: a builder whose type arguments hold the row.
/// </summary>
[TestFixture]
public class LinkedSlotsGeneratorTests {
	private const string Joins = """
		namespace Sample;
		using Prague.Core;

		public class Order;
		public class Customer { public string Name = ""; }
		public class OrderLine;
		public class Slot;
		public class OrderCache;

		public class Query<TRow> { public TRow Row = default!; }

		public static class Joins {
			[PragueGeneratedJoin(typeof(OrderCache), "CustomerId", PragueRelation.ManyToOne)]
			public static Query<JoinResult<Order, Customer?>> JoinWithCustomer(this Query<Order> q) => new();
			[PragueGeneratedJoin(typeof(OrderCache), "CustomerId", PragueRelation.ManyToOne)]
			public static Query<Joined<TRow, Customer?>> JoinWithCustomer<TRow>(this Query<TRow> q) where TRow : struct, IJoinResult => new();
			[PragueGeneratedJoin(typeof(OrderCache), "OrderId", PragueRelation.ManyToOne, Reverse = true)]
			public static Query<Joined<TRow, QueryResults<OrderLine>>> JoinWithOrderLine<TRow>(this Query<TRow> q) where TRow : struct, IJoinResult => new();
			[PragueGeneratedJoin(typeof(OrderCache), "OrderId", PragueRelation.ManyToOne, Reverse = true)]
			public static Query<Joined<TRow, JoinCount<OrderLine>>> CountJoinWithOrderLine<TRow>(this Query<TRow> q) where TRow : struct, IJoinResult => new();
			[PragueGeneratedJoin(typeof(OrderCache), "SlotId", PragueRelation.ManyToOne)]
			public static Query<Joined<TRow, Slot?>> JoinWithSlot<TRow>(this Query<TRow> q) where TRow : struct, IJoinResult => new();
			[PragueGeneratedJoin(typeof(OrderCache), "OrderId", PragueRelation.ManyToOne, Reverse = true)]
			public static Query<Joined<TRow, QueryResults<JoinResult<OrderLine, Slot?>>>> JoinWithOrderLineAndSlot<TRow>(this Query<TRow> q) where TRow : struct, IJoinResult => new();

			public static Query<JoinResult<Customer, Order?>> JoinWithUnmarked(this Query<Customer> q) => new();
		}

		""";

	[Test]
	public void EveryPrefixOfAChain_IsNamed_AndTheUsesCompile() {
		var (text, errors) = Run("""
			public static class Uses {
				public static string? One(Query<Order> orders) => orders.JoinWithCustomer().Row.Customer?.Name;

				public static void Three(Query<Order> orders) {
					var row = orders.JoinWithCustomer().JoinWithOrderLine().CountJoinWithOrderLine().Row;
					Order order = row.Order;
					Customer? customer = row.Customer;
					QueryResults<OrderLine> lines = row.OrderLines;
					JoinCount<OrderLine> count = row.OrderLineCount;
					var (o, c, l, n) = row;
					o = order; c = customer; l = lines; n = count;
				}
			}
			""");

		Assert.That(errors, Is.Empty);
		Assert.That(text, Does.Contain("Order => row.Previous.Previous.Left!;"));
		Assert.That(text, Does.Contain("Customer => row.Previous.Previous.Right!;"));
		Assert.That(text, Does.Contain("OrderLines => row.Previous.Slot!;"));
		Assert.That(text, Does.Contain("OrderLineCount => row.Slot!;"));
	}

	[Test]
	public void ATableJoinedTwice_IsNumberedInJoinOrder() {
		var (text, errors) = Run("""
			public static class Uses {
				public static object? Two(Query<Order> orders) {
					var row = orders.JoinWithCustomer().JoinWithCustomer().Row;
					return row.Customer ?? row.Customer2;
				}
			}
			""");

		Assert.That(errors, Is.Empty);
		Assert.That(text, Does.Contain("Customer => row.Previous.Right!;"));
		Assert.That(text, Does.Contain("Customer2 => row.Slot!;"));
	}

	[Test]
	public void ANestedJoin_IsNamedAfterItsTable()
		=> Assert.That(Run("""
			public static class Uses {
				public static int Nested(Query<Order> orders) => orders.JoinWithCustomer().JoinWithOrderLineAndSlot().Row.OrderLines.Count;
			}
			""").Errors, Is.Empty);

	[Test]
	public void ANameTheRowDeclares_StaysPositional() {
		var (text, errors) = Run("""
			public static class Uses {
				public static Slot? Reserved(Query<Order> orders) => orders.JoinWithCustomer().JoinWithSlot().Row.Slot;
			}
			""");

		Assert.That(errors, Is.Empty);
		Assert.That(text, Does.Not.Contain(" Slot => "));
	}

	[TestCase("public static object A(Query<Customer> q) => q.JoinWithUnmarked();", TestName = "AnUnmarkedMethod_IsLeftAlone")]
	[TestCase("public static object A<TRow>(Query<TRow> q) where TRow : struct, IJoinResult => q.JoinWithCustomer();", TestName = "AnOpenRow_IsLeftAlone")]
	public void NothingToName_EmitsNothing(string use) {
		var (text, errors) = Run($"public static class Uses {{ {use} }}");

		Assert.That(errors, Is.Empty);
		Assert.That(text, Is.Null);
	}

	[Test]
	public void BelowCSharp14_NothingIsEmitted()
		=> Assert.That(Run("public static class Uses { public static object A(Query<Order> q) => q.JoinWithCustomer(); }", LanguageVersion.CSharp13).Text, Is.Null);

	private static (string? Text, string[] Errors) Run(string uses, LanguageVersion version = LanguageVersion.Preview) {
		var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
			.Split(Path.PathSeparator)
			.Select(p => MetadataReference.CreateFromFile(p));
		var parseOptions = new CSharpParseOptions(version);
		var compilation = CSharpCompilation.Create("Sample.Uses",
			[CSharpSyntaxTree.ParseText(Joins + uses, parseOptions, "/repo/Sample.cs")],
			references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

		CSharpGeneratorDriver.Create([new CacheGenerator().AsSourceGenerator()], parseOptions: parseOptions)
			.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
		// Warnings of the generated file count too: a user's build may treat them as errors.
		return (output.SyntaxTrees.FirstOrDefault(t => Path.GetFileName(t.FilePath) == "PragueLinkedSlots.g.cs")?.ToString(),
			output.GetDiagnostics()
				.Where(d => d.Severity == DiagnosticSeverity.Error
					|| d.Severity == DiagnosticSeverity.Warning && d.Location.SourceTree?.FilePath.EndsWith("PragueLinkedSlots.g.cs", StringComparison.Ordinal) == true)
				.Select(d => d.ToString())
				.ToArray());
	}
}
