namespace Prague.Codegen;

using Microsoft.CodeAnalysis;

/// <summary>
///   CACHE066: what a <c>[PragueCacheSource]</c> cache puts on a topic is stored by number, never by name. Without
///   <c>[MessagePackObject]</c>, or with its names, MessagePack still works, but writes each member's name into every record
///   and reads slower.
/// </summary>
internal sealed class WireRules {
	private readonly INamedTypeSymbol _object;
	private readonly INamedTypeSymbol? _key;
	private readonly INamedTypeSymbol? _ignore;
	private readonly INamedTypeSymbol? _formatter;

	private WireRules(Compilation compilation, INamedTypeSymbol messagePackObject) {
		_object = messagePackObject;
		_key = compilation.GetTypeByMetadataName("MessagePack.KeyAttribute");
		_ignore = compilation.GetTypeByMetadataName("MessagePack.IgnoreMemberAttribute");
		_formatter = compilation.GetTypeByMetadataName("MessagePack.MessagePackFormatterAttribute");
	}

	/// <summary>Null for a project without Prague.Kafka: nothing there is written to a topic.</summary>
	public static WireRules? For(Compilation compilation)
		=> compilation.GetTypeByMetadataName("Prague.Kafka.IKafkaCache") is not null
		   && compilation.GetTypeByMetadataName("MessagePack.MessagePackObjectAttribute") is { } attribute
			? new WireRules(compilation, attribute)
			: null;

	/// <summary>What is wrong with a class or struct: the symbol to mark, its name and why.</summary>
	public IEnumerable<(ISymbol At, string Name, string Why)> Problems(INamedTypeSymbol type) {
		if (Find(type, _formatter) is not null)
			yield break; // it writes itself
		if (Find(type, _object) is not { } attribute) {
			if (!type.IsAbstract) // an abstract class is written as one of its derived classes, each checked on its own
				yield return (type, type.Name, "is written to a topic, so it needs [MessagePackObject], and each member a number: [Key(0)], [Key(1)] and so on.");
			yield break;
		}
		if (attribute.ConstructorArguments.Any(static a => a.Value is true)) {
			yield return (type, type.Name, "has [MessagePackObject(true)], which writes the name of every member into every record. Remove true, and number the members: [Key(0)], [Key(1)] and so on.");
			yield break;
		}
		foreach (var member in Members(type)) {
			if (FindOnMember(member, _ignore) is not null)
				continue;
			var name = $"{type.Name}.{member.Name}";
			if (FindOnMember(member, _key) is not { } key)
				yield return (member, name, "needs a number, such as [Key(0)], or [IgnoreMember] to stay off the topic.");
			else if (!key.ConstructorArguments.Any(static a => a.Value is int))
				yield return (member, name, "has a name as its [Key]. Use a number, such as [Key(0)].");
		}
	}

	/// <summary>The public properties and fields MessagePack looks at, a base class's too; an override replaces what it overrides.</summary>
	private static IEnumerable<ISymbol> Members(INamedTypeSymbol type) {
		var seen = new HashSet<string>(StringComparer.Ordinal);
		for (var declaring = type; declaring is { SpecialType: SpecialType.None }; declaring = declaring.BaseType)
			foreach (var member in declaring.GetMembers())
				if (!member.IsStatic && member.DeclaredAccessibility == Accessibility.Public
				    && member is IFieldSymbol { IsImplicitlyDeclared: false } or IPropertySymbol { IsIndexer: false, GetMethod: not null, IsImplicitlyDeclared: false }
				    && seen.Add(member.Name))
					yield return member;
	}

	private static AttributeData? FindOnMember(ISymbol member, INamedTypeSymbol? attribute) {
		for (var at = member; at is not null; at = (at as IPropertySymbol)?.OverriddenProperty)
			if (Find(at, attribute) is { } found)
				return found;
		return null;
	}

	private static AttributeData? Find(ISymbol symbol, INamedTypeSymbol? attribute)
		=> attribute is null ? null : symbol.GetAttributes().FirstOrDefault(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, attribute));
}
