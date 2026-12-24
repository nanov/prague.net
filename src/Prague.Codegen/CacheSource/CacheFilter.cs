namespace Prague.Codegen;

using Microsoft.CodeAnalysis;

/// <summary>
///   A member the queries of a cache narrow by: <c>WithX</c> and <c>WithoutX</c>. Its index is explicit
///   (<c>[PragueCacheIndex]</c>), a foreign key's, or derived: built only when some query in the executable uses it. A derived
///   filter's names and index types are what CacheGenerator.IndexRegistrations.cs registers, so both read
///   <see cref="CacheGenerator.DerivedMember" />.
/// </summary>
internal sealed class CacheFilter {
	public string Name { get; private set; } = "";

	/// <summary>What a query passes: never nullable, a list's element.</summary>
	public string Key { get; private set; } = "";

	public bool IsText { get; private set; }
	public bool IsList { get; private set; }
	public bool IsOptional { get; private set; }
	public bool IsUnique { get; private set; }

	/// <summary>It has a range index.</summary>
	public bool IsOrdered { get; private set; }

	/// <summary>Its values can be C# constants, which <c>WithoutX(value)</c> needs.</summary>
	public bool HasConstants { get; private set; }

	public bool IsExplicit { get; private set; }
	public SourceForeignKey? ForeignKey { get; private set; }

	/// <summary>Its index comes from the calls of the executable.</summary>
	public bool IsDerived => !IsExplicit && ForeignKey is null;

	private string _member = "";
	private bool _isStruct;

	/// <summary>The filters of a cache, in the row's order. The key has <c>WithKey</c>, over the store itself.</summary>
	public static List<CacheFilter> Of(SourceCache cache, CacheSourceReader reader) {
		var filters = new List<CacheFilter>();
		foreach (var member in cache.Row.Members)
			if (Of(cache, member, reader) is { } filter)
				filters.Add(filter);
		return filters;
	}

