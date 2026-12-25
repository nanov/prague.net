namespace Prague.Codegen;

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
// One use of a cache's member: the cache, the attribute that records it, the statement that registers it and whether an
// executable that references this project can name the cache.
using PragueIndexUse = (string Cache, string Attribute, string Registration, bool IsPublic);

/// <summary>
///   The indexes of <c>[PragueCache]</c> caches: every project records what its filters and joins use, an executable
///   registers the indexes for itself and every project it references. A praguec cache is ordinary source or a reference, so
///   every call binds: a filter's extension class names its cache, a join's <c>[PragueGeneratedJoin]</c> names the foreign
///   key, and what the index needs of the row is read there and then. Nothing is traced through locals or callbacks.
/// </summary>
public partial class CacheGenerator {
	private static void RegisterPragueCacheIndexes(IncrementalGeneratorInitializationContext context, IncrementalValueProvider<CacheSourceCalls> sourceCalls) {
		// Strings only, so an edit that adds no new use leaves the outputs cached.
		var sites = context.SyntaxProvider
			.CreateSyntaxProvider(
				static (s, _) => IsPragueCacheCall(s) && !IsPragueOutput(s.SyntaxTree),
				static (ctx, ct) => GetPragueIndexUse((InvocationExpressionSyntax)ctx.Node, ctx.SemanticModel, ct))
			.WithTrackingName("PragueIndexUses");

		var uses = sites.Where(static s => s.Use is not null).Select(static (s, _) => s.Use!.Value).Collect()
			.Combine(sourceCalls.Select(static (calls, _) => calls.Uses)).Select(static (both, _) => both.Left.AddRange(both.Right))
			.WithComparer(ReferencedUsesComparer.Instance);
		context.RegisterSourceOutput(uses, static (spc, uses) => {
			if (!uses.IsEmpty)
				spc.AddSource("PragueCacheIndexUses.g.cs", IndexUseFile(new SortedSet<string>(uses.Select(static u => u.Attribute), StringComparer.Ordinal)));
		});

		context.RegisterSourceOutput(sites.Where(static s => s.NonConstant is not null),
			static (spc, site) => spc.ReportDiagnostic(Diagnostic.Create(NonConstantWithout, site.NonConstant, site.Member)));

		var referenced = context.CompilationProvider.Select(static (compilation, ct) => ReferencedPragueIndexUses(compilation, ct))
			.WithComparer(ReferencedUsesComparer.Instance);
		context.RegisterSourceOutput(uses.Combine(referenced), static (spc, source) => {
			// A library leaves its uses to the executable, except those of a cache that one cannot name.
			var all = source.Right.IsDefault ? source.Left.Where(static u => !u.IsPublic) : source.Left.Concat(source.Right);
			var registrations = new SortedSet<(string Cache, string Line)>(all.Select(static u => (u.Cache, u.Registration)),
				Comparer<(string Cache, string Line)>.Create(static (a, b)
					=> StringComparer.Ordinal.Compare(a.Cache, b.Cache) is var order and not 0 ? order : StringComparer.Ordinal.Compare(a.Line, b.Line)));
			if (registrations.Count > 0)
				spc.AddSource("PragueCacheIndexRegistrations.g.cs", RegistrationFile("PragueCacheIndexRegistrations", registrations.ToList()));
		});
	}

	private sealed class ReferencedUsesComparer : IEqualityComparer<ImmutableArray<PragueIndexUse>> {
		public static readonly ReferencedUsesComparer Instance = new();

		public bool Equals(ImmutableArray<PragueIndexUse> x, ImmutableArray<PragueIndexUse> y)
			=> x.IsDefault || y.IsDefault ? x.IsDefault == y.IsDefault : x.SequenceEqual(y);

		public int GetHashCode(ImmutableArray<PragueIndexUse> uses) => uses.IsDefault ? 0 : uses.Length;
	}

	private static bool IsPragueCache(INamedTypeSymbol cache) => FindAttribute(cache, AttributeNames.PragueCache) is not null;

