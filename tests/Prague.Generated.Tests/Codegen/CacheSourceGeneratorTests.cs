namespace Prague.Generated.Tests.Codegen;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using Prague.Codegen;

/// <summary>
///   What <c>[PragueCacheSource]</c> reports and what its generated code refuses to compile. The caches themselves run in
///   <c>Prague.CacheSources.Tests</c>.
/// </summary>
[TestFixture]
public class CacheSourceGeneratorTests {
	private const string Usings = "namespace Sample; using System; using System.Collections.Generic; using Prague.Core;\n";
	private const string Key = "[PragueCacheKey] public int Id { get; init; } ";

	private const string Model = Usings + """
		[PragueCacheSource] public partial class User { [PragueCacheKey] public int Id { get; init; } public string? Name { get; init; } }
		[PragueCacheSource] public partial class Order {
			[PragueCacheKey] public int Id { get; init; }
			[PragueCacheForeignKey<User>] public int UserId { get; init; }
			public PragueList<Line> Lines { get; init; }
			public PragueArray<int> Codes { get; init; }
			public Line? First { get; init; }
		}
		public partial class Line { public int Quantity { get; init; } }
		[PragueCacheSource(Producible = false)] public partial class Rate { [PragueCacheKey] public int Id { get; init; } }

		""";

	private static string Row(string members, string more = "") => Usings + $"[PragueCacheSource] public partial class Row {{ {members} }} {more}";

	private static IEnumerable<TestCaseData> Mistakes() {
		static TestCaseData Case(string name, string id, string source, string says) => new TestCaseData(source, id, says).SetName(name);
		yield return Case("ASetter", "CACHE059", Row(Key + "public int A { get; set; }"), "Row.A has a public setter");
		yield return Case("APublicField", "CACHE059", Row(Key + "public int A;"), "Row.A is a field");
		yield return Case("AList", "CACHE059", Row(Key + "public List<int> A { get; init; } = [];"), "Row.A is a List<int>");
		yield return Case("AnArray", "CACHE059", Row(Key + "public int[] A { get; init; } = [];"), "Row.A is an int[]");
		yield return Case("AnInterface", "CACHE059", Row(Key + "public IDisposable? A { get; init; }"), "could hold anything");
		yield return Case("ASetterBelow", "CACHE059", Row(Key + "public PragueList<Part> A { get; init; }", "public partial class Part { public int B { get; set; } }"), "Row.A[] -> Part.B");
		yield return Case("ASetterInASubclass", "CACHE059",
			Row(Key + "public Part? A { get; init; }", "public abstract partial class Part; public partial class Bolt : Part { public int B { get; set; } }"), "Bolt.B has a public setter");
		yield return Case("NotPartial", "CACHE060", Usings + $"[PragueCacheSource] public class Row {{ {Key} }}", "has to be partial");
		yield return Case("Sealed", "CACHE060", Usings + $"[PragueCacheSource] public sealed partial class Row {{ {Key} }}", "is sealed");
		yield return Case("ARequiredMember", "CACHE060", Row(Key + "public required int A { get; init; }"), "required member, A");
		yield return Case("Generic", "CACHE060", Usings + $"[PragueCacheSource] public partial class Row<T> {{ {Key} }}", "is generic");
		yield return Case("BothFamilies", "CACHE061", Usings + $"[PragueCacheSource, DataCache] public partial class Row {{ {Key} }}", "[DataCache]");
		yield return Case("AMemberOfTheOtherFamily", "CACHE061", Row(Key + "[DataCacheIgnoreEquality] public int A { get; init; }"), "Row.A");
		yield return Case("AForeignKeyToNoCache", "CACHE062", Row(Key + "[PragueCacheForeignKey<Part>] public int A { get; init; }", "public partial class Part;"), "not a PragueCacheSource");
		yield return Case("AForeignKeyOfAnotherType", "CACHE062",
			Row(Key + "[PragueCacheForeignKey<Part>] public string A { get; init; } = \"\";", $"[PragueCacheSource] public partial class Part {{ {Key} }}"), "Row.A");
		yield return Case("NoKey", "CACHE063", Row("public int A { get; init; }"), "has no member with [PragueCacheKey]");
		yield return Case("TwoKeys", "CACHE063", Row(Key + "[PragueCacheKey] public int A { get; init; }"), "more than one");
		yield return Case("ANullableKey", "CACHE063", Row("[PragueCacheKey] public int? Id { get; init; }"), "cannot be nullable");
		yield return Case("AListKey", "CACHE063", Row("[PragueCacheKey] public PragueList<int> Id { get; init; }"), "equal only to itself");
		yield return Case("ATupleKeyWithAList", "CACHE063", Row(Key.Replace("[PragueCacheKey] ", "") + "public PragueList<int> B { get; init; } [PragueCacheKey] public (int, PragueList<int>) Both => (Id, B);"), "equal only to itself");
		yield return Case("ARecordKeyWithMemory", "CACHE063", Row("[PragueCacheKey] public Code Id => default;", "public readonly record struct Code(int A, System.ReadOnlyMemory<byte> B);"), "equal only to itself");
		yield return Case("ARangeOverAList", "CACHE065", Row(Key + "[PragueCacheIndex(Range = true)] public PragueList<int> A { get; init; }"), "a list has no order");
		yield return Case("AnInternalSetter", "CACHE059", Row(Key + "public int A { get; internal set; }"), "Row.A has an accessible setter");
		yield return Case("AnInternalField", "CACHE059", Row(Key + "internal int A;"), "Row.A is a field");
		yield return Case("AFieldOfABaseClass", "CACHE059", Usings + $"public class Base {{ public int A; }} [PragueCacheSource] public partial class Row : Base {{ {Key} }}", "Row.A is a field");
		yield return Case("ABuilder", "CACHE059", Row(Key + "public System.Text.StringBuilder? A { get; init; }"), "may be changed");
		yield return Case("AMemory", "CACHE059", Row(Key + "public ReadOnlyMemory<byte> A { get; init; }"), "points to data");
		yield return Case("AListInAPair", "CACHE059", Row(Key + "public KeyValuePair<string, List<int>> A { get; init; }"), "List<int>");
		yield return Case("AListInAStruct", "CACHE059", Row(Key + "public Part A { get; init; }", "public struct Part { public PragueList<int> B { get; init; } }"), "Row.A.B is a Prague collection inside a struct");
		yield return Case("AnInternalProperty", "CACHE060", Row(Key + "internal string? A { get; init; }"), "is not public");
		yield return Case("ANestedSubclass", "CACHE060",
			Row(Key + "public Part? A { get; init; }", "public abstract partial class Part { public sealed class Bolt : Part { public int B { get; init; } } }"), "is nested");
		yield return Case("AUniqueEnum", "CACHE065", Row(Key + "[PragueCacheUnique] public DayOfWeek A { get; init; }"), "a unique index needs");
		yield return Case("ATimestampThatIsNone", "CACHE065", Row(Key + "[PragueCacheFromTimestamp] public string? A { get; init; }"), "Row.A");
	}

