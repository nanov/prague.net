namespace Prague.Codegen;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

/// <summary>
///   Reads the <c>[PragueCacheSource]</c> classes of a compilation: their rows, every class a row holds, and the joins between
///   them. It reports what cannot become a cache and leaves it out, so the diagnostic is not buried under errors in generated
///   code.
/// </summary>
internal sealed class CacheSourceReader {
	private const string Category = "CacheGenerator";

	private static readonly DiagnosticDescriptor Mutable = new("CACHE059", "A row of a PragueCacheSource can be changed",
		"{0} is a PragueCacheSource, but {1} {2}", Category, DiagnosticSeverity.Error, true);

	private static readonly DiagnosticDescriptor BadRow = new("CACHE060", "A row class Prague cannot complete",
		"'{0}' {1}", Category, DiagnosticSeverity.Error, true);

	private static readonly DiagnosticDescriptor Mixed = new("CACHE061", "Attributes of two kinds of cache on one class",
		"'{0}' has [{1}], which belongs to {2} caches, but '{3}' {4}. Use the {5} attributes.", Category, DiagnosticSeverity.Error, true);

	private static readonly DiagnosticDescriptor BadForeignKey = new("CACHE062", "Invalid foreign key",
		"'{0}' has [PragueCacheForeignKey<{1}>], but {2}", Category, DiagnosticSeverity.Error, true);

	private static readonly DiagnosticDescriptor BadKey = new("CACHE063", "A PragueCacheSource needs one key",
		"'{0}' {1}", Category, DiagnosticSeverity.Error, true);

	private static readonly DiagnosticDescriptor OldLanguage = new("CACHE064", "PragueCacheSource needs C# 14",
		"The cache of '{0}' is generated with extension blocks, which need C# 14. Remove LangVersion from the project, or set it to 14 or later.", Category, DiagnosticSeverity.Error, true);

	private static readonly DiagnosticDescriptor BadMember = new("CACHE065", "An attribute this member cannot have",
		"'{0}' has [{1}], but {2}", Category, DiagnosticSeverity.Error, true);

	private static readonly DiagnosticDescriptor BadWire = new("CACHE066", "What a PragueCacheSource writes to a topic",
		"'{0}' {1}", Category, DiagnosticSeverity.Error, true);

	private readonly Compilation _compilation;
	private readonly List<(INamedTypeSymbol Type, ISymbol Holder)> _held = new();
	private readonly CancellationToken _ct;
	private readonly Dictionary<ISymbol, SourceRow> _rows = new(SymbolEqualityComparer.Default);
	private readonly HashSet<ISymbol> _rejected = new(SymbolEqualityComparer.Default);
	private readonly HashSet<(ISymbol?, string)> _reported = new();
	private ILookup<ISymbol, INamedTypeSymbol>? _subclasses;

	private CacheSourceReader(Compilation compilation, CancellationToken ct) {
		_compilation = compilation;
		_ct = ct;
	}

	public List<SourceCache> Caches { get; } = new();
	public IEnumerable<SourceRow> Rows => _rows.Values.Where(r => !_rejected.Contains(r.Type));
	public List<Diagnostic> Diagnostics { get; } = new();

	/// <summary>The types whose bytes this run writes the code for; empty without Prague.Kafka.</summary>
	public List<WireType> Wire { get; } = new();

	public static CacheSourceReader Read(Compilation compilation, IEnumerable<string> types, CancellationToken ct) {
		var reader = new CacheSourceReader(compilation, ct);
		foreach (var name in types) {
			ct.ThrowIfCancellationRequested();
			if (compilation.Assembly.GetTypeByMetadataName(name) is { } type && CacheGenerator.FindAttribute(type, CacheSourceNames.Source) is { } attribute)
				reader.AddCache(type, attribute);
		}
		reader.Caches.RemoveAll(c => reader._rejected.Contains(c.Row.Type));
		reader.LinkBases();
		reader.NameUpdates();
		reader.AddJoins();
		if (compilation.GetTypeByMetadataName("Prague.Kafka.IKafkaCache") is not null)
			reader.ReadWire();
		return reader;
	}

