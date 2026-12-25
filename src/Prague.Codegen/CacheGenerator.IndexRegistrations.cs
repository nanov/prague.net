namespace Prague.Codegen;

using System.Text;
using Microsoft.CodeAnalysis;

/// <summary>
///   What a derived index is made of, for every kind of cache: how a query uses a member, what of a row's member its index
///   needs, the <c>[assembly: PragueIndexUse]</c> a project records and the registration an executable makes from it. Which
///   calls count and which caches they reach is each kind's own: CacheGenerator.DerivedIndexes.cs for <c>[DataCache]</c>,
///   CacheGenerator.PragueCacheIndexes.cs for <c>[PragueCache]</c>.
/// </summary>
public partial class CacheGenerator {
	private const int UseEquality = 0;
	private const int UseRange = 1;
	private const int UseHasValue = 2;
	private const int UseNoValue = 3;
	private const int UseForeignKey = 4;
	private const int UseWindow = 5;
	private const int UseNotEqual = 6;
	private const int UseJoin = 7; // a JoinWith{T} call before it is resolved to a foreign key; never recorded
	private static readonly string[] UseNames = { "Equality", "Range", "HasValue", "NoValue", "ForeignKey", "Window", "NotEqual" };

	/// <summary>Separates a member from its window in a site (<c>Stock\u0001…</c>), and a window's four parts.</summary>
	private const char WindowMark = '\u0001';
	private const char WindowPart = '\u0002';

	/// <summary>Separates a member from the constant of its <c>WithoutX(constant)</c>: <c>Severity\u0003"info"</c>.</summary>
	private const char NotEqualMark = '\u0003';

	/// <summary>A member a derived cache can be queried by: equality always, range when orderable.</summary>
	internal sealed class DerivedMember {
		public IPropertySymbol Property { get; set; } = null!;
		public bool IsUnique { get; set; }
		public bool IsOrderable { get; set; }

		/// <summary>Declared nullable: null rows are left out of its indexes, which are keyed by <see cref="KeyType" />.</summary>
		public bool IsOptional { get; set; }

		/// <summary>A list or array: its index maps each element to the rows holding it, and <c>WithX</c> takes one element.</summary>
		public bool IsCollection { get; set; }

		/// <summary>A collection's elements as its index reads them from the row <c>doc</c>.</summary>
		public string Elements { get; set; } = "";

		/// <summary>
		///   Its type has C# constants the generator can write into an attribute and back (not decimal, DateTime, Guid,
		///   DateTimeOffset): only then can a <c>WithoutX(value)</c> be recorded, so only then is it emitted.
		/// </summary>
		public bool HasConstants { get; set; }

		/// <summary><c>[DataCacheHasValueIndex]</c> already emits its <c>WithX()</c>; a derived one would be ambiguous.</summary>
		public bool HasExplicitHasValue { get; set; }

		/// <summary><c>[DataCacheHasNotValueIndex]</c> already emits its <c>WithoutX()</c>.</summary>
		public bool HasExplicitNoValue { get; set; }

		/// <summary>The index key: the underlying type of a nullable member, the element type of a collection.</summary>
		public ITypeSymbol KeyType { get; set; } = null!;
		public string KeyTypeName => KeyType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
		public string EqualityIndexName => Property.Name + "DerivedIndex";
		public string RangeIndexName => Property.Name + "DerivedRangeIndex";
		public string HasValueIndexName => Property.Name + "DerivedHasValueIndex";
		public string NoValueIndexName => Property.Name + "DerivedNoValueIndex";
		public string NotEqualIndexName => Property.Name + "DerivedNotEqualIndexFor";
	}

	/// <summary>The member a scalar property is queried by, or null for a type no index is derived for.</summary>
	internal static DerivedMember? DerivedScalarMember(IPropertySymbol property) {
		var keyType = UnwrapNullable(property.Type);
		if (!IsDerivableEqualityType(keyType))
			return null;
		return new DerivedMember {
			Property = property,
			// An enum has no IEquatable<T>, which a unique index asks for; a list index finds the same row.
			IsUnique = keyType.TypeKind != TypeKind.Enum && (FindAttribute(property, DataCacheUniqueName) ?? FindAttribute(property, CacheSourceNames.Unique)) is not null,
			IsOrderable = keyType.TypeKind != TypeKind.Enum && IsBuiltInComparable(keyType),
			IsOptional = IsNullableMember(property.Type),
			HasConstants = keyType.TypeKind == TypeKind.Enum
				|| keyType.SpecialType is not (SpecialType.System_Decimal or SpecialType.System_DateTime or SpecialType.None),
			HasExplicitHasValue = FindAttribute(property, AttributeNames.DataCacheHasValueIndex) is not null,
			HasExplicitNoValue = FindAttribute(property, AttributeNames.DataCacheHasNotValueIndex) is not null,
			KeyType = keyType
		};
	}