	[TestCaseSource(nameof(Mistakes))]
	public void AMistake_IsReported_WhereItIs(string source, string id, string says) {
		Run(source, out var reported);

		Assert.That(reported.Select(static d => d.Id).Where(static i => i != "CACHE070"), Is.EqualTo(new[] { id }), string.Join('\n', reported.Select(static d => d.GetMessage())));
		Assert.That(reported.First(d => d.Id == id).GetMessage(), Does.Contain(says));
		Assert.That(reported.All(static d => d.Location.IsInSource), Is.True);
	}

	/// <summary>Models a topic would lose something of, or could not name.</summary>
	private static IEnumerable<TestCaseData> OffTheTopic() {
		static TestCaseData Case(string name, string model, params string[] says) => new TestCaseData(model, says).SetName(name);
		static string Row(string members, string more = "") => $"[PragueCacheSource] public partial class Row {{ [PragueCacheKey, PragueField(1)] public int Id {{ get; init; }} {members} }} {more}";
		yield return Case("NoNumber", Row("public int A { get; init; } public int B => 1;"), "'Row.A' needs a number");
		yield return Case("NoNumberInAHeldClass", Row("[PragueField(2)] public PragueList<Part> A { get; init; }", "public partial class Part { public int B { get; init; } }"), "'Part.B' needs a number");
		yield return Case("NoNumberInAHeldStruct", Row("[PragueField(2)] public Part? A { get; init; }", "public readonly record struct Part(int B);"), "'Part.B' needs a number");
		yield return Case("NoNumberInABaseClass", "public abstract class Base { public int A { get; init; } } [PragueCacheSource] public partial class Row : Base { [PragueCacheKey, PragueField(1)] public int Id { get; init; } }", "'Row.A' needs a number");
		yield return Case("NoNumberInAComputedKey", "[PragueCacheSource] public partial class Row { [PragueCacheKey] public (int, Code) Id => (A, new(A)); [PragueField(1)] public int A { get; init; } } public readonly record struct Code(int A);", "'Code.A' needs a number");
		yield return Case("OneNumberTwice", Row("[PragueField(1)] public int A { get; init; }"), "'Row.A' has the number 1, which is Id's");
		yield return Case("NumberZero", Row("[PragueField(0)] public int A { get; init; }"), "'Row.A' has the number 0. Numbers go from 1");
		yield return Case("NumberedAndIgnored", Row("[PragueField(2), PragueIgnore] public int A { get; init; }"), "'Row.A' has both");
		yield return Case("NoSetter", Row("[PragueField(2)] public int A { get; }"), "'Row.A' cannot be set");
		yield return Case("AStructWithAHiddenField", Row("[PragueField(2)] public Part A { get; init; }", "public struct Part { private int _b; public readonly int B => _b; public void Set(int b) => _b = b; }"), "'Part._b' is not public");
		yield return Case("AMessagePackClass", "[PragueCacheSource, MessagePackObject] public partial class Row { [PragueCacheKey, Key(0)] public int Id { get; init; } }", "'Row' has MessagePack attributes");
		yield return Case("AMessagePackKey", Row("[Key(1)] public int A { get; init; }"), "'Row.A' has [Key]");
		yield return Case("ADerivedClassWithoutANumber", Row("[PragueField(2)] public Part? A { get; init; }", "[PragueUnion<Nut>(0)] public abstract partial class Part; public partial class Nut : Part; public partial class Bolt : Part;"), "'Part' can hold a Bolt");
		yield return Case("ABaseClassThatIsNoneOfItsOwn", Row("[PragueField(2)] public Part? A { get; init; }", "[PragueUnion<Nut>(0)] public partial class Part; public partial class Nut : Part;"), "'Part' can hold a Part");
		yield return Case("TwoDerivedClassesOfOneNumber", Row("[PragueField(2)] public Part? A { get; init; }", "[PragueUnion<Nut>(0), PragueUnion<Bolt>(0)] public abstract partial class Part; public partial class Nut : Part; public partial class Bolt : Part;"), "'Part' has the number 0 on more than one");
		yield return Case("AHeaderInAHeldClass", Row("[PragueField(2)] public Part? A { get; init; }", "public partial class Part { [PragueCacheHeader] public string? B { get; init; } }"), "'Part.B' is not a member of a cache's own row");
		yield return Case("ATimestampInADerivedClass", "[PragueCacheSource, PragueUnion<Nut>(0)] public abstract partial class Row { [PragueCacheKey, PragueField(1)] public int Id { get; init; } [PragueCacheHeader] public string? H { get; init; } } public partial class Nut : Row { [PragueCacheFromTimestamp] public long At { get; init; } }", "'Nut.At' is not a member of a cache's own row");
		yield return Case("AnOverrideThatDoesNotRepeatTheHeader", "public abstract class Base { [PragueCacheHeader] public virtual string? H { get; init; } } [PragueCacheSource] public partial class Row : Base { [PragueCacheKey, PragueField(1)] public int Id { get; init; } public override string? H { get; init; } }", "'Row.H' needs a number");
		yield return Case("ATypeOnlyAComputedMemberHas", Row("[PragueField(2)] public Part A => new(Id);", "public readonly record struct Part(int B);"), "'Part.B' needs a number");
		yield return Case("ATypeInAComputedInterface", Row("[PragueField(2)] public System.Collections.Generic.IReadOnlyList<Part> A => [];", "public readonly record struct Part(int B);"), "'Part.B' needs a number");
		yield return Case("AnOverrideWithOnlyAGetter", "public abstract class Base { [PragueField(2)] public virtual int A { get; init; } } [PragueCacheSource] public partial class Row : Base { [PragueCacheKey, PragueField(1)] public int Id { get; init; } public override int A { get => base.A; } }", "'Row.A' overrides a property that is set");
		yield return Case("AStructInsideAKeysStruct", "[PragueCacheSource] public partial class Row { [PragueCacheKey] public Code Id => new(new(A)); [PragueField(1)] public int A { get; init; } } public readonly record struct Code([property: PragueField(1)] Region R); public readonly record struct Region(int B);", "'Region.B' needs a number");
		yield return Case("AHandWrittenClassWithADerivedOne", Row("[PragueField(2)] public Part? A { get; init; }", "public class Part : ICacheEquatable<Part> { public bool CacheEquals(Part? o) => ReferenceEquals(this, o); public int CacheGetHashCode() => 0; } public class Nut : Part;"), "'Part' can hold a Part");
		yield return Case("AnArmThatWritesItself", Row("[PragueField(2)] public Part? A { get; init; }", "[PragueUnion<Nut>(0)] public abstract partial class Part; [MessagePackFormatter(typeof(int))] public partial class Nut : Part;"), "'Part' has [PragueUnion<Nut>], but Nut has a formatter");
		yield return Case("AClassThatIsNotDerived", Row("[PragueField(2)] public Part? A { get; init; }", "[PragueUnion<Nut>(0), PragueUnion<string>(1)] public abstract partial class Part; public partial class Nut : Part;"), "'Part' has [PragueUnion<String>]");
	}