	private void Report(DiagnosticDescriptor descriptor, ISymbol at, params object[] arguments) {
		if (_reported.Add((at, descriptor.Id)))
			Diagnostics.Add(Diagnostic.Create(descriptor, at.Locations.FirstOrDefault(static l => l.IsInSource), arguments));
	}

	private void AddCache(INamedTypeSymbol type, AttributeData attribute) {
		if (_compilation is CSharpCompilation { LanguageVersion: var version } && (int)version < 1400) {
			Report(OldLanguage, type, type.Name);
			return;
		}
		if (CacheGenerator.FindAttribute(type, "Prague.Core.DataCacheAttribute") is not null) {
			Report(Mixed, type, type.Name, "DataCache", "[DataCache]", type.Name, "is a PragueCacheSource", "[PragueCache…]");
			return;
		}
		// Whether the rows get update types decides what a row class must be, so it is read before the rows are.
		var producible = CacheSourceNames.Named(attribute, "Producible") is not false;
		if (AddRow(type, type.Name, type.Name, producible, type) is not { } row || _rejected.Contains(type))
			return;

		var keys = row.Members.Where(static m => m.Has(CacheSourceNames.Key)).ToList();
		if (keys.Count != 1) {
			Report(BadKey, type, type.Name, keys.Count == 0 ? "has no member with [PragueCacheKey]." : "has more than one member with [PragueCacheKey]. For a key of several members, mark one computed property that returns a tuple of them.");
			_rejected.Add(type);
			return;
		}
		if (CacheSourceNames.IsOptional(keys[0].Type)) {
			Report(BadKey, keys[0].Property, $"{type.Name}.{keys[0].Name}", "is the key, so it cannot be nullable.");
			_rejected.Add(type);
			return;
		}
		if (_compilation.GetTypeByMetadataName("System.IEquatable`1") is { } equatable
		    && !_compilation.HasImplicitConversion(keys[0].Type, equatable.Construct(keys[0].Type))) {
			Report(BadKey, keys[0].Property, $"{type.Name}.{keys[0].Name}", $"is the key, so its type has to implement IEquatable<T>, and {keys[0].TypeName} does not. An enum key can be its number instead.");
			_rejected.Add(type);
			return;
		}
		if (ComparedByReference(keys[0].Type, new HashSet<ISymbol>(SymbolEqualityComparer.Default)) is { } part) {
			Report(BadKey, keys[0].Property, $"{type.Name}.{keys[0].Name}",
				$"is the key, but {CacheSourceNames.Nullable(part)} is equal only to itself, not to another with the same content, so no lookup would find the row. A string can hold it instead.");
			_rejected.Add(type);
			return;
		}
		HoldKey(keys[0].Type, keys[0].Property);
		Caches.Add(new SourceCache(row, keys[0], attribute));
	}

	/// <summary>
	///   The list, array or memory a key is or has as a part, or null. Tuples and records compare their parts; any other
	///   type, and a record with an <c>Equals</c> of its own, is trusted to compare what it holds.
	/// </summary>
	private static ITypeSymbol? ComparedByReference(ITypeSymbol type, HashSet<ISymbol> seen) {
		if (type is IArrayTypeSymbol)
			return type;
		if (type is not INamedTypeSymbol named || !seen.Add(type))
			return null;
		if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
			return ComparedByReference(named.TypeArguments[0], seen);
		if (named is { Name: "PragueList" or "PragueArray", Arity: 1 } && named.ContainingNamespace.ToDisplayString() == "Prague.Core"
		    || named is { Name: "Memory" or "ReadOnlyMemory" or "ArraySegment", Arity: 1 } && named.ContainingNamespace.ToDisplayString() == "System"
		    || named.ContainingNamespace?.ToDisplayString() is "System.Collections.Generic" or "System.Collections.Immutable")
			return type;
		if (named.IsTupleType)
			return named.TupleElements.Select(e => ComparedByReference(e.Type, seen)).FirstOrDefault(static t => t is not null);
		if (!named.IsRecord || named.GetMembers("Equals").OfType<IMethodSymbol>().Any(m => !m.IsImplicitlyDeclared
			    && m.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(m.Parameters[0].Type, named)))
			return null;
		return named.GetMembers().OfType<IFieldSymbol>().Where(static f => !f.IsStatic)
			.Select(f => ComparedByReference(f.Type, seen)).FirstOrDefault(static t => t is not null);
	}

