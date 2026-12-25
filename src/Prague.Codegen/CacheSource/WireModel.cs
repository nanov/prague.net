namespace Prague.Codegen;

using Microsoft.CodeAnalysis;

/// <summary>A member with a place in the message.</summary>
internal sealed class WireSlot {
	public WireSlot(ISymbol member, int number) {
		Member = member;
		Number = number;
		Type = member is IPropertySymbol property ? property.Type : ((IFieldSymbol)member).Type;
		TypeName = CacheSourceNames.Nullable(Type);
		Setter = member is IPropertySymbol { SetMethod: not null } settable ? settable : null;
	}

	public ISymbol Member { get; }
	public int Number { get; }
	public ITypeSymbol Type { get; }
	public string TypeName { get; }
	public string Name => Member.Name;
	public string Escaped => CacheSourceNames.Escape(Member.Name);

	/// <summary>False for a computed member: it is written for other readers and skipped here.</summary>
	public bool IsRead => Member is IFieldSymbol || Setter is not null;

	/// <summary>The member, when it is a property with a setter of any kind.</summary>
	public IPropertySymbol? Setter { get; }
}

/// <summary>A class or struct whose bytes this run writes the code for.</summary>
internal sealed class WireType {
	/// <param name="type">The type.</param>
	/// <param name="index">Its own number: <c>A.B_C</c> and <c>A_B.C</c> read the same without the dots.</param>
	public WireType(INamedTypeSymbol type, int index) {
		Type = type;
		FullName = CacheSourceNames.Full(type);
		var name = $"{FullName.Replace("global::", "").Replace("@", "").Replace('.', '_')}_{index}";
		FormatterName = name + "Formatter";
		UnionName = name + "UnionFormatter";
	}

	public INamedTypeSymbol Type { get; }
	public string FullName { get; }
	public string FormatterName { get; }

	/// <summary>By number.</summary>
	public List<WireSlot> Slots { get; set; } = new();

	/// <summary>The classes a value can be of, for a class others derive from; else empty.</summary>
	public List<(int Number, WireType Type)> Arms { get; } = new();

	public string UnionName { get; }
}

/// <summary>
///   What a topic holds of the <c>[PragueCacheSource]</c> caches: the rows, every type they hold and the types of their keys,
///   with the number of each member. A mistake is CACHE066. It does not stop the cache from being generated, so it is the only
///   error a project sees. Nothing is read, and nothing checked, in a project without Prague.Kafka.
/// </summary>
internal sealed class WireModel {
	private const string Field = "Prague.Core.PragueFieldAttribute";
	private const string Ignore = "Prague.Core.PragueIgnoreAttribute";
	private const int MaxNumber = 65535;

	private readonly Compilation _compilation;
	private readonly Func<INamedTypeSymbol, IEnumerable<INamedTypeSymbol>> _subclassesOf;
	private readonly Action<ISymbol, string, string> _report;
	private readonly Dictionary<ISymbol, WireType> _types = new(SymbolEqualityComparer.Default);
	private readonly HashSet<ISymbol> _wrong = new(SymbolEqualityComparer.Default);

	/// <param name="compilation">The project.</param>
	/// <param name="subclassesOf">The classes of this project declared directly under one.</param>
	/// <param name="report">Takes where, whose and what is wrong.</param>
	public WireModel(Compilation compilation, Func<INamedTypeSymbol, IEnumerable<INamedTypeSymbol>> subclassesOf,
		Action<ISymbol, string, string> report) {
		_compilation = compilation;
		_subclassesOf = subclassesOf;
		_report = report;
	}

	/// <summary>What can be written as it stands.</summary>
	public IEnumerable<WireType> Types => _types.Values.Where(t => !_wrong.Contains(t.Type) && t.Arms.All(a => !_wrong.Contains(a.Type.Type)));

