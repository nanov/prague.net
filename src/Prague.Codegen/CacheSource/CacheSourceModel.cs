namespace Prague.Codegen;

using Microsoft.CodeAnalysis;

/// <summary>What a member's value is, which decides how it is compared, copied and edited.</summary>
internal enum ValueShape {
	/// <summary>A value of its own: a scalar, a string, an enum, a struct, an immutable class of .NET's.</summary>
	Plain,

	/// <summary>A <c>PragueList&lt;T&gt;</c>.</summary>
	List,

	/// <summary>A <c>PragueArray&lt;T&gt;</c>.</summary>
	Array,

	/// <summary>A class compared member by member: a generated row, or any other <c>ICacheEquatable</c>.</summary>
	Row
}

/// <summary>A property of a row, its own or a base class's.</summary>
internal sealed class SourceMember {
	public SourceMember(IPropertySymbol property) {
		Property = property;
		TypeName = CacheSourceNames.Nullable(property.Type);
		Escaped = CacheSourceNames.Escape(property.Name);
		IsStored = property.SetMethod is not null || property.ContainingType.GetMembers().OfType<IFieldSymbol>()
			.Any(f => SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, property));
	}

	public IPropertySymbol Property { get; }
	public string Name => Property.Name;
	public string Escaped { get; }
	public ITypeSymbol Type => Property.Type;

	/// <summary>The type as C# writes it, from <c>global::</c>, with its nullability.</summary>
	public string TypeName { get; }

	/// <summary>It holds a value; a computed property repeats others.</summary>
	public bool IsStored { get; }

	/// <summary>It has a setter of any kind, so an update can write it.</summary>
	public bool IsSettable => Property.SetMethod is not null;

	public bool Has(string attribute) => CacheGenerator.FindAttribute(Property, attribute) is not null;
	public AttributeData? Attribute(string attribute) => CacheGenerator.FindAttribute(Property, attribute);
}

/// <summary>A class this run writes the other half of: a cache's row, or a class a row holds.</summary>
internal sealed class SourceRow {
	public SourceRow(INamedTypeSymbol type) {
		Type = type;
		FullName = CacheSourceNames.Full(type);
		var own = new List<INamedTypeSymbol>();
		for (var t = type; t is { SpecialType: not SpecialType.System_Object }; t = t.BaseType)
			own.Add(t);
		own.Reverse(); // a base class's members first
		var members = new Dictionary<string, SourceMember>(StringComparer.Ordinal);
		var order = new List<string>();
		foreach (var declaring in own)
			foreach (var property in declaring.GetMembers().OfType<IPropertySymbol>())
				if (!property.IsStatic && !property.IsIndexer && property.GetMethod is not null && property.ExplicitInterfaceImplementations.IsEmpty
				    && property.DeclaredAccessibility == Accessibility.Public) {
					if (!members.ContainsKey(property.Name))
						order.Add(property.Name);
					members[property.Name] = new SourceMember(property); // an override or a `new` member replaces
				}
		Members = order.ConvertAll(name => members[name]);
	}

	public INamedTypeSymbol Type { get; }
	public string Name => Type.Name;
	public string FullName { get; }
	public List<SourceMember> Members { get; }
	public IEnumerable<SourceMember> Stored => Members.Where(static m => m.IsStored);

	/// <summary>The rows declared directly under this one, which a value of this type can turn out to be.</summary>
	public List<SourceRow> Subclasses { get; } = new();

	/// <summary>The nearest base class that is a row too.</summary>
	public SourceRow? Base { get; set; }

	/// <summary>The class that edits this one, <c>OrderUpdate</c>; null when no cache its service writes reaches it.</summary>
	public string? UpdateName { get; set; }

	/// <summary>It or a class derived from it has an update, so a write asks it for open edits.</summary>
	public bool TakesEdits => UpdateName is not null || Subclasses.Any(static s => s.TakesEdits);

