namespace Prague.Codegen;

using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

/// <summary>
///   Derived indexes (experimental, <c>[DataCache(DeriveIndexes = true)]</c>): a cache gets the indexes its
///   prepared queries use. Three parts, each running in a different project:
///   <list type="number">
///     <item>The cache's project emits a <c>WithX</c> family for every supported member, each reading its index
///       through a property that looks it up in the cache when the query is built.</item>
///     <item>Every project records what its <c>Prepare()…BuildFrozen()</c> chains use, as
///       <c>[assembly: PragueIndexUse(...)]</c>.</item>
///     <item>An executable reads those from itself and every referenced assembly and registers the index sets from
///       a module initializer, before any cache is constructed.</item>
///   </list>
///   Use kinds: 0 = equality (and membership), 1 = range, matching <c>Prague.Core.DerivedIndexUse</c>.
/// </summary>
public partial class CacheGenerator {
	private const int UseEquality = 0;
	private const int UseRange = 1;
	private const string DataCacheUniqueName = "Prague.Core.DataCacheUniqueAttribute";
	private const string PragueIndexUseName = "Prague.Core.PragueIndexUseAttribute";
	private const string DataCacheItemPrefix = "Prague.Core.IDataCache<";

	/// <summary>A member a derived cache can be queried by: equality always, range when orderable.</summary>
	private sealed class DerivedMember {
		public IPropertySymbol Property { get; set; } = null!;
		public bool IsUnique { get; set; }
		public bool IsOrderable { get; set; }
		public string EqualityIndexName => Property.Name + "DerivedIndex";
		public string RangeIndexName => Property.Name + "DerivedRangeIndex";
	}

	private static bool IsDeriveIndexes(INamedTypeSymbol documentType) {
		var attribute = FindAttribute(documentType, AttributeNames.DataCache);
		if (attribute is null)
			return false;
		foreach (var argument in attribute.NamedArguments)
			if (argument.Key == "DeriveIndexes" && argument.Value.Value is true)
				return true;
		return false;
	}

	/// <summary>
	///   The members of a derived cache that get a <c>WithX</c>: public instance properties of a scalar type, minus
	///   the key and every member that already has an index of its own (explicit or foreign key), whose <c>WithX</c>
	///   would collide with the derived one.
	/// </summary>
	private static List<DerivedMember> GetDerivedMembers(INamedTypeSymbol documentType, string? keyPropertyName,
		ICollection<string> alreadyIndexed) {
		var members = new List<DerivedMember>();
		if (!IsDeriveIndexes(documentType))
			return members;
		foreach (var property in documentType.GetMembers().OfType<IPropertySymbol>()) {
			if (property.IsStatic || property.IsIndexer || property.DeclaredAccessibility != Accessibility.Public)
				continue;
			if (property.Name == keyPropertyName || alreadyIndexed.Contains(property.Name))
				continue;
			if (!IsDerivableEqualityType(property.Type))
				continue;
			members.Add(new DerivedMember {
				Property = property,
				IsUnique = FindAttribute(property, DataCacheUniqueName) is not null,
				IsOrderable = property.Type.TypeKind != TypeKind.Enum && IsBuiltInComparable(property.Type)
			});
		}
		return members;
	}

	private static bool IsDerivableEqualityType(ITypeSymbol type) {
		if (type.NullableAnnotation == NullableAnnotation.Annotated)
			return false; // a null key cannot be indexed; nullable members are out of step 1
		if (type.TypeKind == TypeKind.Enum)
			return true;
		return type.SpecialType is SpecialType.System_String or SpecialType.System_Int32 or SpecialType.System_Int64
				or SpecialType.System_Int16 or SpecialType.System_Byte or SpecialType.System_UInt32
				or SpecialType.System_UInt64 or SpecialType.System_Char or SpecialType.System_Decimal
				or SpecialType.System_Boolean or SpecialType.System_DateTime
			|| type.ToDisplayString() is "System.Guid" or "System.DateTimeOffset";
	}

