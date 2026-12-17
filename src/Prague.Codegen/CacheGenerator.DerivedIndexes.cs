namespace Prague.Codegen;

using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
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

	// ---- 2. every project: find the chains -----------------------------------------------------------------------

	private static bool IsBuildFrozenCall(SyntaxNode node)
		=> node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "BuildFrozen" } };

	/// <summary>
	///   The uses of one <c>…Prepare()…BuildFrozen()</c> chain: (cache type name, resolved, member, use). A cache
	///   generated in this same run does not bind yet, so its receiver is an error type and only its name is kept;
	///   <see cref="ExecuteDerivedIndexes" /> matches it against the caches this run generates.
	/// </summary>
	private static ImmutableArray<(string CacheType, bool Resolved, string Member, int Use)> GetIndexUses(
		GeneratorSyntaxContext context, CancellationToken ct) {
		var build = (InvocationExpressionSyntax)context.Node;
		ExpressionSyntax? root = null;
		var expression = ((MemberAccessExpressionSyntax)build.Expression).Expression;
		while (expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access }) {
			if (access.Name.Identifier.ValueText == "Prepare") {
				root = access.Expression;
				break;
			}
			expression = access.Expression;
		}
		if (root is null)
			return ImmutableArray<(string, bool, string, int)>.Empty;

		var type = context.SemanticModel.GetTypeInfo(root, ct).Type;
		if (type is null)
			return ImmutableArray<(string, bool, string, int)>.Empty;
		var resolved = type.TypeKind != TypeKind.Error;
		var cacheType = resolved ? type.ToDisplayString() : type.Name;

		var uses = ImmutableArray.CreateBuilder<(string, bool, string, int)>();
		foreach (var call in build.DescendantNodes().OfType<InvocationExpressionSyntax>()) {
			if (call.Expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name } || name.Length <= 4
			    || !name.StartsWith("With", StringComparison.Ordinal) || !char.IsUpper(name[4]))
				continue;
			uses.Add((cacheType, resolved, name.Substring(4), ClassifyUse(context.SemanticModel, call, ct)));
		}
		return uses.ToImmutable();
	}

	/// <summary>
	///   Range or equality. A bound call says it by its narrower; an unbound one (a cache generated in this run) by
	///   shape: two or more arguments are the optional-bounds form, and a lambda whose body calls a method on its
	///   first parameter is a range builder (<c>rb =&gt; rb.Gte(1)</c>). Anything else is an equality use.
	/// </summary>
	private static int ClassifyUse(SemanticModel model, InvocationExpressionSyntax call, CancellationToken ct) {
		var symbol = model.GetSymbolInfo(call, ct).Symbol as IMethodSymbol;
		if (symbol is not null)
			return symbol.ReturnType.ToDisplayString().Contains("Range") ? UseRange : UseEquality;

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

	// ---- 2 + 3. record the uses; in an executable, register the index sets ---------------------------------------

	private static void ExecuteDerivedIndexes(Compilation compilation, ImmutableArray<TypeDeclarationSyntax> types,
		ImmutableArray<(string CacheType, bool Resolved, string Member, int Use)> sites, SourceProductionContext context) {
		// The derived caches this run generates, by simple and full name.
		var own = new Dictionary<string, (string FullName, INamedTypeSymbol Document)>();
		foreach (var type in types) {
			if (compilation.GetSemanticModel(type.SyntaxTree).GetDeclaredSymbol(type) is not INamedTypeSymbol document)
				continue;
			var attribute = FindAttribute(document, AttributeNames.DataCache);
			if (attribute is null || !IsDeriveIndexes(document))
				continue;
			var cacheName = GetCacheClassNameFromAttribute(attribute) ?? $"{document.Name}Cache";
			var fullName = $"{document.ContainingNamespace.ToDisplayString()}.{cacheName}";
			own[cacheName] = (fullName, document);
			own[fullName] = (fullName, document);
		}

		// cache full name -> (document, member -> uses)
		var uses = new Dictionary<string, (INamedTypeSymbol Document, SortedDictionary<string, SortedSet<int>> Members)>();
		void Add(string cacheFullName, INamedTypeSymbol document, string member, int use) {
			if (!uses.TryGetValue(cacheFullName, out var entry))
				uses[cacheFullName] = entry = (document, new SortedDictionary<string, SortedSet<int>>(StringComparer.Ordinal));
			if (!entry.Members.TryGetValue(member, out var set))
				entry.Members[member] = set = new SortedSet<int>();
			set.Add(use);
		}

		foreach (var (cacheType, resolved, member, use) in sites) {
			var target = ResolveDerivedCache(compilation, own, cacheType, resolved);
			if (target is { } t && IsDerivedMember(t.Document, member))
				Add(t.FullName, t.Document, member, use);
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

	private static (string FullName, INamedTypeSymbol Document)? ResolveDerivedCache(Compilation compilation,
		Dictionary<string, (string FullName, INamedTypeSymbol Document)> own, string cacheType, bool resolved) {
		if (own.TryGetValue(cacheType, out var local))
			return local; // generated in this run, or a hand-written partial shell of one
		if (!resolved)
			return null;
		var symbol = compilation.GetTypeByMetadataName(cacheType);
		var document = symbol is null ? null : DocumentTypeOf(symbol);
		return document is not null && IsDeriveIndexes(document) ? (cacheType, document) : null;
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