	public string? UpdateFullName => UpdateName is null ? null : CacheSourceNames.Prefix(Type) + UpdateName;

	/// <summary>It can be created without arguments.</summary>
	public bool HasDefaultConstructor => Type.IsRecord
		? Type.InstanceConstructors.Any(static c => IsUsable(c))
		: Type.InstanceConstructors.All(static c => c.IsImplicitlyDeclared) || Type.InstanceConstructors.Any(static c => IsUsable(c));

	private static bool IsUsable(IMethodSymbol constructor) => constructor.Parameters.IsEmpty && constructor.DeclaredAccessibility != Accessibility.Private;

	public string Access => Type.DeclaredAccessibility == Accessibility.Public ? "public" : "internal";
}

/// <summary>The other side of a foreign key: a cache of this run, or one a referenced project generated.</summary>
internal sealed class CacheReference {
	public CacheReference(INamedTypeSymbol row, IPropertySymbol key, AttributeData source) {
		Row = row;
		KeyType = key.Type;
		var name = CacheSourceNames.Named(source, "CacheName") as string;
		CacheName = string.IsNullOrEmpty(name) ? row.Name + "Cache" : name!;
	}

	public INamedTypeSymbol Row { get; }
	public ITypeSymbol KeyType { get; }
	public string CacheName { get; }
	public string FullName => CacheSourceNames.Prefix(Row) + CacheName;
	public string RowName => CacheSourceNames.Full(Row);
	public string KeyName => CacheSourceNames.Nullable(KeyType);
	/// <summary>The field a joining cache keeps it in, with the namespace: two tables can share a name.</summary>
	public string FieldName => "Joined" + FullName.Replace("global::", "").Replace("@", "").Replace('.', '_');
}

/// <summary>A foreign key: the member that holds it and the cache whose key it is.</summary>
internal sealed class SourceForeignKey {
	public SourceForeignKey(SourceCache holder, SourceMember member, CacheReference target) {
		Holder = holder;
		Member = member;
		Target = target;
		IsList = CacheSourceNames.ShapeOfCollection(member.Type) is not ValueShape.Plain;
		IsWholeKey = member == holder.Key;
		IsUnique = !IsList && (IsWholeKey || member.Has(CacheSourceNames.Unique));
		var stem = member.Name;
		foreach (var suffix in new[] { "Ids", "Id", "Keys", "Key" })
			if (stem.Length > suffix.Length && stem.EndsWith(suffix, StringComparison.Ordinal)) {
				stem = stem.Substring(0, stem.Length - suffix.Length);
				break;
			}
		LinkName = stem;
	}

	public SourceCache Holder { get; }
	public SourceMember Member { get; }
	public CacheReference Target { get; }
	public bool IsList { get; }

	/// <summary>The foreign key is its row's own key too, so the join needs no index.</summary>
	public bool IsWholeKey { get; }

	/// <summary>At most one row holds each value.</summary>
	public bool IsUnique { get; }

	/// <summary><c>Buyer</c> for <c>BuyerId</c>: what a join's slot is called where the table's name does not tell two links apart.</summary>
	public string LinkName { get; set; }

	/// <summary>Another foreign key of the row links to the same table, or the row links to its own.</summary>
	public bool NeedsLink { get; set; }

	/// <summary>The other table links back, so from there both directions of joins lead to this row's table.</summary>
	public bool NeedsReverseLink { get; set; }

	/// <summary>What tells its join methods from those of another foreign key to the same table.</summary>
	public string MethodSuffix { get; set; } = "";

	/// <summary>The value an index reads, of the target key's type.</summary>
	public string Value(string row) {
		var value = $"{row}.{Member.Escaped}";
		return SymbolEqualityComparer.Default.Equals(Member.Type, Target.KeyType) ? value : $"({Target.KeyName}){value}";
	}
}