	[TestCaseSource(nameof(OffTheTopic))]
	public void AMistakeOnTheTopic_IsTheOnlyError(string model, string[] says) {
		var output = Run("using System; using MessagePack; using Prague.Core; namespace Sample { " + model + " }", out var reported, wire: true);

		Assert.That(reported.Select(static d => (d.Id, d.Severity)), Is.All.EqualTo(("CACHE066", DiagnosticSeverity.Error)));
		Assert.That(reported.Select(static d => d.GetMessage()), Has.Exactly(says.Length).Items);
		Assert.That(reported.Zip(says).All(static p => p.First.GetMessage().StartsWith(p.Second, StringComparison.Ordinal)), Is.True, string.Join('\n', reported.Select(static d => d.GetMessage())));
		Assert.That(reported.All(static d => d.Location.IsInSource), Is.True);
		Assert.That(output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
	}

	[TestCase("[PragueCacheSource] public partial class Row { [PragueCacheKey] public (int, Code) Id => (A, B); [PragueField(1)] public int A { get; init; } [PragueField(2)] public Code B { get; init; } [PragueCacheHeader] public string? C { get; init; } [PragueCacheHeader, PragueField(3)] public string? D { get; init; } [PragueCacheFromTimestamp] public long E { get; init; } [PragueIgnore] public int F { get; init; } } public readonly record struct Code([property: PragueField(1)] int A);")]
	[TestCase("public abstract class Base { [PragueField(2)] public virtual int A { get; init; } } [PragueCacheSource] public partial class Row : Base { [PragueCacheKey, PragueField(1)] public int Id { get; init; } public override int A { get; init; } }")]
	[TestCase("[PragueCacheSource] public partial class @class { [PragueCacheKey, PragueField(1)] public int @int { get; init; } [PragueField(900)] public DayOfWeek row { get; init; } [PragueField(901)] public (int, Guid) value { get; init; } [PragueField(902)] public Uri? buffer { get; init; } [PragueField(903)] public string read { get; init; } = \"\"; }")]
	[TestCase("public abstract class Entity<TKey> where TKey : struct, IEquatable<TKey> { [PragueCacheKey, PragueField(1)] public TKey Id { get; init; } [PragueField(2)] public string? Note { get; init; } } [PragueCacheSource] public partial class Row : Entity<long> { [PragueCacheHeader] public string? H { get; init; } }")]
	[TestCase("[PragueCacheSource] public partial class Row { [PragueCacheKey, PragueField(1)] public int Id { get; init; } [PragueField(2)] public A.B_C X { get; init; } [PragueField(3)] public A_B.C Y { get; init; } } public static class A { public readonly record struct B_C([property: PragueField(1)] int V); } public static class A_B { public readonly record struct C([property: PragueField(1)] int V); }")]
	[TestCase("public abstract class Entity<TKey, TNote> where TKey : notnull, IEquatable<TKey> where TNote : class? { [PragueCacheKey, PragueField(1)] public TKey Id { get; init; } = default!; [PragueField(2)] public TNote Note { get; init; } = default!; [PragueCacheHeader] public string? H { get; init; } } [PragueCacheSource] public partial class Row : Entity<long, string?>;")]
	[TestCase("[PragueCacheSource] public partial class Row { [PragueCacheKey, PragueField(1)] public int Id { get; init; } [PragueIgnore] public Money A { get; init; } [PragueIgnore] public Part? B { get; init; } } public readonly record struct Money(decimal V); public partial class Part { public int C { get; init; } }")]
	[TestCase("[PragueCacheSource] public partial record Row { private Row() { } public Row(int id) => Id = id; [PragueCacheKey, PragueField(1)] public int Id { get; init; } }")]
	public void ANumberedModel_IsFine(string model) {
		var output = Run("using System; using Prague.Core; namespace Sample { " + model + " }", out var reported, wire: true);
		Assert.That(reported, Is.Empty, string.Join('\n', reported.Select(static d => d.GetMessage())));
		Assert.That(output.GetDiagnostics().Where(static d => d.Severity >= DiagnosticSeverity.Warning && !d.Id.StartsWith("CS89", StringComparison.Ordinal)), Is.Empty);
	}

	/// <summary>A struct of another project is written by the project that holds it, a row by its own.</summary>
	[TestCase("", true, "Row.Part' holds Part of Library")]
	[TestCase("[PragueField(1)] ", false, "Row.Part' holds Part of Library")]
	[TestCase("[PragueField(1)] ", true, null)]
	public void ATypeOfAReferencedProject(string number, bool kafka, string? says) {
		var library = Run($"using Prague.Core; namespace Lib; public struct Point {{ [PragueField(1)] public int X {{ get; init; }} [PragueIgnore] public int Y {{ get; init; }} [PragueIgnore] private int Z {{ get; set; }} }} [PragueUnion<Nut>(0)] public abstract partial class Shape; public partial class Nut : Shape {{ [PragueField(1)] public int W {{ get; init; }} }} public partial class Part {{ {number}public int B {{ get; init; }} }} [PragueCacheSource] public partial class Owner {{ [PragueCacheKey, PragueField(1)] public int Id {{ get; init; }} [PragueField(2)] public Part? Part {{ get; init; }} [PragueField(3)] public Shape? Shape {{ get; init; }} }}",
			out _, kafka: kafka);
		var output = Run("using Prague.Core; using Lib; namespace App; [PragueCacheSource] public partial class Row { [PragueCacheKey, PragueField(1)] public int Id { get; init; } [PragueField(2)] public Part? Part { get; init; } [PragueField(3)] public Point Point { get; init; } " + (kafka ? "[PragueField(4)] public Shape? Shape { get; init; } " : "") + "}",
			out var reported, wire: true, more: Compiled(library, "Library"));

		Assert.That(reported.Select(static d => d.GetMessage()), says is null ? Is.Empty : Has.Exactly(1).Items.And.One.Contains(says));
		Assert.That(output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
		Assert.That(output.SyntaxTrees.Single(static t => Path.GetFileName(t.FilePath) == "PragueWire.g.cs").ToString(), Does.Contain("typeof(global::Lib.Point)").And.Not.Contain("typeof(global::Lib.Part)"));
	}

	/// <summary>The project as a build passes it on: a file, without the source's private members.</summary>
	private static MetadataReference Compiled(Compilation library, string name) {
		using var stream = new MemoryStream();
		var result = ((CSharpCompilation)library).WithAssemblyName(name).WithOptions(((CSharpCompilation)library).Options.WithOutputKind(OutputKind.DynamicallyLinkedLibrary)).Emit(stream);
		Assert.That(result.Success, Is.True, string.Join('\n', result.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error)));
		return MetadataReference.CreateFromImage(stream.ToArray());
	}

	/// <summary>Such a library references Prague only for its comparison.</summary>
	[Test]
	public void AnEquatableClassOfAReferencedProject_WithoutNumbers_IsReported() {
		var library = Run("using Prague.Core; namespace Lib; public sealed class Money : ICacheEquatable<Money> { public decimal Amount { get; init; } public bool CacheEquals(Money? o) => o?.Amount == Amount; public int CacheGetHashCode() => 0; }", out _);
		Run("using Prague.Core; namespace App; [PragueCacheSource] public partial class Row { [PragueCacheKey, PragueField(1)] public int Id { get; init; } [PragueField(2)] public Lib.Money? M { get; init; } }",
			out var reported, wire: true, more: Compiled(library, "Library"));

		Assert.That(reported.Select(static d => d.GetMessage()), Has.One.Contains("holds Money of Library"));
	}

	[Test]
	public void ABaseClassInsideAGenericOne_IsRefused() {
		Run(Usings + "public static class Outer<T> { public abstract class Base { [PragueCacheKey] public int Id { get; init; } } } [PragueCacheSource] public partial class Row : Outer<int>.Base;", out var reported);
		Assert.That(reported.Select(static d => d.GetMessage()), Has.One.Contains("inside the generic class Outer"));
	}

	/// <summary>An executable cannot name an internal cache of a library, so the library registers its indexes itself.</summary>
	[Test]
	public void AnInternalCacheOfALibrary_IsRegisteredThere() {
		const string file = "PragueCacheIndexRegistrations.g.cs";
		var library = Run("using Prague.Core; namespace Lib; [PragueCacheSource] internal partial class Hidden { [PragueCacheKey] public int Id { get; init; } public int Status { get; init; } } [PragueCacheSource] public partial class Open { [PragueCacheKey] public int Id { get; init; } public int Status { get; init; } } static class Use { static object A(HiddenCache c) => c.Query().WithStatus(1); static object B(OpenCache c) => c.Query().WithStatus(1); }",
			out _);
		var app = Run("using Prague.Core; namespace App; class Program { static void Main() { } } [PragueCacheSource] public partial class Row { [PragueCacheKey] public int Id { get; init; } }",
			out _, output: OutputKind.ConsoleApplication, more: Compiled(library, "Library"));

		string Registered(Compilation c) => c.SyntaxTrees.Single(static t => Path.GetFileName(t.FilePath) == file).ToString();
		Assert.That(Registered(library), Does.Contain("Lib.HiddenCache").And.Not.Contain("Lib.OpenCache"));
		Assert.That(Registered(app), Does.Contain("Lib.OpenCache").And.Not.Contain("Lib.HiddenCache"));
		Assert.That(app.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
	}

	[Test]
	public void WithoutKafka_NothingNeedsANumber() {
		Run(Row(Key), out var reported, wire: true, kafka: false);
		Assert.That(reported, Is.Empty);
	}

	[Test]
	public void AnOlderLanguageVersion_IsReported() {
		Run(Row(Key), out var reported, LanguageVersion.CSharp13);
		Assert.That(reported.Select(static d => d.Id), Is.EqualTo(new[] { "CACHE064" }));
	}

	[TestCase("order.UserId = 1;", "CS8852")]
	[TestCase("order.Lines[0] = null!;", "CS8331")]
	[TestCase("order.Codes[0] = 1;", "CS8331")]
	[TestCase("order.Lines[0].Quantity = 1;", "CS8852")]
	[TestCase("order.First!.Quantity = 1;", "CS8852")]
	[TestCase("order.Lines.Add(new Line());", "CS1061")]
	[TestCase("rate.ToUpdate();", "CS1061")]
	[TestCase("rates.AddOrUpdate(rate);", "CS1061")]
	public void AWriteToARow_DoesNotCompile(string statement, string error)
		=> Assert.That(Errors(statement), Is.EqualTo(new[] { error }));

	[TestCase("var u = order.ToUpdate(); u.UserId = 1; u.Lines[0].Quantity = 1; u.Codes[0] = 1; u.First!.Quantity = 2; orders.AddOrUpdate(u);")]
	[TestCase("foreach (var row in orders.Query().WithUserId(1).JoinWithUser().Execute()) _ = row.User!.Name + row.Order.Id;")]
	[TestCase("foreach (var row in users.Query().JoinWithOrder().Execute()) _ = row.Orders.Count;")]
	public void AnUpdateAndAQuery_Compile(string statement) => Assert.That(Errors(statement), Is.Empty);

	private static string[] Errors(string statement) {
		var output = Run(Model + $"static class Use {{ static void Run(Order order, Rate rate, OrderCache orders, UserCache users, RateCache rates) {{ {statement} }} }}", out var reported);
		Assert.That(reported, Is.Empty);
		return output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).Select(static d => d.Id).ToArray();
	}

	[Test]
	public void ACallOverACacheOfThisProject_RegistersItsIndex() {
		var output = Run(Model + "static class Use { static object Run(OrderCache orders) => orders.Query().WithUserId(1).WithCodes(3); }", out _);
		var uses = output.SyntaxTrees.Single(static t => Path.GetFileName(t.FilePath) == "PragueCacheIndexUses.g.cs").ToString();

		Assert.That(uses, Does.Contain("\"UserId\"").And.Contain("\"Codes\""));
	}

	[Test]
	public void AForeignKey_ToACacheOfAReferencedProject_JoinsIt() {
		var library = Run(Model, out _);
		Assert.That(library.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
		const string app = """
			using Prague.Core; using Sample;
			namespace App;
			[PragueCacheSource] public partial class Visit {
				[PragueCacheKey] public int Id { get; init; }
				[PragueCacheForeignKey<User>] public int VisitorId { get; init; }
				public Line? Line { get; init; }
			}
			static class Use {
				static object Run(VisitCache visits, OrderCache orders) {
					foreach (var row in visits.Query().JoinWithUser().Execute()) _ = row.Visit.Id + row.User!.Name;
					foreach (var row in orders.Query().WithCodes(1).JoinWithUser().Execute()) _ = row.User!.Name;
					var update = visits.Query().Execute()[0].ToUpdate();
					update.Line!.Quantity = 2;
					return update;
				}
			}
			""";
		var output = Run(app, out var reported, more: library.ToMetadataReference());

		Assert.That(reported, Is.Empty);
		Assert.That(output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
	}

	[TestCase("", "Use [PragueCacheSource]")]
	[TestCase("// Code generated by praguec. DO NOT EDIT.\n", "praguec --lang cs-prague1")]
	public void ADataCache_IsAskedToMigrate(string head, string says) {
		Run(head + Usings + "[DataCache] public partial class Old { [DataCacheKey] public int Id { get; set; } }", out var reported);

		Assert.That(reported.Select(static d => (d.Id, d.Severity)), Is.EqualTo(new[] { ("CACHE070", DiagnosticSeverity.Warning) }));
		Assert.That(reported[0].GetMessage(), Does.Contain(says));
	}

	[Test]
	public void AnEditElsewhere_GeneratesNothingAgain() {
		var parse = new CSharpParseOptions(LanguageVersion.Preview);
		var compilation = Compile(Model, parse);
		var driver = CSharpGeneratorDriver.Create([new CacheGenerator().AsSourceGenerator()], parseOptions: parse,
				driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true))
			.RunGenerators(compilation);
		var edited = compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText("namespace Other; class C { int _a; }", parse, "/repo/Other.cs"));
		var steps = driver.RunGenerators(edited).GetRunResult().Results[0].TrackedSteps["CacheSourceFiles"];

		Assert.That(steps.SelectMany(static s => s.Outputs).Select(static o => o.Reason), Is.All.AnyOf(IncrementalStepRunReason.Cached, IncrementalStepRunReason.Unchanged));
	}

	private static CSharpCompilation Compile(string source, CSharpParseOptions parse, bool kafka = true) {
		var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
			.Where(static p => !Path.GetFileName(p).StartsWith("Prague.Generated.Tests", StringComparison.Ordinal))
			.Where(p => kafka || Path.GetFileName(p) != "Prague.Kafka.dll")
			.Select(static p => (MetadataReference)MetadataReference.CreateFromFile(p));
		return CSharpCompilation.Create("Sample.Sources",
			[CSharpSyntaxTree.ParseText("global using System; global using System.Linq;", parse, "/repo/Usings.cs"), CSharpSyntaxTree.ParseText(source, parse, "/repo/Sample.cs")],
			references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
	}

	private static Compilation Run(string source, out Diagnostic[] reported, LanguageVersion version = LanguageVersion.Preview, bool wire = false, bool kafka = true, OutputKind output = OutputKind.DynamicallyLinkedLibrary, params MetadataReference[] more) {
		var parse = new CSharpParseOptions(version);
		CSharpGeneratorDriver.Create([new CacheGenerator().AsSourceGenerator()], parseOptions: parse)
			.RunGeneratorsAndUpdateCompilation(Compile(source, parse, kafka).WithAssemblyName("Sample" + source.Length).WithOptions(Compile(source, parse, kafka).Options.WithOutputKind(output)).AddReferences(more), out var generated, out var diagnostics);
		// The models here leave out the numbers, except in the tests of that rule.
		reported = diagnostics.Where(d => wire || d.Id != "CACHE066").ToArray();
		return generated;
	}

	[Test]
	public void ARecordKey_WithItsOwnEquals_IsTrusted() {
		Run(Row("[PragueCacheKey] public Code Id { get; init; }", """
			public readonly record struct Code(byte[] B) {
				public bool Equals(Code other) => B.AsSpan().SequenceEqual(other.B);
				public override int GetHashCode() => B.Length;
			}
			"""), out var reported);

		Assert.That(reported.Select(static d => d.Id), Has.None.EqualTo("CACHE063"));
	}

	/// <summary>Models that are unusual but right, with the statements that use them.</summary>
	private static IEnumerable<TestCaseData> Unusual() {
		static TestCaseData Case(string name, string model, string use = "") => new TestCaseData(model, use).SetName(name);
		yield return Case("NamesOfGeneratedLocals", Row(Key + "public int hash { get; init; } public int other { get; init; } public PragueList<Part> held { get; init; }", "public partial class Part { public int value { get; init; } }"));
		yield return Case("AHandWrittenComparison", Row(Key + "public Part? A { get; init; } public Hidden? B { get; init; }", "public sealed class Part : ICacheEquatable<Part> { public bool CacheEquals(Part? o) => ReferenceEquals(this, o); public int CacheGetHashCode() => 0; } public sealed class Hidden : ICacheEquatable<Hidden> { bool ICacheEquatable<Hidden>.CacheEquals(Hidden? o) => true; int ICacheEquatable<Hidden>.CacheGetHashCode() => 0; }"));
		yield return Case("KeywordNames", Row(Key + "public string @event { get; init; } = \"\"; public int? @class { get; init; } public PragueList<int> @int { get; init; } public DateTime @new { get; init; }"),
			"void Run(RowCache c) => c.Query().Withevent(\"x\").Withclass().Withoutclass().Withint(1).Withnew(static b => b.Gte(new DateTime(2020, 1, 1))).Execute();");
		yield return Case("TablesOfOneName", """
			using Sample; using Prague.Core;
			namespace Sales { using Prague.Core; [PragueCacheSource] public partial class Customer { [PragueCacheKey] public int Id { get; init; } } }
			namespace Crm { using Prague.Core; [PragueCacheSource] public partial class Customer { [PragueCacheKey] public int Id { get; init; } } }
			namespace Sample { using Prague.Core; [PragueCacheSource] public partial class Order { [PragueCacheKey] public int Id { get; init; }
				[PragueCacheForeignKey<Sales.Customer>] public int BuyerId { get; init; } [PragueCacheForeignKey<Crm.Customer>] public int ContactId { get; init; } } }
			""", "void Run(Sample.OrderCache c) { foreach (var r in c.Query().JoinWithCustomerByBuyerId().JoinWithCustomerByContactId().Execute()) { Sales.Customer? a = r.Buyer; Crm.Customer? b = r.Contact; } }");
		yield return Case("LinksOfOneNameToTwoTables", Usings + """
			[PragueCacheSource] public partial class Account { [PragueCacheKey] public int Id { get; init; } }
			[PragueCacheSource] public partial class Person { [PragueCacheKey] public int Id { get; init; } }
			[PragueCacheSource] public partial class Order { [PragueCacheKey] public int Id { get; init; }
				[PragueCacheForeignKey<Account>] public int BuyerId { get; init; } [PragueCacheForeignKey<Account>] public int SellerId { get; init; }
				[PragueCacheForeignKey<Person>] public int BuyerKey { get; init; } [PragueCacheForeignKey<Person>] public int SellerKey { get; init; } }
			""");
		yield return Case("AnInternalTable", Usings + """
			[PragueCacheSource] internal partial class Customer { [PragueCacheKey] public int Id { get; init; } }
			[PragueCacheSource] public partial class Order { [PragueCacheKey] public int Id { get; init; } [PragueCacheForeignKey<Customer>] public int CustomerId { get; init; } }
			""", "void Run(Sample.OrderCache c, Sample.CustomerCache d) { _ = c.Query().JoinWithCustomer().Execute()[0].Customer!.Id; _ = d.Query().JoinWithOrder().Execute()[0].Orders.Count; }");
		yield return Case("ARowNamedLikeAnUpdate", Usings + """
			[PragueCacheSource] public partial class Order { [PragueCacheKey] public int Id { get; init; } }
			[PragueCacheSource] public partial class OrderUpdate { [PragueCacheKey] public int Id { get; init; } }
			""", "int Run(Sample.Order o) { Sample.OrderUpdateModel u = o.ToUpdate(); return u.Id = 2; }");
		yield return Case("ACacheOfABaseClass_AndOfADerivedOne", Usings + """
			[PragueCacheSource] public abstract partial class Payment { [PragueCacheKey] public int Id { get; init; } }
			[PragueCacheSource] public partial class Card : Payment { public string Last4 { get; init; } = ""; }
			""");
		yield return Case("AnAbstractRowWithoutDerivedClasses", Usings + "[PragueCacheSource] public abstract partial class Payment { [PragueCacheKey] public int Id { get; init; } }");
		yield return Case("ARecord", Usings + "[PragueCacheSource] public partial record Order { [PragueCacheKey] public int Id { get; init; } public PragueList<int> Codes { get; init; } }");
		yield return Case("APrivateDefaultConstructorOfARecord", Usings + "[PragueCacheSource] public partial record Order { private Order() { } public Order(int id) => Id = id; [PragueCacheKey] public int Id { get; init; } }");
		yield return Case("NoNamespace", "using Prague.Core; [PragueCacheSource] public partial class Order { [PragueCacheKey] public int Id { get; init; } public int Status { get; init; } }",
			"void Run(OrderCache c) => c.Query().WithStatus(1).Execute();");
	}

	[TestCaseSource(nameof(Unusual))]
	public void AnUnusualModel_Compiles(string model, string use) {
		// What a build with warnings as errors would refuse, CS0108 for one.
		var output = Run(model + $"\nstatic class Use {{ static {(use == "" ? "void Run() { }" : use)} }}", out var reported);
		Assert.That(reported, Is.Empty);
		Assert.That(output.GetDiagnostics().Where(static d => d.Severity >= DiagnosticSeverity.Warning && !d.Id.StartsWith("CS89", StringComparison.Ordinal)), Is.Empty);
	}

	[Test]
	public void AFilterOfACacheWithoutANamespace_RegistersItsIndex() {
		var output = Run("using Prague.Core; [PragueCacheSource] public partial class Order { [PragueCacheKey] public int Id { get; init; } public int Status { get; init; } } static class Use { static void Run(OrderCache c) => c.Query().WithStatus(1).Execute(); }", out _);
		Assert.That(output.SyntaxTrees.Single(static t => Path.GetFileName(t.FilePath) == "PragueCacheIndexUses.g.cs").ToString(), Does.Contain("\"Status\""));
	}
}
