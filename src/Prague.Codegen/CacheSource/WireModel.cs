namespace Prague.Codegen;

using Microsoft.CodeAnalysis;

/// <summary>A member with a place in the message.</summary>
internal sealed class WireSlot {
	public WireSlot(ISymbol member, int number) {
		Member = member;
		Number = number;
		Type = member is IPropertySymbol property ? property.Type : ((IFieldSymbol)member).Type;
		TypeName = CacheSourceNames.Nullable(Type);
	}

	public ISymbol Member { get; }
	public int Number { get; }
	public ITypeSymbol Type { get; }
	public string TypeName { get; }
	public string Name => Member.Name;
	public string Escaped => CacheSourceNames.Escape(Member.Name);

	/// <summary>False for a computed member: it is written for other readers and skipped here.</summary>
	public bool IsRead => Member is IFieldSymbol or IPropertySymbol { SetMethod: not null };
}

/// <summary>A class or struct whose bytes this run writes the code for.</summary>
internal sealed class WireType {
	public WireType(INamedTypeSymbol type) {
		Type = type;
		FullName = CacheSourceNames.Full(type);
		FormatterName = FullName.Replace("global::", "").Replace("@", "").Replace('.', '_') + "Formatter";
	}

	public INamedTypeSymbol Type { get; }
	public string FullName { get; }
	public string FormatterName { get; }

	/// <summary>By number.</summary>
	public List<WireSlot> Slots { get; set; } = new();

	/// <summary>The classes a value can be of, for a class others derive from; else empty.</summary>
	public List<(int Number, WireType Type)> Arms { get; } = new();

	public string UnionName => FormatterName.Substring(0, FormatterName.Length - "Formatter".Length) + "UnionFormatter";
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
	private readonly Action<ISymbol, string, string> _report;
	private readonly Dictionary<ISymbol, WireType> _types = new(SymbolEqualityComparer.Default);
	private readonly HashSet<ISymbol> _wrong = new(SymbolEqualityComparer.Default);

	public WireModel(Compilation compilation, Action<ISymbol, string, string> report) {
		_compilation = compilation;
		_report = report;
	}

	/// <summary>What can be written as it stands.</summary>
	public IEnumerable<WireType> Types => _types.Values.Where(t => !_wrong.Contains(t.Type) && t.Arms.All(a => !_wrong.Contains(a.Type.Type)));

	/// <summary>Adds the classes of a hierarchy after each of them is known by itself.</summary>
	public void AddRows(IReadOnlyCollection<SourceRow> rows) {
		foreach (var row in rows)
			Add(row.Type, row.Type);
		foreach (var row in rows)
			if (row.Subclasses.Count > 0 && _types.TryGetValue(row.Type, out var type))
				AddArms(row, type);
	}