/// <summary>A <c>[PragueCacheSource]</c> class and the cache it becomes.</summary>
internal sealed class SourceCache {
	public SourceCache(SourceRow row, SourceMember key, AttributeData attribute) {
		Row = row;
		Key = key;
		Reference = new CacheReference(row.Type, key.Property, attribute);
		var topic = CacheSourceNames.Named(attribute, "Topic") as string;
		Topic = string.IsNullOrEmpty(topic) ? "Cache." + row.Name : topic!;
		IsProducible = CacheSourceNames.Named(attribute, "Producible") is not false;
	}

	public SourceRow Row { get; }
	public SourceMember Key { get; }
	public CacheReference Reference { get; }
	public string Topic { get; }
	public bool IsProducible { get; }
	public List<SourceForeignKey> ForeignKeys { get; } = new();

	/// <summary>The joins a query of this cache can make: its own foreign keys, then those of other rows that name it.</summary>
	public List<SourceJoin> Joins { get; } = new();
}

/// <summary>A foreign key seen from one of its two sides.</summary>
internal sealed class SourceJoin {
	public SourceJoin(SourceForeignKey key, bool reverse) {
		Key = key;
		Name = (reverse ? key.Holder.Reference : key.Target).Row.Name + (reverse && key.NeedsReverseLink ? "By" + key.Member.Name : key.MethodSuffix);
		IsReverse = reverse;
		Other = reverse ? key.Holder.Reference : key.Target;
	}

	public SourceForeignKey Key { get; }

	/// <summary>From the row the key names to the rows that hold it.</summary>
	public bool IsReverse { get; }

	public CacheReference Other { get; }
	public string Name { get; }

	/// <summary>The type that names the join's slot after the link, or null where the table's name does.</summary>
	public string? Link => Key.NeedsLink || IsReverse && Key.NeedsReverseLink ? $"{Key.Holder.Reference.FullName}.{(IsReverse ? "ReverseLinks" : "Links")}.{CacheSourceNames.Escape(Key.LinkName)}" : null;
}

/// <summary>Names of types and attributes, as the cache sources and their output write them.</summary>
internal static class CacheSourceNames {
	public const string Source = "Prague.Core.PragueCacheSourceAttribute";
	public const string Key = "Prague.Core.PragueCacheKeyAttribute";
	public const string Unique = "Prague.Core.PragueCacheUniqueAttribute";
	public const string Index = "Prague.Core.PragueCacheIndexAttribute";
	public const string ForeignKey = "Prague.Core.PragueCacheForeignKeyAttribute<TRow>";
	public const string IgnoreEquality = "Prague.Core.PragueCacheIgnoreEqualityAttribute";
	public const string Header = "Prague.Core.PragueCacheHeaderAttribute";
	public const string FromTimestamp = "Prague.Core.PragueCacheFromTimestampAttribute";

	private static readonly SymbolDisplayFormat s_nullable = SymbolDisplayFormat.FullyQualifiedFormat
		.AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

	/// <summary>The type from <c>global::</c>, without the nullability of references.</summary>
	public static string Full(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

	/// <summary>The type from <c>global::</c>, <c>string?</c> kept apart from <c>string</c>.</summary>
	public static string Nullable(ITypeSymbol type) => type.ToDisplayString(s_nullable);

	/// <summary><c>global::Shop.</c>, the namespace of <paramref name="type" /> with its dot.</summary>
	public static string Prefix(INamedTypeSymbol type)
		=> type.ContainingNamespace.IsGlobalNamespace ? "global::" : type.ContainingNamespace.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ".";

	public static string Escape(string name)
		=> Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetKeywordKind(name) != Microsoft.CodeAnalysis.CSharp.SyntaxKind.None ? "@" + name : name;

	public static bool IsSystem(INamedTypeSymbol type)
		=> type.ContainingNamespace?.ToDisplayString() is { } ns && (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal));