	private static string EqualityIndexType(DerivedMember member, string keyTypeName, string documentTypeName) {
		var propertyType = member.Property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
		return member.IsUnique
			? $"CacheUniqueIndex<{keyTypeName}, {documentTypeName}, {propertyType}>"
			: $"CacheKeyValueListIndex<{keyTypeName}, {documentTypeName}, {propertyType}>";
	}

	// ---- 1. the cache's project ----------------------------------------------------------------------------------

	/// <summary>One property per derived index, resolved once, when the first query over it is built.</summary>
	private static void EmitDerivedIndexProperties(StringBuilder sb, List<DerivedMember> members, string cacheClassName,
		string keyTypeName, string documentTypeName) {
		foreach (var member in members) {
			var name = member.Property.Name;
			EmitDerivedIndexProperty(sb, EqualityIndexType(member, keyTypeName, documentTypeName), member.EqualityIndexName,
				name, "Equality", cacheClassName);
			if (member.IsOrderable)
				EmitDerivedIndexProperty(sb,
					$"CacheRangeIndex<{keyTypeName}, {documentTypeName}, {member.Property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>",
					member.RangeIndexName, name, "Range", cacheClassName);
		}
	}

	private static void EmitDerivedIndexProperty(StringBuilder sb, string indexType, string propertyName, string member,
		string use, string cacheClassName) {
		var field = "_" + char.ToLowerInvariant(propertyName[0]) + propertyName.Substring(1);
		sb.AppendLine();
		sb.AppendLine($"        private {indexType}? {field};");
		sb.AppendLine("        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]");
		sb.AppendLine($"        public {indexType} {propertyName} => {field} ??= Cache.GetDerivedIndex<{indexType}>(\"{member}\", global::Prague.Core.DerivedIndexUse.{use}, \"{cacheClassName}\");");
	}

	/// <summary>The prepared <c>WithX</c> families of the derived members, over the existing emitter.</summary>
	private static void EmitDerivedPreparedExtensions(StringBuilder sb, List<DerivedMember> members, string cacheClassName,
		string keyTypeName, string documentTypeName, bool collectionOverloads) {
		if (members.Count == 0)
			return;
		var indexes = new List<(IPropertySymbol Property, AttributeData IndexAttribute, string IndexType, string IndexName, string? CustomIndexName)>();
		foreach (var member in members) {
			indexes.Add((member.Property, null!, member.IsUnique ? "Unique" : "Many", member.EqualityIndexName, null));
			if (member.IsOrderable)
				indexes.Add((member.Property, null!, "Range", member.RangeIndexName, null));
		}
		GeneratePreparedBuilderExtensions(sb, cacheClassName, indexes,
			new(), new(), new(), new(), new(),
			hasKeyProperty: true, keyPropertyName: null, keyPropertyAlreadyIndexed: true, hasGlobalKeyIndex: false,
			keyTypeName, documentTypeName, collectionOverloads, $"{cacheClassName}DerivedPreparedQueryExtensions");
	}

	// ---- 2. every project: find every WithX call ------------------------------------------------------------------

	private const int SiteExact = 0;   // Cache is the cache class's full name
	private const int SiteByName = 1;  // Cache is the name as written; Scope holds what C# lookup would search
	private const int SiteUnknown = 2; // the receiver could not be traced to a cache
	private const string DerivedExtensionsSuffix = "DerivedPreparedQueryExtensions";
	private static readonly HashSet<string> BranchMethods = new(StringComparer.Ordinal) { "Or", "If", "IfElse", "Match", "Case", "Default" };