	/// <summary>
	///   What one filter or join call uses, <c>NonConstant</c> instead for a <c>WithoutX(value)</c> no index can be derived
	///   for (CACHE057), or neither for any other call.
	/// </summary>
	private static (PragueIndexUse? Use, string Member, Location? NonConstant) GetPragueIndexUse(InvocationExpressionSyntax call, SemanticModel model, CancellationToken ct) {
		var name = ((MemberAccessExpressionSyntax)call.Expression).Name.Identifier.ValueText;
		var info = model.GetSymbolInfo(call, ct);
		// A call whose arguments do not bind yet still has one group of candidates, all of one member.
		if ((info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is not IMethodSymbol method)
			return default;

		if (IsPragueJoinName(name))
			return FindAttribute(method.ReducedFrom ?? method.OriginalDefinition, AttributeNames.PragueGeneratedJoin) is { ConstructorArguments: { Length: 3 } link }
			       && link[0].Value is INamedTypeSymbol holder && link[1].Value is string foreignKey && IsPragueCache(holder) && HasDerivedForeignKeyFactory(holder, foreignKey)
				? (UseOf(holder, foreignKey, UseForeignKey), foreignKey, null)
				: default;

		// The host is the static class, whichever way the method was written: `this` or an extension block, itself a nested type.
		var host = method.ContainingType;
		while (host?.ContainingType is { } outer)
			host = outer;
		if (host is null)
			return default;
		if (DerivedHostCache(host) is not { } derivedCache) {
			// A foreign key's filter lives with the cache's other extensions; without a factory the index is an explicit one.
			foreach (var suffix in ForeignKeyExtensionsSuffixes)
				if (host.Name.EndsWith(suffix, StringComparison.Ordinal))
					return FindPragueCache(model.Compilation, $"{NamespacePrefix(host)}{host.Name.Substring(0, host.Name.Length - suffix.Length)}") is { } keyed
					       && FilteredMember(name, keyed, out _) is { } key && HasDerivedForeignKeyFactory(keyed, key)
						? (UseOf(keyed, key, UseForeignKey), key, null)
						: default;
			return default;
		}
		if (FindPragueCache(model.Compilation, derivedCache) is not { } cache || FilteredMember(name, cache, out var without) is not { } member)
			return default;

		var parameters = method.Parameters; // of the reduced or block form: no builder among them
		var use = without ? (parameters.Length == 0 ? UseNoValue : UseNotEqual)
			: parameters.Length == 0 ? UseHasValue
			: parameters.Length >= 2 || TakesRangeBuilder(parameters[0].Type) ? UseRange
			: UseEquality;
		if (use == UseRange && ConstantWindow(model, call, ct) is { } window)
			return (UseOf(cache, member + WindowMark + window, UseWindow), member, null);
		if (use != UseNotEqual)
			return (UseOf(cache, member, use), member, null);
		var different = NotEqualSite(model, call, derivedCache, SiteExact, member, "", ct);
		return different.Location is { } location ? (null, member, location) : (UseOf(cache, different.Member, UseNotEqual), member, null);
	}

	// A .prague schema can keep lower-case names (WithRank for Rank, Withrank for rank), so a name is no more than a first
	// sieve here, and the row's members say what it means.
	private static bool IsPragueCacheCall(SyntaxNode node)
		=> node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name } }
			&& (name.Length > 4 && name.StartsWith("With", StringComparison.Ordinal) || IsPragueJoinName(name));

	private static bool IsPragueJoinName(string name)
		=> JoinPrefixes.Any(prefix => name.Length > prefix.Length && name.StartsWith(prefix, StringComparison.Ordinal));

	/// <summary>The member of the cache's row that <c>WithX</c> or <c>WithoutX</c> filters by. <c>Withoutlet</c> can only be told by the members.</summary>
	private static string? FilteredMember(string name, INamedTypeSymbol cache, out bool without) {
		without = name.Length > 7 && name.StartsWith("Without", StringComparison.Ordinal) && RowProperty(cache, name.Substring(7)) is not null;
		var member = name.Substring(without ? 7 : 4);
		return RowProperty(cache, member) is null ? null : member;
	}

	private static IPropertySymbol? RowProperty(INamedTypeSymbol cache, string name) {
		for (var row = DocumentTypeOf(cache); row is not null; row = row.BaseType)
			if (row.GetMembers(name).OfType<IPropertySymbol>().FirstOrDefault() is { } property)
				return property;
		return null;
	}

	private static string NamespacePrefix(INamedTypeSymbol type)
		=> type.ContainingNamespace.IsGlobalNamespace ? "" : type.ContainingNamespace.ToDisplayString() + ".";

	private static INamedTypeSymbol? FindPragueCache(Compilation compilation, string fullName)
		=> compilation.GetTypeByMetadataName(fullName) is { } cache && IsPragueCache(cache) ? cache : null;

	/// <summary>The use of <paramref name="member" /> (with its window or constant), or null when the row has no such member to index.</summary>
	private static PragueIndexUse? UseOf(INamedTypeSymbol cache, string member, int use) {
		DerivedMember? info = null;
		if (use != UseForeignKey) {
			var property = RowProperty(cache, member.Split(WindowMark, NotEqualMark)[0]);
			info = property is null ? null : PragueCollectionMember(property) ?? DerivedScalarMember(property);
			if (info is null)
				return null;
		}
		var name = cache.ToDisplayString();
		return (name, IndexUseLine(name, member, use), RegistrationLine(name, member, use, info), cache.DeclaredAccessibility == Accessibility.Public);
	}

	/// <summary>A <c>PragueList</c> or <c>PragueArray</c> member: its index reads the array behind it, so no row is boxed.</summary>
	internal static DerivedMember? PragueCollectionMember(IPropertySymbol property) {
		if (UnwrapNullable(property.Type) is not INamedTypeSymbol { Name: "PragueList" or "PragueArray", TypeArguments: { Length: 1 } arguments } collection
		    || collection.ContainingNamespace.ToDisplayString() != "Prague.Core")
			return null;
		var member = new DerivedMember {
			Property = property,
			IsCollection = true,
			IsOptional = IsNullableMember(property.Type),
			KeyType = UnwrapNullable(arguments[0])
		};
		const string marshal = "global::Prague.Core.PragueCollectionsMarshal.AsArray";
		member.Elements = member.IsOptional
			? $"doc.{Escaped(property.Name)} is {{ }} items ? {marshal}(items) : global::System.Array.Empty<{member.KeyTypeName}>()"
			: $"{marshal}(doc.{Escaped(property.Name)})";
		return member;
	}

	/// <summary>What the assemblies an executable references recorded for praguec caches; default for a library.</summary>
	private static ImmutableArray<PragueIndexUse> ReferencedPragueIndexUses(Compilation compilation, CancellationToken ct) {
		if (compilation.Options.OutputKind is not (OutputKind.ConsoleApplication or OutputKind.WindowsApplication))
			return default;
		var uses = ImmutableArray.CreateBuilder<PragueIndexUse>();
		foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols) {
			ct.ThrowIfCancellationRequested();
			// The attribute is defined there: no other assembly can carry one, and most references do not.
			if (!assembly.Modules.Any(static m => m.ReferencedAssemblies.Any(static r => r.Name == "Prague.Attributes")))
				continue;
			foreach (var attribute in assembly.GetAttributes()) {
				var arguments = attribute.ConstructorArguments;
				if (attribute.AttributeClass?.ToDisplayString() != PragueIndexUseName || arguments.Length is not (3 or 4 or 7)
				    || arguments[0].Value is not INamedTypeSymbol cache || arguments[1].Value is not string member || arguments[2].Value is not int use
				    || !IsPragueCache(cache) || !compilation.IsSymbolAccessibleWithin(cache, compilation.Assembly) || use == UseForeignKey && !HasDerivedForeignKeyFactory(cache, member))
					continue;
				if (use == UseWindow) {
					if (arguments.Length != 7 || RecordedBound(arguments[4]) is not { } lower || RecordedBound(arguments[6]) is not { } upper)
						continue;
					member += WindowMark + string.Join(WindowPart.ToString(), arguments[3].Value, lower, arguments[5].Value, upper);
				} else if (use == UseNotEqual) {
					if (arguments.Length != 4 || arguments[3].IsNull || RecordedBound(arguments[3]) is not { } value)
						continue;
					member += NotEqualMark + value;
				}
				if (UseOf(cache, member, use) is { } recorded)
					uses.Add(recorded);
			}
		}
		return uses.ToImmutable();
	}
}