	internal static bool IsNullableMember(ITypeSymbol type)
		=> type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T || type.NullableAnnotation == NullableAnnotation.Annotated;

	/// <summary><c>long?</c> → <c>long</c>, <c>string?</c> → <c>string</c>; anything else unchanged.</summary>
	internal static ITypeSymbol UnwrapNullable(ITypeSymbol type)
		=> type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
			? nullable.TypeArguments[0]
			: type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);

	internal static bool IsDerivableEqualityType(ITypeSymbol type) {
		if (type.TypeKind == TypeKind.Enum)
			return true;
		return type.SpecialType is SpecialType.System_String or SpecialType.System_Int32 or SpecialType.System_Int64
				or SpecialType.System_Int16 or SpecialType.System_Byte or SpecialType.System_UInt32
				or SpecialType.System_UInt64 or SpecialType.System_Char or SpecialType.System_Decimal
				or SpecialType.System_Boolean or SpecialType.System_DateTime
			|| type.ToDisplayString() is "System.Guid" or "System.DateTimeOffset";
	}

	private static string DerivedForeignKeyFactoryName(string member) => "CreateDerivedForeignKeyIndex" + member;

	/// <summary>One recorded use; <paramref name="member" /> carries its window or constant (<see cref="WindowMark" />, <see cref="NotEqualMark" />).</summary>
	private static string IndexUseLine(string cache, string member, int use) {
		var window = member.Split(WindowMark);
		var notEqual = member.Split(NotEqualMark);
		return notEqual.Length == 2
			? $"[assembly: global::Prague.Core.PragueIndexUse(typeof(global::{cache}), \"{notEqual[0]}\", global::Prague.Core.DerivedIndexUse.NotEqual, {notEqual[1]})]"
			: window.Length == 2
			? $"[assembly: global::Prague.Core.PragueIndexUse(typeof(global::{cache}), \"{window[0]}\", global::Prague.Core.DerivedIndexUse.Window, {string.Join(", ", window[1].Split(WindowPart))})]"
			: $"[assembly: global::Prague.Core.PragueIndexUse(typeof(global::{cache}), \"{member}\", global::Prague.Core.DerivedIndexUse.{UseNames[use]})]";
	}

	private static string IndexUseFile(IEnumerable<string> lines) {
		var sb = new StringBuilder();
		sb.AppendLine("// <auto-generated/>");
		sb.AppendLine(OutputMarker + " DO NOT EDIT!");
		foreach (var line in lines)
			sb.AppendLine(line);
		return sb.ToString();
	}

	/// <summary>
	///   The comparison a window's key set admits a row by, as <c>[DataCacheValueIndex]</c> writes it: operators for a
	///   number, char or enum (lifted over a nullable one, so a null row is outside), the default comparer otherwise.
	/// </summary>
	private static string WindowPredicate(DerivedMember info, string[] parts) {
		var name = Escaped(info.Property.Name);
		var type = info.Property.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
			? nullable.TypeArguments[0]
			: info.Property.Type;
		var operators = type.TypeKind == TypeKind.Enum || type.SpecialType is >= SpecialType.System_Char and <= SpecialType.System_Double;
		// Only a nullable member needs the pattern: a null row is outside every window.
		var pattern = !operators && (info.Property.Type.IsReferenceType || !SymbolEqualityComparer.Default.Equals(type, info.Property.Type));
		var value = pattern ? "v" : $"doc.{name}";
		var comparer = $"global::System.Collections.Generic.Comparer<{info.KeyTypeName}>.Default.Compare";
		var conditions = new List<string>(2);
		void Add(string rangeType, string than, string literal) {
			if (rangeType == "0")
				return;
			var op = rangeType == "1" ? than : than + "=";
			var bound = $"({info.KeyTypeName})({literal})";
			conditions.Add(operators ? $"{value} {op} {bound}" : $"{comparer}({value}, {bound}) {op} 0");
		}
		Add(parts[0], ">", parts[1]);
		Add(parts[2], "<", parts[3]);
		var predicate = string.Join(" && ", conditions);
		return pattern ? $"doc.{name} is {{ }} v && {predicate}" : predicate;
	}

	/// <summary>The statement that gives <paramref name="cache" /> the index of one use; <paramref name="info" /> is unused for a foreign key.</summary>
	private static string RegistrationLine(string cache, string member, int use, DerivedMember? info) {
		// The cache's project emitted the factory: the foreign key's shape decides the index, not the use.
		if (use == UseForeignKey)
			return $"cache.Cache.TryAddDerivedIndex(\"{member}\", global::Prague.Core.DerivedIndexUse.ForeignKey, static c => global::{cache}.{DerivedForeignKeyFactoryName(member)}(c));";
		var keyType = info!.KeyTypeName;
		// WithoutX(constant): [DataCacheNoValueIndex(CompareOp.Equal, constant)]'s key set and comparison. A nullable
		// member's lifted != keeps the null rows.
		if (member.Split(NotEqualMark) is { Length: 2 } differs)
			return $"cache.Cache.TryAddDerivedNotEqual<{keyType}>(\"{differs[0]}\", ({keyType})({differs[1]}), static (key, doc) => doc.{Escaped(differs[0])} != ({keyType})({differs[1]}));";
		// A constant window: [DataCacheValueIndex]'s key set, its comparison written out.
		if (member.Split(WindowMark) is { Length: 2 } windowed) {
			var parts = windowed[1].Split(WindowPart);
			string Bound(string literal) => literal == "null" ? $"default({keyType})" : $"({keyType})({literal})";
			return $"cache.Cache.TryAddDerivedWindow<{keyType}>(\"{windowed[0]}\", (global::Prague.Core.RangeValueType){parts[0]}, {Bound(parts[1])}, (global::Prague.Core.RangeValueType){parts[2]}, {Bound(parts[3])}, static (key, doc) => {WindowPredicate(info, parts)});";
		}
		if (info.IsCollection)
			return $"cache.Cache.TryAddDerivedIndex(\"{member}\", global::Prague.Core.DerivedIndexUse.Equality, static c => c.CacheCollectionSymmetricKeyValueListIndex<{keyType}>(static (key, doc) => {info.Elements}));";
		// A nullable member's index skips null rows: its selector reads only present values.
		var value = "doc." + Escaped(member);
		var selector = !info.IsOptional ? value
			: info.Property.Type.IsValueType ? value + ".GetValueOrDefault()" : value + "!";
		var hasValue = info.Property.Type.IsValueType ? value + ".HasValue" : value + " is not null";
		if (use is UseHasValue or UseNoValue)
			return $"cache.Cache.TryAddDerivedIndex(\"{member}\", global::Prague.Core.DerivedIndexUse.{UseNames[use]}, static c => c.AddKeySetIndex(static (key, doc) => {(use == UseHasValue ? hasValue : $"!({hasValue})")}));";
		var create = (use == UseRange, info.IsUnique, info.IsOptional) switch {
			(true, _, false) => "CacheRangeIndex",
			(true, _, true) => "OptionalRangeIndex",
			(false, true, false) => "AddKeyValueIndex",
			(false, true, true) => "OptionalKeyValueIndex",
			(false, false, false) => "CacheKeyValueListIndex",
			(false, false, true) => "OptionalKeyValueListIndex"
		};
		var arguments = info.IsOptional
			? $"static (key, doc) => {selector}, static (key, doc) => {hasValue}"
			: $"static (key, doc) => {selector}";
		return $"cache.Cache.TryAddDerivedIndex(\"{member}\", global::Prague.Core.DerivedIndexUse.{UseNames[use]}, static c => c.{create}({arguments}));";
	}

	/// <summary>The module initializer that registers every line of <paramref name="registrations" />, which are grouped by cache.</summary>
	private static string RegistrationFile(string className, IReadOnlyList<(string Cache, string Line)> registrations) {
		var sb = new StringBuilder();
		sb.AppendLine("// <auto-generated/>");
		sb.AppendLine(OutputMarker + " DO NOT EDIT!");
		sb.AppendLine("#pragma warning disable CA2255 // the module initializer is the point: it runs before any cache is constructed");
		sb.AppendLine("namespace Prague.Generated {");
		sb.AppendLine($"    internal static class {className} {{");
		sb.AppendLine("        [global::System.Runtime.CompilerServices.ModuleInitializer]");
		sb.AppendLine("        internal static void Register() {");
		for (var i = 0; i < registrations.Count; i++) {
			var (cache, line) = registrations[i];
			if (i == 0 || registrations[i - 1].Cache != cache)
				sb.AppendLine($"            global::Prague.Core.DerivedIndexes<global::{cache}>.Register(static cache => {{");
			sb.AppendLine("                " + line);
			if (i == registrations.Count - 1 || registrations[i + 1].Cache != cache)
				sb.AppendLine("            });");
		}
		sb.AppendLine("        }");
		sb.AppendLine("    }");
		sb.AppendLine("}");
		return sb.ToString();
	}
}