	/// <summary>
	///   Adds a type and everything it holds, reporting a mistake of another project's type at <paramref name="holder" />. A type
	///   left out would not fail: MessagePack writes it by reflection, by name.
	/// </summary>
	public void Add(ITypeSymbol type, ISymbol holder) {
		if (type is IArrayTypeSymbol array)
			Add(array.ElementType, holder);
		if (type is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct or TypeKind.Interface } named)
			return;
		if (named.IsTupleType)
			foreach (var element in named.TupleElements)
				Add(element.Type, holder);
		else if (CacheSourceNames.IsSystem(named) || named.IsGenericType && named.ContainingAssembly?.Name == "Prague.Primitives")
			foreach (var argument in named.TypeArguments) // a nullable, a pair, a PragueList
				Add(argument, holder);
		else if (named.TypeKind != TypeKind.Interface)
			AddModel(named, holder);
	}

	private void AddModel(INamedTypeSymbol type, ISymbol holder) {
		if (_types.ContainsKey(type) || _wrong.Contains(type) || Has(type, "MessagePackFormatterAttribute"))
			return; // the last: it writes itself
		var own = SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, _compilation.Assembly);
		if (!own) {
			if (Has(type, "MessagePackObjectAttribute") || !References(type, "Prague.Attributes") && !References(type, "Prague.Primitives"))
				return; // written by that project's own rules, praguec's output for one, or by a formatter the service adds
			if (type.TypeKind == TypeKind.Class) {
				// A row is written by the project that completes it.
				if (!References(type, "Prague.Kafka") || !Members(type).Any(static m => Find(m, Field) is not null) && !Unions(type).Any())
					Wrong(type, holder, $"holds {type.Name} of {type.ContainingAssembly.Name}, which has no numbers for a topic. Add [PragueField(1)], [PragueField(2)] and so on there, in a project that references Prague.Kafka.");
				return;
			}
		}
		var result = new WireType(type, _types.Count);
		_types[type] = result;
		result.Slots = ReadSlots(type, own ? null : holder);
		foreach (var slot in result.Slots)
			Add(slot.Type, own ? slot.Member : holder);
		if (own && type.TypeKind == TypeKind.Class)
			AddArms(result);
	}

	private static bool References(INamedTypeSymbol type, string assembly)
		=> type.ContainingModule.ReferencedAssemblies.Any(a => a.Name == assembly);

	private List<WireSlot> ReadSlots(INamedTypeSymbol type, ISymbol? holder) {
		var slots = new List<WireSlot>();
		void Bad(ISymbol member, string why) => Wrong(type, holder ?? (member.Locations.Any(static l => l.IsInSource) ? member : type), why, $"{type.Name}.{member.Name}");

		if (new[] { "MessagePackObjectAttribute", "UnionTagAttribute", "UnionAttribute" }.Any(a => Has(type, a))) {
			Wrong(type, holder ?? type, "has MessagePack attributes, which a PragueCacheSource does not use. Remove them and number the members with [PragueField(n)], from 1: [Key(0)] becomes [PragueField(1)].", type.Name);
			return slots;
		}
		if (type.IsGenericType || !_compilation.IsSymbolAccessibleWithin(type, _compilation.Assembly)) {
			Wrong(type, holder ?? type, type.IsGenericType ? "is generic, so Prague cannot write it to a topic. Use a type of its own." : "is private, so Prague cannot write it to a topic. Make it internal or public.", type.Name);
			return slots;
		}
		foreach (var member in Members(type)) {
			if (new[] { "KeyAttribute", "MessagePackFormatterAttribute" }.FirstOrDefault(a => Has(member, a)) is { } foreign) {
				Bad(member, $"has [{foreign.Replace("Attribute", "")}], which a PragueCacheSource does not use. Number it with [PragueField(n)], from 1.");
				continue;
			}
			var field = Find(member, Field);
			var ignored = Find(member, Ignore) is not null;
			// Asked of the member itself, as the code that reads the headers does.
			var enriched = (CacheGenerator.FindAttribute(member, CacheSourceNames.Header) ?? CacheGenerator.FindAttribute(member, CacheSourceNames.FromTimestamp)) is not null;
			if (field is null) {
				if (!IsStored(member) || ignored)
					continue;
				if (!enriched)
					Bad(member, "needs a number, such as [PragueField(1)], or [PragueIgnore] to stay off the topic.");
				else if (!type.IsAbstract && !IsEnriched(type, member))
					Bad(member, "is not a member of a cache's own row, the only class filled from headers and the timestamp. Give it a number, such as [PragueField(1)].");
				continue;
			}
			var number = field.ConstructorArguments.FirstOrDefault().Value as int? ?? 0;
			if (ignored)
				Bad(member, "has both [PragueField] and [PragueIgnore].");
			else if (number is < 1 or > MaxNumber)
				Bad(member, $"has the number {number}. Numbers go from 1 to {MaxNumber}.");
			else if (slots.FirstOrDefault(s => s.Number == number) is { } taken)
				Bad(member, $"has the number {number}, which is {taken.Name}'s.");
			else if (member is IPropertySymbol { SetMethod: null } getter && Overridden(getter).Any(static p => p.SetMethod is not null))
				Bad(member, "overrides a property that is set, with only a getter, so a copy would lose its value. Give it init too.");
			else {
				var slot = new WireSlot(member, number);
				// A private setter in another project's class cannot be told from none.
				var foreignClass = type.TypeKind == TypeKind.Class && !SymbolEqualityComparer.Default.Equals(member.ContainingAssembly, _compilation.Assembly);
				if (member is IFieldSymbol { IsReadOnly: true } || !slot.IsRead && (IsStored(member) || foreignClass))
					Bad(member, "cannot be set when a message is read. Make it a property with init.");
				else if (slot.Setter is { ContainingType: { IsGenericType: true, ContainingType.IsGenericType: true } })
					Bad(member, "is declared in a generic class inside another. Move that class out.");
				else
					slots.Add(slot);
			}
		}
		if (type.TypeKind == TypeKind.Struct)
			foreach (var hidden in type.GetMembers().OfType<IFieldSymbol>()) {
				if (hidden.IsStatic || hidden.DeclaredAccessibility == Accessibility.Public)
					continue;
				ISymbol at = type.GetMembers().OfType<IPropertySymbol>().FirstOrDefault(p => IsBackingField(hidden, p)) ?? (ISymbol)hidden;
				if (holder is not null && at.Name.EndsWith(">k__BackingField", StringComparison.Ordinal))
					continue; // of a property that is not public, which a compiled project hides: its own build has checked it
				if (at is not IPropertySymbol { DeclaredAccessibility: Accessibility.Public } && Find(at, Ignore) is null)
					Bad(at, "is not public, so a topic would lose it. Make it a public property with a number, or add [PragueIgnore].");
			}
		slots.Sort(static (a, b) => a.Number.CompareTo(b.Number));
		return slots;
	}

	/// <summary>A row is filled as what its cache holds: by that class's own members, whichever derived class it is of.</summary>
	private static bool IsEnriched(INamedTypeSymbol type, ISymbol member) {
		for (var cache = type; cache is not null; cache = cache.BaseType)
			if (CacheGenerator.FindAttribute(cache, CacheSourceNames.Source) is not null && IsOrDerivesFrom(cache, member.ContainingType))
				return true;
		return false;
	}

	private static IEnumerable<IPropertySymbol> Overridden(IPropertySymbol property) {
		for (var at = property.OverriddenProperty; at is not null; at = at.OverriddenProperty)
			yield return at;
	}

	private static bool IsOrDerivesFrom(INamedTypeSymbol? type, INamedTypeSymbol other) {
		for (; type is not null; type = type.BaseType)
			if (SymbolEqualityComparer.Default.Equals(type, other))
				return true;
		return false;
	}

	private void AddArms(WireType type) {
		var row = type.Type;
		var classes = new List<INamedTypeSymbol>();
		void Collect(INamedTypeSymbol c) {
			if (!c.IsAbstract)
				classes.Add(c);
			foreach (var subclass in _subclassesOf(c))
				Collect(subclass);
		}
		Collect(row);
		var tags = Unions(row).ToList();
		if (tags.Count == 0 && classes.All(c => SymbolEqualityComparer.Default.Equals(c, row)))
			return;
		foreach (var c in classes)
			AddModel(c, c);
		foreach (var (tagged, number) in tags) {
			if (!classes.Any(c => SymbolEqualityComparer.Default.Equals(c, tagged)))
				Wrong(row, row, $"has [PragueUnion<{tagged.Name}>], but {tagged.Name} is not a class derived from it that a member can hold.");
			else if (number < 0 || tags.Count(t => t.Number == number) > 1)
				Wrong(row, row, number < 0 ? $"has [PragueUnion<{tagged.Name}>] with the number {number}. Numbers go from 0." : $"has the number {number} on more than one [PragueUnion].");
			else if (tags.Count(t => SymbolEqualityComparer.Default.Equals(t.Type, tagged)) > 1)
				Wrong(row, row, $"has more than one [PragueUnion<{tagged.Name}>].");
			else if (_types.TryGetValue(tagged, out var arm))
				type.Arms.Add((number, arm));
			else
				Wrong(row, row, $"has [PragueUnion<{tagged.Name}>], but {tagged.Name} has a formatter of its own, which a union cannot use. Remove [MessagePackFormatter] and number its members.");
		}
		foreach (var missing in classes.Where(c => !tags.Any(t => SymbolEqualityComparer.Default.Equals(t.Type, c))))
			Wrong(row, row, $"can hold a {missing.Name}, so it needs [PragueUnion<{missing.Name}>(n)], the number that names the class in a message.");
	}

	private static IEnumerable<(ITypeSymbol Type, int Number)> Unions(INamedTypeSymbol type)
		=> type.GetAttributes().Where(static a => a.AttributeClass is { Name: "PragueUnionAttribute", TypeArguments.Length: 1 } c && c.ContainingNamespace.ToDisplayString() == "Prague.Core")
			.Select(static a => (a.AttributeClass!.TypeArguments[0], a.ConstructorArguments.FirstOrDefault().Value as int? ?? -1));

	private void Wrong(INamedTypeSymbol type, ISymbol at, string why, string? name = null) {
		_wrong.Add(type);
		_report(at, name ?? (at.ContainingType is { } owner && at is not INamedTypeSymbol ? $"{owner.Name}.{at.Name}" : at.Name), why);
	}

	/// <summary>The public properties and fields, a base class's first; an override replaces what it overrides.</summary>
	private static List<ISymbol> Members(INamedTypeSymbol type) {
		var members = new List<ISymbol>();
		var hierarchy = new Stack<INamedTypeSymbol>();
		for (var t = type; t is { SpecialType: not (SpecialType.System_Object or SpecialType.System_ValueType) }; t = t.BaseType)
			hierarchy.Push(t);
		foreach (var declaring in hierarchy)
			foreach (var member in declaring.GetMembers()) {
				if (member.IsStatic || member.IsImplicitlyDeclared && member is not IPropertySymbol || member.DeclaredAccessibility != Accessibility.Public || member.Name.StartsWith("__", StringComparison.Ordinal)
				    || member is not (IFieldSymbol or IPropertySymbol { IsIndexer: false, GetMethod: not null, ExplicitInterfaceImplementations.IsEmpty: true }))
					continue;
				var replaced = members.FindIndex(m => m.Name == member.Name);
				if (replaced < 0)
					members.Add(member);
				else
					members[replaced] = member;
			}
		return members;
	}

	private static bool IsStored(ISymbol member)
		=> member is IFieldSymbol || member is IPropertySymbol property && (property.SetMethod is not null || property.ContainingType.GetMembers().OfType<IFieldSymbol>()
			.Any(f => IsBackingField(f, property)));

	/// <summary>By name too: a compiled project keeps a struct's fields but not whose they are.</summary>
	private static bool IsBackingField(IFieldSymbol field, IPropertySymbol property)
		=> SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, property) || field.Name == $"<{property.Name}>k__BackingField";

	private static AttributeData? Find(ISymbol member, string attribute) {
		for (var at = member; at is not null; at = (at as IPropertySymbol)?.OverriddenProperty)
			if (CacheGenerator.FindAttribute(at, attribute) is { } found)
				return found;
		return null;
	}

	private static bool Has(ISymbol symbol, string messagePackAttribute)
		=> symbol.GetAttributes().Any(a => a.AttributeClass is { } c && c.Name == messagePackAttribute && c.ContainingNamespace.ToDisplayString() == "MessagePack");
}