	/// <summary>
	///   A method <paramref name="name" />(row, value) that calls the setter of <paramref name="property" />, <c>init</c> or
	///   private too. An accessor of a generic class's member has to stand in a class with the same type parameters: that one
	///   is in <paramref name="holder" />, for a place inside no other generic class, or empty.
	/// </summary>
	public static string SetterAccessor(IPropertySymbol property, string name, string holderName, out string holder) {
		var declaring = property.ContainingType;
		var by = declaring.IsValueType ? "ref " : "";
		string Extern(string access, string method, IPropertySymbol p)
			=> $"[global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = \"{p.SetMethod!.MetadataName}\")]\n"
			   + $"{access} static extern void {method}({by}{Nullable(p.ContainingType)} row, {Nullable(p.Type)} value);\n";
		holder = "";
		if (!declaring.IsGenericType)
			return Extern("private", name, property);
		var parameters = string.Join(", ", declaring.TypeParameters.Select(static p => Escape(p.Name)));
		holder = $"static class {holderName}<{parameters}>{string.Concat(declaring.TypeParameters.Select(Constraints))}\n{{\n{Extern("internal", "Set", property.OriginalDefinition)}}}\n";
		return $"private static void {name}({by}{Nullable(declaring)} row, {Nullable(property.Type)} value) => {holderName}<{string.Join(", ", declaring.TypeArguments.Select(Nullable))}>.Set({by}row, value);\n";
	}

	private static string Constraints(ITypeParameterSymbol parameter) {
		var constraints = new List<string>();
		if (parameter.HasUnmanagedTypeConstraint)
			constraints.Add("unmanaged");
		else if (parameter.HasValueTypeConstraint)
			constraints.Add("struct");
		else if (parameter.HasReferenceTypeConstraint)
			constraints.Add(parameter.ReferenceTypeConstraintNullableAnnotation == NullableAnnotation.Annotated ? "class?" : "class");
		else if (parameter.HasNotNullConstraint)
			constraints.Add("notnull");
		constraints.AddRange(parameter.ConstraintTypes.Select(Nullable));
		if (parameter.HasConstructorConstraint && !parameter.HasValueTypeConstraint)
			constraints.Add("new()");
		return constraints.Count == 0 ? "" : $" where {Escape(parameter.Name)} : {string.Join(", ", constraints)}";
	}

	public static object? Named(AttributeData attribute, string name)
		=> attribute.NamedArguments.FirstOrDefault(a => a.Key == name).Value.Value;

	/// <summary><c>T?</c> as <c>T</c>, for values and references.</summary>
	public static ITypeSymbol Unwrap(ITypeSymbol type) => CacheGenerator.UnwrapNullable(type);

	public static bool IsOptional(ITypeSymbol type) => CacheGenerator.IsNullableMember(type);

	/// <summary><see cref="ValueShape.List" /> or <see cref="ValueShape.Array" /> for Prague's collections, optional or not; else plain.</summary>
	public static ValueShape ShapeOfCollection(ITypeSymbol type)
		=> Unwrap(type) is INamedTypeSymbol { TypeArguments.Length: 1, Name: "PragueList" or "PragueArray" } named
		   && named.ContainingNamespace?.ToDisplayString() == "Prague.Core"
			? named.Name == "PragueList" ? ValueShape.List : ValueShape.Array
			: ValueShape.Plain;

	/// <summary>The element of a Prague collection.</summary>
	public static ITypeSymbol ElementOf(ITypeSymbol collection) => ((INamedTypeSymbol)Unwrap(collection)).TypeArguments[0];

	/// <summary>A class that says itself when two of it are equal: a row, generated here or in a referenced project.</summary>
	public static bool IsCacheEquatable(ITypeSymbol type)
		=> type.AllInterfaces.Any(i => i.Name == "ICacheEquatable" && i.TypeArguments.Length == 1 && i.ContainingNamespace.ToDisplayString() == "Prague.Core"
		                              && SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], type));
}