	/// <summary>Adds a class this run completes, with every class it reaches, and checks each member on the way.</summary>
	private SourceRow? AddRow(INamedTypeSymbol type, string root, string path, bool editable, ISymbol reachedAt) {
		if (_rows.TryGetValue(type, out var known)) {
			// A row two caches share needs an update type when either service writes it.
			if (!editable || !_editable.Add(type))
				return known;
		} else {
			_rows[type] = known = new SourceRow(type);
			if (editable)
				_editable.Add(type);
		}
		if (!CanComplete(known, editable))
			_rejected.Add(type);
		CheckHidden(type, root, path);
		foreach (var member in known.Members) {
			var at = $"{path}.{member.Name}";
			CheckAttributes(known, member);
			if (member.Property.SetMethod is { IsInitOnly: false, DeclaredAccessibility: not Accessibility.Private and var access })
				ReportMutable(member.Property, root, at, $"has {(access == Accessibility.Public ? "a public" : "an accessible")} setter. Use init.");
			// The type of a computed member is only read, never held.
			if (member.IsStored)
				CheckType(member.Type, member.Property, root, at, editable, inStruct: false);
		}
		foreach (var subclass in SubclassesOf(type))
			AddRow(subclass, root, path + " -> " + subclass.Name, editable, reachedAt);
		return known;
	}

	/// <summary>Reads what the rows, the types they hold and the types of their keys are on a topic, once all of them are known.</summary>
	private void ReadWire() {
		var wire = new WireModel(_compilation, (at, name, why) => Report(BadWire, at, name, why));
		wire.AddRows(Rows.ToList());
		foreach (var (type, holder) in _held)
			if (!_rejected.Contains(holder.ContainingType))
				wire.Add(type, holder);
		Wire.AddRange(wire.Types.OrderBy(static t => t.FullName, StringComparer.Ordinal));
	}

	/// <summary>The key is the message's key, also when it is computed and so never read as a member.</summary>
	private void HoldKey(ITypeSymbol key, ISymbol member) {
		if (key is not INamedTypeSymbol named || key.TypeKind == TypeKind.Enum || key.SpecialType != SpecialType.None)
			return;
		if (named.IsTupleType)
			foreach (var element in named.TupleElements)
				HoldKey(element.Type, member);
		else if (!IsSystem(named))
			_held.Add((named, member));
	}