	private static CacheFilter? Of(SourceCache cache, SourceMember member, CacheSourceReader reader) {
		var index = member.Attribute(CacheSourceNames.Index);
		var isKey = member == cache.Key;
		if (!isKey && cache.ForeignKeys.FirstOrDefault(k => k.Member == member) is { } key) {
			if (index is not null)
				reader.ReportMember(cache, member, "PragueCacheIndex", "it is a foreign key, whose index already serves its filters and joins. Remove [PragueCacheIndex].");
			return new CacheFilter { Name = member.Name, Key = key.Target.KeyName, IsList = key.IsList, IsUnique = key.IsUnique, ForeignKey = key };
		}
		var range = index is not null && CacheSourceNames.Named(index, "Range") is true;
		if (isKey && !range) {
			if (index is not null)
				reader.ReportMember(cache, member, "PragueCacheIndex", "it is the key, which WithKey already finds. Only Range = true adds something.");
			return null;
		}
		var list = CacheSourceNames.ShapeOfCollection(member.Type) is not ValueShape.Plain;
		var type = list ? CacheSourceNames.ElementOf(member.Type) : CacheSourceNames.Unwrap(member.Type);
		var filter = new CacheFilter {
			Name = member.Name,
			Key = CacheSourceNames.Full(type),
			IsText = type.SpecialType == SpecialType.System_String,
			IsList = list,
			IsOptional = CacheSourceNames.IsOptional(member.Type),
			_member = "row." + member.Escaped,
			_isStruct = member.Type.IsValueType
		};
		if (!list && member.Has(CacheSourceNames.Unique) && !type.AllInterfaces.Any(i => i is { Name: "IEquatable", TypeArguments.Length: 1 } && SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], type))) {
			reader.ReportMember(cache, member, "PragueCacheUnique", $"a unique index needs a type that implements IEquatable<T>, and {CacheSourceNames.Nullable(type)} does not.");
			return null;
		}
		if (index is not null) {
			var why = range && list ? "a list has no order to keep."
				: range && (type.TypeKind == TypeKind.Enum || !type.AllInterfaces.Any(static i => i.OriginalDefinition.ToDisplayString() == "System.IComparable<T>")) ? "its type does not implement IComparable<T>."
				: list && CacheSourceNames.IsOptional(type) ? "its elements can be null."
				: type.TypeKind is not (TypeKind.Enum or TypeKind.Struct) && !filter.IsText ? "only a value or a string can be looked up."
				: null;
			if (why is not null) {
				reader.ReportMember(cache, member, "PragueCacheIndex", why);
				return null;
			}
			filter.IsExplicit = true;
			filter.IsOrdered = range;
			filter.IsUnique = !range && !list && member.Has(CacheSourceNames.Unique);
			return filter;
		}
		if (list) // each element finds the rows that hold it
			return !CacheSourceNames.IsOptional(type) && CacheGenerator.IsDerivableEqualityType(type) ? filter : null;
		if (CacheGenerator.DerivedScalarMember(member.Property) is not { } derived)
			return null;
		filter.IsUnique = derived.IsUnique;
		filter.IsOrdered = derived.IsOrderable;
		filter.HasConstants = derived.HasConstants;
		return filter;
	}

	public string IndexType(string use) => use switch {
		"Range" => $"CacheRangeIndex<$Key, $Row, {Key}>",
		"Equality" when IsList => $"CacheCollectionSymmetricKeyValueListIndex<$Key, $Row, {Key}>",
		"Equality" when IsUnique => $"CacheUniqueIndex<$Key, $Row, {Key}>",
		"Equality" => $"CacheKeyValueListIndex<$Key, $Row, {Key}>",
		_ => "CacheKeySetIndex<$Key, $Row>"
	};

	/// <summary>What an equality filter looks a value up in: a list's index is a pair, whose forward half goes from an element to its rows.</summary>
	public string Lookup(string index) => IsList ? index + ".Forward" : index;

	/// <summary>The kind an explicit index is reported as.</summary>
	public string Kind => IsOrdered ? "Range" : IsUnique ? "Unique" : "Many";

	/// <summary>The call on the store that builds an explicit index. A null is in no index over an optional member.</summary>
	public string Create() {
		if (IsList)
			return $"Cache.CacheCollectionSymmetricKeyValueListIndex<{Key}>(static (_, row) => PragueCollectionsMarshal.AsArray({_member}{(IsOptional ? ".GetValueOrDefault()" : "")}))";
		if (!IsOptional)
			return $"Cache.{(IsOrdered ? "CacheRangeIndex" : IsUnique ? "AddKeyValueIndex" : "CacheKeyValueListIndex")}(static (_, row) => {_member})";
		var factory = IsOrdered ? "OptionalRangeIndex" : IsUnique ? "OptionalKeyValueIndex" : "OptionalKeyValueListIndex";
		return $"Cache.{factory}(static (_, row) => {_member}{(_isStruct ? ".GetValueOrDefault()" : "!")}, static (_, row) => {_member} is not null)";
	}

	/// <summary>The type of a foreign key's index and the call that builds it. Both directions of a join read it, so it knows each row's key too.</summary>
	public (string Type, string Create) ForeignKeyIndex() {
		var key = ForeignKey!;
		if (IsList)
			return ($"CacheCollectionSymmetricKeyValueListIndex<$Key, $Row, {Key}>",
				$"CacheCollectionSymmetricKeyValueListIndex<{Key}>(static (_, row) => PragueCollectionsMarshal.AsArray(row.{key.Member.Escaped}{(CacheSourceNames.IsOptional(key.Member.Type) ? ".GetValueOrDefault()" : "")}))");
		return IsUnique
			? ($"CacheSymmetricUniqueIndex<$Key, $Row, {Key}>", $"AddSymmetricKeyValueIndex(static (_, row) => {key.Value("row")})")
			: ($"CacheSymmetricKeyValueListIndex<$Key, $Row, {Key}>", $"CacheSymmetricKeyValueListIndex(static (_, row) => {key.Value("row")})");
	}
}