	private static bool IsWithCall(SyntaxNode node)
		=> node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name } }
			&& name.Length > 4 && name.StartsWith("With", StringComparison.Ordinal) && char.IsUpper(name[4]);

	/// <summary>
	///   One <c>WithX</c> call, wherever it is: in a chain, through a local, in a helper, in an <c>Or</c> / <c>If</c> /
	///   <c>Match</c> branch. A call on a cache from another assembly binds, and the extension class that holds the
	///   method names the cache. A call on a cache this run generates cannot bind (the generator cannot see its own
	///   output), so the receiver is traced back to a type written in source and its name is kept with the scope C#
	///   would look it up in; <see cref="ExecuteDerivedIndexes" /> resolves it against the caches this run generates.
	/// </summary>
	private static ImmutableArray<(string Cache, int Kind, string Member, int Use, string Scope, Location? Location)> GetIndexUse(
		GeneratorSyntaxContext context, CancellationToken ct) {
		var call = (InvocationExpressionSyntax)context.Node;
		var access = (MemberAccessExpressionSyntax)call.Expression;
		var member = access.Name.Identifier.ValueText.Substring(4);
		var model = context.SemanticModel;

		var info = model.GetSymbolInfo(call, ct);
		var method = info.Symbol as IMethodSymbol ?? info.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
		if (method is not null) {
			var host = method.ContainingType;
			if (host is null || !host.Name.EndsWith(DerivedExtensionsSuffix, StringComparison.Ordinal))
				return ImmutableArray<(string, int, string, int, string, Location?)>.Empty;
			var cache = $"{host.ContainingNamespace.ToDisplayString()}.{host.Name.Substring(0, host.Name.Length - DerivedExtensionsSuffix.Length)}";
			var use = method.ReturnType.ToDisplayString().Contains("Range") ? UseRange : UseEquality;
			return ImmutableArray.Create((cache, SiteExact, member, use, "", (Location?)null));
		}

		var classified = ClassifyUse(call);
		var found = TraceCache(model, access.Expression, ct, 0);
		if (found is null)
			return ImmutableArray.Create(("", SiteUnknown, member, classified, "", (Location?)access.Name.GetLocation()));
		var (name, exact) = found.Value;
		return ImmutableArray.Create(exact
			? (name, SiteExact, member, classified, "", (Location?)null)
			: (name, SiteByName, member, classified, LookupScope(model, call, name, ct), (Location?)access.Name.GetLocation()));
	}

	/// <summary>
	///   The cache a builder expression narrows: (full name, exact) or (name as written, not exact). An unresolved
	///   type's name is trusted only where the type is written in source (a parameter, field, property or an
	///   explicitly typed local): the result of an unresolved call is an error type too, with a meaningless name.
	/// </summary>
	private static (string Name, bool Exact)? TraceCache(SemanticModel model, ExpressionSyntax expression, CancellationToken ct, int depth) {
		if (depth > 32)
			return null;
		if (model.GetTypeInfo(expression, ct).Type is { TypeKind: not TypeKind.Error } bound && CacheFromType(bound) is { } fromType)
			return fromType;
		switch (expression) {
			case ParenthesizedExpressionSyntax parenthesized:
				return TraceCache(model, parenthesized.Expression, ct, depth + 1);
			case InvocationExpressionSyntax invocation when model.GetSymbolInfo(invocation, ct).Symbol is IMethodSymbol called:
				// A method that binds declares its return type in source (Tickets(), GetRequiredService<TicketCache>()).
				return CacheFromType(called.ReturnType);
			case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax step }:
				// An unbound builder step: Prepare()'s receiver is the cache itself; any other keeps the builder's cache.
				return TraceCache(model, step.Expression, ct, depth + 1);
			case ObjectCreationExpressionSyntax creation:
				return CacheFromType(model.GetTypeInfo(creation, ct).Type);
			case IdentifierNameSyntax or MemberAccessExpressionSyntax:
				return model.GetSymbolInfo(expression, ct).Symbol switch {
					ILocalSymbol local => TraceLocal(model, local, ct, depth),
					IParameterSymbol parameter => TraceParameter(model, parameter, ct, depth),
					IFieldSymbol field => CacheFromType(field.Type),
					IPropertySymbol property => CacheFromType(property.Type),
					_ => null
				};
		}
		return null;
	}

	/// <summary>An explicitly typed local names its cache; a <c>var</c> one is traced through its initializer.</summary>
	private static (string Name, bool Exact)? TraceLocal(SemanticModel model, ILocalSymbol local, CancellationToken ct, int depth) {
		foreach (var reference in local.DeclaringSyntaxReferences)
			if (reference.GetSyntax(ct) is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } declarator)
				return declaration.Type.IsVar
					? declarator.Initializer is { Value: var value } ? TraceCache(model, value, ct, depth + 1) : null
					: CacheFromType(local.Type);
		return null;
	}

	/// <summary>
	///   A declared parameter names its cache. An implicitly typed lambda parameter (<c>b =&gt; b.WithX(..)</c>) is a
	///   builder over the same cache as the <c>Or</c> / <c>If</c> / <c>Match</c> / <c>Case</c> it is passed to; a
	///   join's filter lambda narrows the other cache and is not traced.
	/// </summary>
	private static (string Name, bool Exact)? TraceParameter(SemanticModel model, IParameterSymbol parameter, CancellationToken ct, int depth) {
		foreach (var reference in parameter.DeclaringSyntaxReferences) {
			if (reference.GetSyntax(ct) is not ParameterSyntax syntax)
				continue;
			if (syntax.Type is not null)
				return CacheFromType(parameter.Type);
			var lambda = syntax.Parent as LambdaExpressionSyntax ?? syntax.Parent?.Parent as LambdaExpressionSyntax;
			if (lambda is { Parent: ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax branch } } }
			    && BranchMethods.Contains(branch.Name.Identifier.ValueText))
				return TraceCache(model, branch.Expression, ct, depth + 1);
		}
		return null;
	}

	/// <summary>
	///   A cache named by a type: a compiled cache class, a partial shell of one, or a type written in source that
	///   does not resolve yet because this run generates it. Builder types carry their cache as a type argument
	///   (<c>CacheQueryBuilderCombined&lt;PreparedQueryDiscriminator&lt;ShowCache&gt;, …&gt;</c>), so those are searched.
	/// </summary>
	private static (string Name, bool Exact)? CacheFromType(ITypeSymbol? type) {
		if (type is null)
			return null;
		if (type.TypeKind == TypeKind.Error)
			return type.Name.Length > 0 && SyntaxFacts.IsValidIdentifier(type.Name) ? (type.Name, false) : null;
		if (type is not INamedTypeSymbol named)
			return null;
		if (DocumentTypeOf(named) is not null || (named.DeclaringSyntaxReferences.Length > 0 && named.Name.EndsWith("Cache", StringComparison.Ordinal)))
			return (named.ToDisplayString(), true);
		foreach (var argument in named.TypeArguments)
			if (CacheFromType(argument) is { } inner)
				return inner;
		return null;
	}

	/// <summary>
	///   Where C# would look a simple type name up from <paramref name="node" />: each enclosing namespace and its
	///   parents, and the namespaces the file and the enclosing namespace declarations import, as "N.Space";
	///   an alias of <paramref name="name" /> as "=Target". Global usings are added by
	///   <see cref="ExecuteDerivedIndexes" />, which sees every file.
	/// </summary>
	private static string LookupScope(SemanticModel model, SyntaxNode node, string name, CancellationToken ct) {
		var scope = new List<string>();
		foreach (var container in node.Ancestors()) {
			SyntaxList<UsingDirectiveSyntax> usings;
			switch (container) {
				case BaseNamespaceDeclarationSyntax ns:
					var parts = ns.Name.ToString().Split('.');
					for (var i = parts.Length; i > 0; i--)
						scope.Add(string.Join(".", parts.Take(i)));
					for (var parent = ns.Parent as BaseNamespaceDeclarationSyntax; parent is not null; parent = parent.Parent as BaseNamespaceDeclarationSyntax)
						scope.Add(parent.Name.ToString());
					usings = ns.Usings;
					break;
				case CompilationUnitSyntax unit:
					usings = unit.Usings;
					break;
				default:
					continue;
			}
			foreach (var directive in usings) {
				if (directive.StaticKeyword.IsKind(SyntaxKind.StaticKeyword) || directive.Name is null)
					continue;
				// A using inside a namespace is relative to it; the namespace exists, so let the model resolve it.
				var target = model.GetSymbolInfo(directive.Name, ct).Symbol?.ToDisplayString()
					?? directive.Name.ToString().Replace("global::", "");
				if (directive.Alias is null)
					scope.Add(target);
				else if (directive.Alias.Name.Identifier.ValueText == name)
					scope.Add("=" + target);
			}
		}
		return string.Join("|", scope);
	}

	/// <summary>
	///   Range or equality from the call's shape (it does not bind): two or more arguments are the optional-bounds
	///   form, and a lambda whose body calls a method on its first parameter is a range builder (<c>rb =&gt; rb.Gte(1)</c>).
	///   Anything else is an equality use.
	/// </summary>
	private static int ClassifyUse(InvocationExpressionSyntax call) {
		var arguments = call.ArgumentList.Arguments;
		if (arguments.Count >= 2)
			return UseRange;
		if (arguments.Count == 1 && arguments[0].Expression is LambdaExpressionSyntax lambda) {
			var parameter = lambda switch {
				SimpleLambdaExpressionSyntax simple => simple.Parameter.Identifier.ValueText,
				ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters.Count: > 0 } p => p.ParameterList.Parameters[0].Identifier.ValueText,
				_ => null
			};
			var receiver = lambda.Body as ExpressionSyntax;
			while (receiver is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax inner })
				receiver = inner.Expression;
			if (parameter is not null && lambda.Body is InvocationExpressionSyntax
			    && receiver is IdentifierNameSyntax { Identifier.ValueText: var id } && id == parameter)
				return UseRange;
		}
		return UseEquality;
	}

	private static readonly DiagnosticDescriptor UntracedWithCall = new(
		"CACHE056",
		"Derived index: cannot tell which cache this call narrows",
		"'{0}' narrows a cache this project generates, but its builder could not be traced to a cache type written in source, so no index was recorded for it; building the query throws if no other query uses {1}. Name the builder's cache in a variable, parameter or field type.",
		"CacheGenerator",
		DiagnosticSeverity.Warning,
		true);

	// ---- 2 + 3. record the uses; in an executable, register the index sets ---------------------------------------

	private static void ExecuteDerivedIndexes(Compilation compilation, ImmutableArray<TypeDeclarationSyntax> types,
		ImmutableArray<(string Cache, int Kind, string Member, int Use, string Scope, Location? Location)> sites, SourceProductionContext context) {
		// The derived caches this run generates, by full name.
		var own = new Dictionary<string, (string FullName, INamedTypeSymbol Document)>(StringComparer.Ordinal);
		foreach (var type in types) {
			if (compilation.GetSemanticModel(type.SyntaxTree).GetDeclaredSymbol(type) is not INamedTypeSymbol document)
				continue;
			var attribute = FindAttribute(document, AttributeNames.DataCache);
			if (attribute is null || !IsDeriveIndexes(document))
				continue;
			var cacheName = GetCacheClassNameFromAttribute(attribute) ?? $"{document.Name}Cache";
			var fullName = $"{document.ContainingNamespace.ToDisplayString()}.{cacheName}";
			own[fullName] = (fullName, document);
		}
		var globalUsings = own.Count == 0 ? new List<string>() : GlobalUsings(compilation);

		// cache full name -> (document, member -> uses)
		var uses = new Dictionary<string, (INamedTypeSymbol Document, SortedDictionary<string, SortedSet<int>> Members)>();
		void Add(string cacheFullName, INamedTypeSymbol document, string member, int use) {
			if (!uses.TryGetValue(cacheFullName, out var entry))
				uses[cacheFullName] = entry = (document, new SortedDictionary<string, SortedSet<int>>(StringComparer.Ordinal));
			if (!entry.Members.TryGetValue(member, out var set))
				entry.Members[member] = set = new SortedSet<int>();
			set.Add(use);
		}

		foreach (var (cache, kind, member, use, scope, location) in sites) {
			var target = kind switch {
				SiteExact => ResolveExactCache(compilation, own, cache),
				SiteByName => ResolveByScope(own, cache, scope, globalUsings),
				_ => null
			};
			if (target is { } t) {
				if (IsDerivedMember(t.Document, member))
					Add(t.FullName, t.Document, member, use);
			} else if (location is not null && own.Values.Any(o => IsDerivedMember(o.Document, member))) {
				context.ReportDiagnostic(Diagnostic.Create(UntracedWithCall, location, "With" + member, member));
			}
		}

		if (uses.Count > 0)
			context.AddSource("PragueIndexUses.g.cs", EmitIndexUseAttributes(uses));

		if (compilation.Options.OutputKind is not (OutputKind.ConsoleApplication or OutputKind.WindowsApplication))
			return;

		// An executable: add what every referenced assembly recorded.
		foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
		foreach (var attribute in assembly.GetAttributes()) {
			if (attribute.AttributeClass?.ToDisplayString() != PragueIndexUseName || attribute.ConstructorArguments.Length != 3)
				continue;
			if (attribute.ConstructorArguments[0].Value is not INamedTypeSymbol cache
			    || attribute.ConstructorArguments[1].Value is not string member
			    || attribute.ConstructorArguments[2].Value is not int use)
				continue;
			var document = DocumentTypeOf(cache);
			if (document is not null && IsDerivedMember(document, member))
				Add(cache.ToDisplayString(), document, member, use);
		}

		if (uses.Count > 0)
			context.AddSource("PragueDerivedIndexRegistrations.g.cs", EmitRegistrations(uses));
	}

	private static (string FullName, INamedTypeSymbol Document)? ResolveExactCache(Compilation compilation,
		Dictionary<string, (string FullName, INamedTypeSymbol Document)> own, string cacheType) {
		if (own.TryGetValue(cacheType, out var local))
			return local; // generated in this run (a hand-written partial shell of it binds by full name)
		var symbol = compilation.GetTypeByMetadataName(cacheType);
		var document = symbol is null ? null : DocumentTypeOf(symbol);
		return document is not null && IsDeriveIndexes(document) ? (cacheType, document) : null;
	}

	/// <summary>
	///   A cache name as written, resolved the way C# will once the cache class exists: an alias of the name first,
	///   else the one generated cache of that name in a namespace the call site can see. None or more than one is
	///   untraceable, which the compiler would reject too.
	/// </summary>
	private static (string FullName, INamedTypeSymbol Document)? ResolveByScope(
		Dictionary<string, (string FullName, INamedTypeSymbol Document)> own, string name, string scope, List<string> globalUsings) {
		var namespaces = new HashSet<string>(globalUsings, StringComparer.Ordinal);
		foreach (var entry in scope.Split('|')) {
			if (entry.StartsWith("=", StringComparison.Ordinal))
				return own.TryGetValue(entry.Substring(1), out var aliased) ? aliased : null;
			if (entry.Length > 0)
				namespaces.Add(entry);
		}
		(string, INamedTypeSymbol)? match = null;
		foreach (var candidate in own.Values) {
			var dot = candidate.FullName.LastIndexOf('.');
			var candidateName = dot < 0 ? candidate.FullName : candidate.FullName.Substring(dot + 1);
			var candidateNamespace = dot < 0 ? "" : candidate.FullName.Substring(0, dot);
			if (candidateName != name || !(candidateNamespace.Length == 0 || namespaces.Contains(candidateNamespace)))
				continue;
			if (match is not null)
				return null;
			match = candidate;
		}
		return match;
	}

	private static List<string> GlobalUsings(Compilation compilation) {
		var namespaces = new List<string>();
		foreach (var tree in compilation.SyntaxTrees)
		foreach (var directive in ((CompilationUnitSyntax)tree.GetRoot()).Usings)
			if (directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword) && directive.Alias is null
			    && directive.Name is not null && !directive.StaticKeyword.IsKind(SyntaxKind.StaticKeyword))
				namespaces.Add(directive.Name.ToString().Replace("global::", ""));
		return namespaces;
	}

	/// <summary>The <c>TValue</c> of a compiled cache class, from its <c>IDataCache&lt;TCache, TKey, TValue&gt;</c>.</summary>
	private static INamedTypeSymbol? DocumentTypeOf(INamedTypeSymbol cache) {
		foreach (var face in cache.AllInterfaces)
			if (face.TypeArguments.Length == 3 && face.ToDisplayString().StartsWith(DataCacheItemPrefix, StringComparison.Ordinal))
				return face.TypeArguments[2] as INamedTypeSymbol;
		return null;
	}

	private static bool IsDerivedMember(INamedTypeSymbol document, string member) {
		foreach (var candidate in GetDerivedMembers(document, GetKeyPropertyName(document), ExplicitlyIndexed(document)))
			if (candidate.Property.Name == member)
				return true;
		return false;
	}

	private static string? GetKeyPropertyName(INamedTypeSymbol document) {
		foreach (var property in document.GetMembers().OfType<IPropertySymbol>())
			if (FindAttribute(property, AttributeNames.DataCacheKey) is not null)
				return property.Name;
		return null;
	}

	/// <summary>Members with an index of their own: an explicit <c>[DataCacheIndex]</c> or a direct foreign key.</summary>
	private static HashSet<string> ExplicitlyIndexed(INamedTypeSymbol document) {
		var names = new HashSet<string>(StringComparer.Ordinal);
		foreach (var indexed in ExtractIndexedProperties(document))
			names.Add(indexed.Property.Name);
		foreach (var foreignKey in ExtractForeignKeyProperties(document, includeMismatched: true))
			names.Add(foreignKey.Property.Name);
		return names;
	}

	private static string EmitIndexUseAttributes(
		Dictionary<string, (INamedTypeSymbol Document, SortedDictionary<string, SortedSet<int>> Members)> uses) {
		var sb = new StringBuilder();
		sb.AppendLine("// <auto-generated/>");
		sb.AppendLine(OutputMarker + " DO NOT EDIT!");
		foreach (var cache in uses.Keys.OrderBy(k => k, StringComparer.Ordinal))
		foreach (var member in uses[cache].Members)
		foreach (var use in member.Value)
			sb.AppendLine($"[assembly: global::Prague.Core.PragueIndexUse(typeof(global::{cache}), \"{member.Key}\", global::Prague.Core.DerivedIndexUse.{(use == UseRange ? "Range" : "Equality")})]");
		return sb.ToString();
	}

	private static string EmitRegistrations(
		Dictionary<string, (INamedTypeSymbol Document, SortedDictionary<string, SortedSet<int>> Members)> uses) {
		var sb = new StringBuilder();
		sb.AppendLine("// <auto-generated/>");
		sb.AppendLine(OutputMarker + " DO NOT EDIT!");
		sb.AppendLine("#pragma warning disable CA2255 // the module initializer is the point: it runs before any cache is constructed");
		sb.AppendLine("namespace Prague.Generated {");
		sb.AppendLine("    internal static class PragueDerivedIndexRegistrations {");
		sb.AppendLine("        [global::System.Runtime.CompilerServices.ModuleInitializer]");
		sb.AppendLine("        internal static void Register() {");
		foreach (var cache in uses.Keys.OrderBy(k => k, StringComparer.Ordinal)) {
			var (document, members) = uses[cache];
			var derived = GetDerivedMembers(document, GetKeyPropertyName(document), ExplicitlyIndexed(document))
				.ToDictionary(m => m.Property.Name, StringComparer.Ordinal);
			sb.AppendLine($"            global::Prague.Core.DerivedIndexes<global::{cache}>.Register(static cache => {{");
			foreach (var member in members) {
				var info = derived[member.Key];
				foreach (var use in member.Value) {
					var create = use == UseRange
						? "CacheRangeIndex"
						: info.IsUnique ? "AddKeyValueIndex" : "CacheKeyValueListIndex";
					var useName = use == UseRange ? "Range" : "Equality";
					sb.AppendLine($"                cache.Cache.TryAddDerivedIndex(\"{member.Key}\", global::Prague.Core.DerivedIndexUse.{useName}, static c => c.{create}(static (key, doc) => doc.{member.Key}));");
				}
			}
			sb.AppendLine("            });");
		}
		sb.AppendLine("        }");
		sb.AppendLine("    }");
		sb.AppendLine("}");
		return sb.ToString();
	}
}