	private static bool IsSystem(INamedTypeSymbol type)
		=> type.ContainingNamespace?.ToDisplayString() is { } ns && (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal));

	/// <summary>What is not a public property: a field other code can assign, and a property that no copy, comparison or update would know.</summary>
	private void CheckHidden(INamedTypeSymbol type, string root, string path) {
		for (var declaring = type; declaring is { SpecialType: not SpecialType.System_Object }; declaring = declaring.BaseType) {
			if (!SymbolEqualityComparer.Default.Equals(declaring, type) && _rows.ContainsKey(declaring))
				return; // checked as a row of its own
			foreach (var member in declaring.GetMembers())
				if (member.IsStatic || member.Name.StartsWith("__", StringComparison.Ordinal))
					continue; // the latter: generated, in a referenced project
				else if (member is IFieldSymbol { IsReadOnly: false, IsConst: false, DeclaredAccessibility: not Accessibility.Private })
					ReportMutable(member, root, $"{path}.{member.Name}", "is a field other code can assign. Make it a property with init.");
				else if (member is IFieldSymbol { AssociatedSymbol: IPropertySymbol { DeclaredAccessibility: not Accessibility.Public } hidden }) {
					Report(BadRow, hidden, $"{type.Name}.{hidden.Name}", "is not public, so an edited copy of the row would lose it. Make it public, or compute it from other members.");
					_rejected.Add(type);
				}
		}
	}

	private readonly HashSet<ISymbol> _editable = new(SymbolEqualityComparer.Default);

	private void ReportMutable(ISymbol member, string root, string path, string why) {
		Report(Mutable, member.Locations.Any(static l => l.IsInSource) ? member : member.ContainingType, root, path, why);
		_rejected.Add(member.ContainingType);
	}

	private bool CanComplete(SourceRow row, bool editable) {
		var type = row.Type;
		string? why = null;
		if (type.ContainingType is not null)
			why = "is nested in another class. Declare it in a namespace.";
		else if (type.IsGenericType)
			why = "is generic. A row has to be a class of its own.";
		else if (!type.DeclaringSyntaxReferences.Any(static r => r.GetSyntax() is TypeDeclarationSyntax t && t.Modifiers.Any(SyntaxKind.PartialKeyword)))
			why = "has to be partial: its comparison, its copy and its metadata are generated into it.";
		else if (editable && !type.IsAbstract && SubclassesOf(type).Count == 0) {
			// The update type derives from the row.
			if (type.IsSealed)
				why = "is sealed, but a service that writes it edits a class derived from it. Remove sealed, or set Producible = false.";
			else if (row.Members.FirstOrDefault(static m => m.Property.IsRequired) is { } required)
				why = $"has a required member, {required.Name}, which its update type cannot offer for editing. Remove required, or set Producible = false.";
		}
		if (why is null && !type.IsRecord) {
			if (!row.HasDefaultConstructor)
				why = "has constructors but none without parameters. Add one: a copy to edit is made without the others.";
			else if (row.Stored.FirstOrDefault(m => !SymbolEqualityComparer.Default.Equals(m.Property.ContainingType, type)
			                                       && (m.Property.SetMethod is null or { DeclaredAccessibility: Accessibility.Private })) is { } hidden)
				why = $"gets {hidden.Name} from {hidden.Property.ContainingType.Name}, where it cannot be set from here. Give it init.";
		}
		if (why is null)
			return true;
		Report(BadRow, type, type.Name, why);
		return false;
	}

	private void CheckAttributes(SourceRow row, SourceMember member) {
		foreach (var attribute in member.Property.GetAttributes())
			if (attribute.AttributeClass is { } kind && kind.Name.StartsWith("DataCache", StringComparison.Ordinal)
			    && kind.ContainingNamespace.ToDisplayString() == "Prague.Core") {
				Report(Mixed, member.Property, $"{row.Name}.{member.Name}", ShortName(kind), "[DataCache]", row.Name, "is a row of a PragueCacheSource", "[PragueCache…]");
				_rejected.Add(row.Type);
			}
		if (member.Has(CacheSourceNames.FromTimestamp) && (!member.IsSettable || !IsTimestamp(member.Type)))
			Reject(row, member, "PragueCacheFromTimestamp", "it has to be a settable DateTime, DateTimeOffset or long (Unix milliseconds).");
		if (member.Has(CacheSourceNames.Header) && !member.IsSettable)
			Reject(row, member, "PragueCacheHeader", "it has no setter for the header's value.");
	}

	private void Reject(SourceRow row, SourceMember member, string attribute, string why) {
		Report(BadMember, member.Property, $"{row.Name}.{member.Name}", attribute, why);
		_rejected.Add(row.Type);
	}

	private static bool IsTimestamp(ITypeSymbol type) {
		type = CacheSourceNames.Unwrap(type);
		return type.SpecialType is SpecialType.System_DateTime or SpecialType.System_Int64 || type.ToDisplayString() == "System.DateTimeOffset";
	}

	internal static string ShortName(INamedTypeSymbol attribute) => attribute.Name.Substring(0, attribute.Name.Length - "Attribute".Length);

	/// <summary>Follows a member's type to every class it can hold, and reports the first thing that could be changed.</summary>
	private void CheckType(ITypeSymbol type, ISymbol member, string root, string path, bool editable, bool inStruct) {
		_ct.ThrowIfCancellationRequested();
		type = CacheSourceNames.Unwrap(type);
		if (type.TypeKind is TypeKind.Enum or TypeKind.Error || type.TypeKind != TypeKind.Interface && type.SpecialType is not SpecialType.None and not SpecialType.System_Object
		    && type.SpecialType is not (SpecialType.System_Array or SpecialType.System_Collections_IEnumerable))
			return;
		if (CacheSourceNames.ShapeOfCollection(type) is not ValueShape.Plain) {
			if (inStruct) {
				ReportMutable(member, root, path, "is a Prague collection inside a struct, where it is compared by reference. Make the struct a class.");
				return;
			}
			CheckType(CacheSourceNames.ElementOf(type), member, root, path + "[]", editable, inStruct);
			return;
		}
		var name = type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
		if (type is IArrayTypeSymbol) {
			ReportMutable(member, root, path, $"is {Article(name)} {name}, whose elements can be replaced. Use PragueList<T> or PragueArray<T>.");
			return;
		}
		if (type.AllInterfaces.Any(static i => i.SpecialType == SpecialType.System_Collections_IEnumerable)) {
			ReportMutable(member, root, path, $"is {Article(name)} {name}. The collections of a row are PragueList<T> and PragueArray<T>; there is none for a map or a set yet.");
			return;
		}
		if (type is not INamedTypeSymbol named || type.TypeKind is TypeKind.Interface or TypeKind.TypeParameter or TypeKind.Delegate || type.SpecialType == SpecialType.System_Object) {
			ReportMutable(member, root, path, $"is {Article(name)} {name}, which could hold anything. Use a class of the model.");
			return;
		}
		var system = IsSystem(named);
		if (named.TypeKind == TypeKind.Struct) {
			// A struct is a copy, whatever its setters. What it points to is not.
			if (named.IsTupleType)
				foreach (var element in named.TupleElements)
					CheckType(element.Type, member, root, $"{path}.{element.Name}", editable, inStruct: true);
			else if (system) {
				if (named is { Name: "KeyValuePair", TypeArguments.Length: 2 })
					foreach (var argument in named.TypeArguments)
						CheckType(argument, member, root, path, editable, inStruct: true);
				else if (named.IsGenericType || !named.AllInterfaces.Any(i => i is { Name: "IEquatable", TypeArguments.Length: 1 } && SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], named)))
					ReportMutable(member, root, path, $"is {Article(name)} {name}, which points to data that can change or is compared by reference. Use PragueArray<T>, or a class of the model.");
			} else {
				_held.Add((named, member));
				foreach (var field in named.GetMembers().OfType<IFieldSymbol>())
					if (!field.IsStatic && !SymbolEqualityComparer.Default.Equals(field.Type, named))
						CheckType(field.Type, member, root, $"{path}.{(field.AssociatedSymbol ?? field).Name}", editable, inStruct: true);
			}
			return;
		}
		if (system) {
			if (named.ToDisplayString() is not ("System.Uri" or "System.Version" or "System.TimeZoneInfo" or "System.Net.IPAddress"))
				ReportMutable(member, root, path, $"is {Article(name)} {name}, which may be changed. Hold its value as a string, a number or a class of the model.");
			return;
		}
		if (inStruct) {
			ReportMutable(member, root, path, $"is {Article(name)} {name}, a class inside a struct, which is compared by reference. Make the struct a class.");
			return;
		}
		if (CacheGenerator.FindAttribute(named, "Prague.Core.DataCacheAttribute") is not null) {
			Report(Mixed, member, path, "DataCache", "[DataCache]", root, "is a PragueCacheSource", "[PragueCache…]");
			_rejected.Add(member.ContainingType);
			return;
		}
		if (CacheSourceNames.IsCacheEquatable(named)) {
			_held.Add((named, member)); // a row of a referenced project, or one that brings its own comparison
			return;
		}
		if (!SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, _compilation.Assembly)) {
			ReportMutable(member, root, path, $"is {Article(name)} {name} from {named.ContainingAssembly.Name}, which Prague cannot complete. Declare the class in this project, or implement ICacheEquatable<{name}> in it.");
			return;
		}
		AddRow(named, root, path + " -> " + named.Name, editable, member);
		if (_rejected.Contains(named) && !_rejected.Contains(member.ContainingType))
			_rejected.Add(member.ContainingType); // it would call what is not generated
	}

	private static string Article(string name) => "aeiouAEIOU".IndexOf(name[0]) >= 0 ? "an" : "a";

	private IReadOnlyList<INamedTypeSymbol> SubclassesOf(INamedTypeSymbol type) {
		if (type.IsSealed)
			return Array.Empty<INamedTypeSymbol>();
		_subclasses ??= AllTypes(_compilation.Assembly.GlobalNamespace)
			.Where(static t => t.TypeKind == TypeKind.Class && t.BaseType is { SpecialType: not SpecialType.System_Object })
			.ToLookup(static t => (ISymbol)t.BaseType!.OriginalDefinition, SymbolEqualityComparer.Default)!;
		return _subclasses[type.OriginalDefinition].ToList();
	}

	private static IEnumerable<INamedTypeSymbol> AllTypes(INamespaceSymbol ns) {
		foreach (var member in ns.GetMembers())
			if (member is INamespaceSymbol inner) {
				foreach (var type in AllTypes(inner))
					yield return type;
			} else if (member is INamedTypeSymbol type) {
				foreach (var nested in WithNested(type))
					yield return nested;
			}
	}

	private static IEnumerable<INamedTypeSymbol> WithNested(INamedTypeSymbol type) {
		yield return type;
		foreach (var inner in type.GetTypeMembers())
			foreach (var nested in WithNested(inner))
				yield return nested;
	}

	private void LinkBases() {
		foreach (var row in _rows.Values) {
			for (var b = row.Type.BaseType; b is not null && row.Base is null; b = b.BaseType)
				if (_rows.TryGetValue(b, out var parent))
					row.Base = parent;
			row.Base?.Subclasses.Add(row);
		}
	}

	/// <summary>
	///   Names the class that edits each row a service writes. A class other rows derive from gets none: a copy of it would lose
	///   what the derived class adds, so such a member is replaced, by the update of what it is.
	/// </summary>
	private void NameUpdates() {
		foreach (var row in Rows)
			if (_editable.Contains(row.Type) && !row.Type.IsAbstract && row.Subclasses.Count == 0) {
				var name = row.Name + "Update";
				while (!row.Type.ContainingNamespace.GetTypeMembers(name).All(t => !_rows.ContainsKey(t) && t.DeclaringSyntaxReferences.Any(IsPartial)))
					name += "Model";
				row.UpdateName = name;
			}

		static bool IsPartial(SyntaxReference reference)
			=> reference.GetSyntax() is ClassDeclarationSyntax { BaseList: null } declared && declared.Modifiers.Any(SyntaxKind.PartialKeyword);
	}

	private void AddJoins() {
		var local = Caches.ToDictionary(static c => (ISymbol)c.Row.Type, SymbolEqualityComparer.Default);
		foreach (var cache in Caches)
			foreach (var member in cache.Row.Members)
				if (member.Property.GetAttributes().FirstOrDefault(static a => a.AttributeClass is { IsGenericType: true } c
					    && c.OriginalDefinition.ToDisplayString() == CacheSourceNames.ForeignKey) is { } attribute
				    && ForeignKeyOf(cache, member, attribute) is { } key)
					cache.ForeignKeys.Add(key);

		// Methods and slots are named after the class, so two tables of one name are told apart like two links to one table.
		foreach (var cache in Caches)
			foreach (var group in cache.ForeignKeys.GroupBy(static k => k.Target.Row.Name, StringComparer.Ordinal)) {
				var several = group.Count() > 1;
				foreach (var key in group) {
					key.NeedsLink = several || SymbolEqualityComparer.Default.Equals(key.Target.Row, cache.Row.Type);
					if (several)
						key.MethodSuffix = "By" + key.Member.Name;
				}
			}

		foreach (var cache in Caches) {
			foreach (var key in cache.ForeignKeys) {
				cache.Joins.Add(new SourceJoin(key, reverse: false));
				// A row that links to its own table has the forward join only: both would have one name.
				if (!local.TryGetValue(key.Target.Row, out var target) || target == cache)
					continue;
				key.NeedsReverseLink = target.ForeignKeys.Any(k => k.Target.Row.Name == cache.Row.Name)
				                       || Caches.Any(c => c != cache && c.Row.Name == cache.Row.Name && c.ForeignKeys.Any(k => SymbolEqualityComparer.Default.Equals(k.Target.Row, key.Target.Row)));
				target.Joins.Add(new SourceJoin(key, reverse: true));
			}
			var names = new HashSet<string>(StringComparer.Ordinal);
			foreach (var key in cache.ForeignKeys)
				if ((key.NeedsLink || key.NeedsReverseLink) && !names.Add(key.LinkName))
					names.Add(key.LinkName = key.Member.Name);
		}
		foreach (var cache in Caches) {
			var names = new Dictionary<string, SourceJoin>(StringComparer.Ordinal);
			foreach (var join in cache.Joins.ToList())
				if (names.TryGetValue(join.Name, out var first)) {
					Report(BadForeignKey, join.Key.Member.Property, $"{join.Key.Holder.Row.Name}.{join.Key.Member.Name}", join.Key.Target.Row.Name,
						$"{first.Other.RowName} already gives {cache.Reference.CacheName} a JoinWith{join.Name}. Rename the member or one of the classes.");
					cache.Joins.Remove(join);
				} else {
					names.Add(join.Name, join);
				}
		}
	}

	private SourceForeignKey? ForeignKeyOf(SourceCache cache, SourceMember member, AttributeData attribute) {
		var target = attribute.AttributeClass!.TypeArguments[0] as INamedTypeSymbol;
		var at = $"{cache.Row.Name}.{member.Name}";
		if (target is null || CacheGenerator.FindAttribute(target, CacheSourceNames.Source) is not { } source) {
			Report(BadForeignKey, member.Property, at, attribute.AttributeClass.TypeArguments[0].Name,
				"that is not a PragueCacheSource. Joins do not cross to [DataCache] caches or to caches generated by praguec.");
			return null;
		}
		var targetKey = new SourceRow(target).Members.FirstOrDefault(static m => m.Has(CacheSourceNames.Key));
		if (targetKey is null || _rejected.Contains(target))
			return null; // reported where it is declared
		var held = CacheSourceNames.ShapeOfCollection(member.Type) is not ValueShape.Plain ? CacheSourceNames.ElementOf(member.Type) : member.Type;
		var isNumber = held is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } number } && SymbolEqualityComparer.Default.Equals(number, targetKey.Type);
		if (CacheSourceNames.IsOptional(held) || !SymbolEqualityComparer.Default.Equals(held, targetKey.Type) && !(isNumber && ReferenceEquals(held, member.Type))) {
			Report(BadForeignKey, member.Property, at, target.Name,
				$"it holds {CacheSourceNames.Nullable(held)} and the key of {target.Name} is {CacheSourceNames.Nullable(targetKey.Type)}. They have to be the same type, not nullable.");
			return null;
		}
		return new SourceForeignKey(cache, member, new CacheReference(target, targetKey.Property, source));
	}

	/// <summary>For the filters: an attribute on a member that cannot have it. The cache is written without that index.</summary>
	public void ReportMember(SourceCache cache, SourceMember member, string attribute, string why)
		=> Report(BadMember, member.Property, $"{cache.Row.Name}.{member.Name}", attribute, why);
}