	/// <summary>Adds a type, reporting a mistake of another project's type at <paramref name="holder" />.</summary>
	public void Add(INamedTypeSymbol type, ISymbol holder) {
		if (_types.ContainsKey(type) || _wrong.Contains(type) || Has(type, "MessagePackFormatterAttribute"))
			return; // the last: it writes itself
		var own = SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, _compilation.Assembly);
		if (!own) {
			if (Has(type, "MessagePackObjectAttribute"))
				return; // written by that project's own rules, praguec's output for one
			if (type.TypeKind == TypeKind.Class) {
				// A row is written by the project that completes it.
				if (!Members(type).Any(static m => Find(m, Field) is not null) || !type.ContainingModule.ReferencedAssemblies.Any(static a => a.Name == "Prague.Kafka"))
					Wrong(type, holder, $"holds {type.Name} of {type.ContainingAssembly.Name}, which has no numbers for a topic. Add [PragueField(1)], [PragueField(2)] and so on there, in a project that references Prague.Kafka.");
				return;
			}
		}
		var result = new WireType(type);
		_types[type] = result;
		result.Slots = ReadSlots(type, own ? null : holder);
	}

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
			var enriched = member is IPropertySymbol && (Find(member, CacheSourceNames.Header) ?? Find(member, CacheSourceNames.FromTimestamp)) is not null;
			if (field is null) {
				if (IsStored(member) && !ignored && !enriched)
					Bad(member, "needs a number, such as [PragueField(1)], or [PragueIgnore] to stay off the topic.");
				continue;
			}
			var number = field.ConstructorArguments.FirstOrDefault().Value as int? ?? 0;
			if (ignored)
				Bad(member, "has both [PragueField] and [PragueIgnore].");
			else if (number is < 1 or > MaxNumber)
				Bad(member, $"has the number {number}. Numbers go from 1 to {MaxNumber}.");
			else if (slots.FirstOrDefault(s => s.Number == number) is { } taken)
				Bad(member, $"has the number {number}, which is {taken.Name}'s.");
			else if (member is IFieldSymbol { IsReadOnly: true } || member is IPropertySymbol { SetMethod: null } && IsStored(member))
				Bad(member, "cannot be set when a message is read. Make it a property with init.");
			else
				slots.Add(new WireSlot(member, number));
		}
		if (type.TypeKind == TypeKind.Struct)
			foreach (var hidden in type.GetMembers().OfType<IFieldSymbol>())
				if (hidden is { IsStatic: false, AssociatedSymbol: null or IPropertySymbol { DeclaredAccessibility: not Accessibility.Public } }
				    && hidden.DeclaredAccessibility != Accessibility.Public && Find(hidden.AssociatedSymbol ?? hidden, Ignore) is null)
					Bad(hidden.AssociatedSymbol ?? hidden, "is not public, so a topic would lose it. Make it a public property with a number, or add [PragueIgnore].");
		slots.Sort(static (a, b) => a.Number.CompareTo(b.Number));
		return slots;
	}

	private void AddArms(SourceRow row, WireType type) {
		var classes = new List<SourceRow>();
		void Collect(SourceRow r) {
			if (!r.Type.IsAbstract)
				classes.Add(r);
			foreach (var subclass in r.Subclasses)
				Collect(subclass);
		}
		Collect(row);
		var tags = row.Type.GetAttributes().Where(static a => a.AttributeClass is { Name: "PragueUnionAttribute", TypeArguments.Length: 1 } c && c.ContainingNamespace.ToDisplayString() == "Prague.Core")
			.Select(static a => (Type: a.AttributeClass!.TypeArguments[0], Number: a.ConstructorArguments.FirstOrDefault().Value as int? ?? -1)).ToList();
		foreach (var (tagged, number) in tags) {
			if (!classes.Any(c => SymbolEqualityComparer.Default.Equals(c.Type, tagged)))
				Wrong(row.Type, row.Type, $"has [PragueUnion<{tagged.Name}>], but {tagged.Name} is not a class derived from it that a member can hold.", row.Name);
			else if (number < 0 || tags.Count(t => t.Number == number) > 1)
				Wrong(row.Type, row.Type, number < 0 ? $"has [PragueUnion<{tagged.Name}>] with the number {number}. Numbers go from 0." : $"has the number {number} on more than one [PragueUnion].", row.Name);
			else if (tags.Count(t => SymbolEqualityComparer.Default.Equals(t.Type, tagged)) > 1)
				Wrong(row.Type, row.Type, $"has more than one [PragueUnion<{tagged.Name}>].", row.Name);
			else if (_types.TryGetValue(tagged, out var arm))
				type.Arms.Add((number, arm));
		}
		foreach (var missing in classes.Where(c => !tags.Any(t => SymbolEqualityComparer.Default.Equals(t.Type, c.Type))))
			Wrong(row.Type, row.Type, $"can hold a {missing.Name}, so it needs [PragueUnion<{missing.Name}>(n)], the number that names the class in a message.", row.Name);
	}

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
			.Any(f => SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, property)));

	private static AttributeData? Find(ISymbol member, string attribute) {
		for (var at = member; at is not null; at = (at as IPropertySymbol)?.OverriddenProperty)
			if (CacheGenerator.FindAttribute(at, attribute) is { } found)
				return found;
		return null;
	}

	private static bool Has(ISymbol symbol, string messagePackAttribute)
		=> symbol.GetAttributes().Any(a => a.AttributeClass is { } c && c.Name == messagePackAttribute && c.ContainingNamespace.ToDisplayString() == "MessagePack");
}
