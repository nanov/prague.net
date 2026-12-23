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
	private static readonly string[] JoinPrefixes = { "InnerCountJoinWith", "CountJoinWith", "InnerJoinWith", "JoinWith" };
	private const string DataCacheUniqueName = "Prague.Core.DataCacheUniqueAttribute";
	private const string PragueIndexUseName = "Prague.Core.PragueIndexUseAttribute";
	private const string DataCacheItemPrefix = "Prague.Core.IDataCache<";

	/// <summary>A member a derived cache can be queried by: equality always, range when orderable.</summary>
	private sealed class DerivedMember {
		public IPropertySymbol Property { get; set; } = null!;
		public bool IsUnique { get; set; }
		public bool IsOrderable { get; set; }

		/// <summary>Declared nullable: null rows are left out of its indexes, which are keyed by <see cref="KeyType" />.</summary>
		public bool IsOptional { get; set; }

		/// <summary>A list or array: its index maps each element to the rows holding it, and <c>WithX</c> takes one element.</summary>
		public bool IsCollection { get; set; }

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
			var keyType = UnwrapNullable(property.Type);
			if (IsDerivableCollection(keyType, out var elementType)) {
				members.Add(new DerivedMember {
					Property = property,
					IsCollection = true,
					IsOptional = IsNullableMember(property.Type),
					KeyType = elementType
				});
				continue;
			}
			if (!IsDerivableEqualityType(keyType))
				continue;
			members.Add(new DerivedMember {
				Property = property,
				IsUnique = FindAttribute(property, DataCacheUniqueName) is not null,
				IsOrderable = keyType.TypeKind != TypeKind.Enum && IsBuiltInComparable(keyType),
				IsOptional = IsNullableMember(property.Type),
				HasConstants = keyType.TypeKind == TypeKind.Enum
					|| keyType.SpecialType is not (SpecialType.System_Decimal or SpecialType.System_DateTime or SpecialType.None),
				HasExplicitHasValue = FindAttribute(property, AttributeNames.DataCacheHasValueIndex) is not null,
				HasExplicitNoValue = FindAttribute(property, AttributeNames.DataCacheHasNotValueIndex) is not null,
				KeyType = keyType
			});
		}
		return members;
	}

	private static bool IsNullableMember(ITypeSymbol type)
		=> type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T || type.NullableAnnotation == NullableAnnotation.Annotated;

	/// <summary><c>long?</c> → <c>long</c>, <c>string?</c> → <c>string</c>; anything else unchanged.</summary>
	private static ITypeSymbol UnwrapNullable(ITypeSymbol type)
		=> type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
			? nullable.TypeArguments[0]
			: type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);

	private static bool IsDerivableEqualityType(ITypeSymbol type) {
		if (type.TypeKind == TypeKind.Enum)
			return true;
		return type.SpecialType is SpecialType.System_String or SpecialType.System_Int32 or SpecialType.System_Int64
				or SpecialType.System_Int16 or SpecialType.System_Byte or SpecialType.System_UInt32
				or SpecialType.System_UInt64 or SpecialType.System_Char or SpecialType.System_Decimal
				or SpecialType.System_Boolean or SpecialType.System_DateTime
			|| type.ToDisplayString() is "System.Guid" or "System.DateTimeOffset";
	}

	/// <summary>
	///   A <c>List&lt;T&gt;</c> or <c>T[]</c> of a derivable element type: the shapes the collection index's selector
	///   (an <c>IReadOnlyList&lt;T&gt;</c>) and the <c>WithX</c> emitters both take.
	/// </summary>
	private static bool IsDerivableCollection(ITypeSymbol type, out ITypeSymbol elementType) {
		elementType = null!;
		if (type.SpecialType == SpecialType.System_String || !IsCollectionType(type, out var element) || element is null)
			return false;
		if (type is not IArrayTypeSymbol && type.OriginalDefinition.ToDisplayString() != "System.Collections.Generic.List<T>")
			return false;
		elementType = UnwrapNullable(element);
		return element.NullableAnnotation != NullableAnnotation.Annotated
			&& element.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T
			&& IsDerivableEqualityType(elementType);
	}

	private static string EqualityIndexType(DerivedMember member, string keyTypeName, string documentTypeName) {
		var propertyType = member.KeyTypeName;
		if (member.IsCollection)
			return $"CacheCollectionSymmetricKeyValueListIndex<{keyTypeName}, {documentTypeName}, {propertyType}>";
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
			if (member.IsOrderable) {
				var rangeType = $"CacheRangeIndex<{keyTypeName}, {documentTypeName}, {member.KeyTypeName}>";
				EmitDerivedIndexProperty(sb, rangeType, member.RangeIndexName, name, "Range", cacheClassName);
				// Fixed bounds: the key set derived for exactly those bounds if there is one, else the range index. With
				// both, a prepared query takes the range index: a lambda that captures a variable is read per execution.
				sb.AppendLine("        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]");
				sb.AppendLine($"        public DerivedRangeIndex<{keyTypeName}, {documentTypeName}, {member.KeyTypeName}> {member.RangeIndexName}For<TQueryBuilder>(System.Func<RangeQueryBuilder<{member.KeyTypeName}>, TQueryBuilder> rangeBuilder)");
				sb.AppendLine($"            where TQueryBuilder : struct, IRangeQueryBuilder<{member.KeyTypeName}>");
				sb.AppendLine($"            => Cache.FindDerivedWindow(\"{name}\", rangeBuilder) is {{ }} window ? new(window, Cache.HasDerivedIndex(\"{name}\", global::Prague.Core.DerivedIndexUse.Range) ? {member.RangeIndexName} : null) : new(null, {member.RangeIndexName});");
			}
			if (!member.IsCollection && member.HasConstants)
				sb.AppendLine($"        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]\n"
					+ $"        public CacheKeySetIndex<{keyTypeName}, {documentTypeName}> {member.NotEqualIndexName}({member.KeyTypeName} value)\n"
					+ $"            => Cache.GetDerivedNotEqual(\"{name}\", value, \"{cacheClassName}\");");
			if (member.IsOptional && !member.IsCollection) {
				var keySet = $"CacheKeySetIndex<{keyTypeName}, {documentTypeName}>";
				EmitDerivedIndexProperty(sb, keySet, member.HasValueIndexName, name, "HasValue", cacheClassName);
				EmitDerivedIndexProperty(sb, keySet, member.NoValueIndexName, name, "NoValue", cacheClassName);
			}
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

	/// <summary>
	///   The foreign-key indexes of a derived cache that are derived too, index name → member: every one, direct-form
	///   or dual-form (declared on the other document and hoisted onto this one). The attributes still generate every
	///   <c>JoinWith{T}</c>; the index behind them is built only once a join or filter uses it.
	/// </summary>
	private static Dictionary<string, string> DerivedForeignKeyIndexes(INamedTypeSymbol documentType,
		List<(IPropertySymbol Property, string IndexType, string IndexName, bool IsSymmetric, INamedTypeSymbol? SelectorType, bool FkOnPk)> foreignKeyIndexes) {
		var derived = new Dictionary<string, string>(StringComparer.Ordinal);
		if (!IsDeriveIndexes(documentType))
			return derived;
		foreach (var index in foreignKeyIndexes)
			derived[index.IndexName] = index.Property.Name;
		return derived;
	}

	/// <summary>
	///   The members of a document whose foreign key gets a derived index: its direct-form ones, and those a dual-form
	///   declaration on one of <paramref name="candidates" /> hoists onto it. The cache class emits no index of the
	///   foreign key's own, and so no factory, for a member with an explicit index or a one-to-one selector on the key.
	/// </summary>
	private static IEnumerable<string> ForeignKeyMembers(INamedTypeSymbol document, IEnumerable<INamedTypeSymbol> candidates) {
		var indexed = new HashSet<string>(ExtractIndexedProperties(document)
			.Where(i => i.IndexAttribute is not null && !IsIndexedEnumForeignKey(i.Property))
			.Select(i => i.Property.Name), StringComparer.Ordinal);
		var key = GetKeyPropertyName(document);
		foreach (var fk in ExtractForeignKeyProperties(document))
			if (!indexed.Contains(fk.Property.Name) && !(fk.SelectorType is not null && fk.JoinType == "OneToOne" && fk.Property.Name == key))
				yield return fk.Property.Name;
		foreach (var anchor in candidates)
		foreach (var dual in DualForeignKeys(anchor))
			if (SymbolEqualityComparer.Default.Equals(dual.Holder, document) && !indexed.Contains(dual.Property.Name)
			    && !(dual.OneToOneSelector && dual.Property.Name == key))
				yield return dual.Property.Name;
	}

	/// <summary>
	///   The dual-form foreign keys <paramref name="anchor" /> declares
	///   (<c>[DataCacheForeignKey&lt;T&gt;(joinType, nameof(T.Prop))]</c> on one of its properties): the document holding
	///   the key and its property, kept only when <c>ExtractVirtualForeignKeysOnEntity</c> would hoist it (the property
	///   exists, is public and has the anchor property's type; it reports the rest).
	/// </summary>
	private static IEnumerable<(INamedTypeSymbol Holder, IPropertySymbol Property, bool OneToOneSelector)> DualForeignKeys(INamedTypeSymbol anchor) {
		foreach (var anchorProperty in anchor.GetMembers().OfType<IPropertySymbol>())
		foreach (var attribute in anchorProperty.GetAttributes()) {
			if (attribute.AttributeClass is not { } attributeClass || attribute.ConstructorArguments.Length != 2)
				continue;
			var name = attributeClass.OriginalDefinition.ToDisplayString();
			if (name is not (AttributeNames.DataCacheForeignKey or AttributeNames.DataCacheForeignKeySelector))
				continue;
			if (attributeClass.TypeArguments.FirstOrDefault() is not INamedTypeSymbol holder || SymbolEqualityComparer.Default.Equals(holder, anchor))
				continue;
			if (attribute.ConstructorArguments[1].Value is not string propertyName)
				continue;
			var property = holder.GetMembers(propertyName).OfType<IPropertySymbol>().FirstOrDefault(p => p.DeclaredAccessibility == Accessibility.Public);
			if (property is not null && SymbolEqualityComparer.Default.Equals(property.Type, anchorProperty.Type))
				yield return (holder, property, name == AttributeNames.DataCacheForeignKeySelector && GetForeignKeyJoinType(attribute) == "OneToOne");
		}
	}

	private static readonly System.Text.RegularExpressions.Regex ReadonlyIndexField =
		new(@"^        public readonly (?<type>.+) (?<name>\w+);\r?$", System.Text.RegularExpressions.RegexOptions.Multiline);

	private static readonly System.Text.RegularExpressions.Regex IndexInitializer =
		new(@"^            (?<name>\w+) = (?<create>Cache\..+);\r?\n", System.Text.RegularExpressions.RegexOptions.Multiline);

	private static readonly System.Text.RegularExpressions.Regex IndexStatistics =
		new(@"^            DataCacheStatisticsMarshall\.AddIndex\(_statistics, ""(?<name>\w+)"",.*\r?\n", System.Text.RegularExpressions.RegexOptions.Multiline);

	/// <summary>
	///   Turns the derived foreign-key index fields emitted since <paramref name="start" /> into properties that read
	///   the derived index, once, the first time a join or filter needs it. Every join reads the index by that name,
	///   so none of them changes.
	/// </summary>
	private static void RewriteDerivedForeignKeyFields(StringBuilder sb, int start, Dictionary<string, string> derived, string cacheClassName) {
		var emitted = sb.ToString(start, sb.Length - start);
		var rewritten = ReadonlyIndexField.Replace(emitted, match => {
			var name = match.Groups["name"].Value;
			if (!derived.TryGetValue(name, out var member))
				return match.Value;
			var type = match.Groups["type"].Value;
			var field = "_" + char.ToLowerInvariant(name[0]) + name.Substring(1);
			return $"        private {type}? {field};\n"
				+ $"        public {type} {name} => {field} ??= Cache.GetDerivedIndex<{type}>(\"{member}\", global::Prague.Core.DerivedIndexUse.ForeignKey, \"{cacheClassName}\");";
		});
		sb.Length = start;
		sb.Append(rewritten);
	}

	/// <summary>
	///   Takes the derived foreign-key indexes' initializers (and statistics lines) out of the constructor text emitted
	///   since <paramref name="start" />; each becomes a factory the executable's registration calls.
	/// </summary>
	private static List<(string Member, string Create)> TakeDerivedForeignKeyInitializers(StringBuilder sb, int start,
		Dictionary<string, string> derived) {
		var factories = new List<(string Member, string Create)>();
		var emitted = sb.ToString(start, sb.Length - start);
		emitted = IndexInitializer.Replace(emitted, match => {
			if (!derived.TryGetValue(match.Groups["name"].Value, out var member))
				return match.Value;
			factories.Add((member, match.Groups["create"].Value));
			return "";
		});
		emitted = IndexStatistics.Replace(emitted, match => derived.ContainsKey(match.Groups["name"].Value) ? "" : match.Value);
		sb.Length = start;
		sb.Append(emitted);
		return factories;
	}

	private static string DerivedForeignKeyFactoryName(string member) => "CreateDerivedForeignKeyIndex" + member;

	private static void EmitDerivedForeignKeyFactories(StringBuilder sb, List<(string Member, string Create)> factories,
		string keyTypeName, string documentTypeName) {
		foreach (var (member, create) in factories) {
			sb.AppendLine();
			sb.AppendLine("        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]");
			sb.AppendLine($"        public static object {DerivedForeignKeyFactoryName(member)}(global::Prague.Core.InMemoryDataCache<{keyTypeName}, {documentTypeName}> Cache) => {create};");
		}
	}

	/// <summary>
	///   The <c>WithX</c> families of the derived members, prepared and eager (<c>Query()</c>, and the builder a
	///   join's filter callback gets), over the existing emitters.
	/// </summary>
	private static void EmitDerivedPreparedExtensions(StringBuilder sb, List<DerivedMember> members, string cacheClassName,
		string keyTypeName, string documentTypeName, bool collectionOverloads) {
		if (members.Count == 0)
			return;
		var indexes = new List<(IPropertySymbol Property, AttributeData IndexAttribute, string IndexType, string IndexName, string? CustomIndexName)>();
		var hasValue = new List<(IPropertySymbol Property, AttributeData Attribute, string IndexName)>();
		var noValue = new List<(IPropertySymbol Property, AttributeData Attribute, string IndexName)>();
		var notEqual = new List<(IPropertySymbol Property, string IndexName)>();
		foreach (var member in members) {
			if (!member.IsCollection && member.HasConstants)
				notEqual.Add((member.Property, member.NotEqualIndexName));
			indexes.Add((member.Property, null!, member.IsUnique ? "Unique" : "Many", member.EqualityIndexName, null));
			if (member.IsOrderable)
				indexes.Add((member.Property, null!, "Range", member.RangeIndexName, null));
			if (member.IsOptional && !member.IsCollection) {
				if (!member.HasExplicitHasValue)
					hasValue.Add((member.Property, null!, member.HasValueIndexName));
				if (!member.HasExplicitNoValue)
					noValue.Add((member.Property, null!, member.NoValueIndexName));
			}
		}
		GenerateCombinedBuilderExtensions(sb, cacheClassName, indexes,
			new(), hasValue, noValue, new(), new(), new(), new(), new(),
			hasKeyProperty: true, keyPropertyName: null, keyPropertyAlreadyIndexed: true, hasGlobalKeyIndex: false, isKeyValueType: false,
			keyTypeName, documentTypeName, collectionOverloads, $"{cacheClassName}{DerivedEagerExtensionsSuffix}", unwrapNullable: true,
			preparedExtensionClassName: $"{cacheClassName}{DerivedExtensionsSuffix}", derivedWindows: true,
			notEqualProperties: notEqual);
	}

	// ---- 2. every project: find every WithX call ------------------------------------------------------------------

	private const int SiteExact = 0;   // Cache is the cache class's full name
	private const int SiteByName = 1;  // Cache is the name as written; Scope holds what C# lookup would search
	private const int SiteUnknown = 2; // the receiver could not be traced to a cache
	private const string DerivedExtensionsSuffix = "DerivedPreparedQueryExtensions";
	private const string DerivedEagerExtensionsSuffix = "DerivedQueryExtensions";

	/// <summary>The cache a derived <c>WithX</c>'s extension class belongs to, or null for any other class.</summary>
	private static string? DerivedHostCache(INamedTypeSymbol host) {
		foreach (var suffix in new[] { DerivedExtensionsSuffix, DerivedEagerExtensionsSuffix })
			if (host.Name.EndsWith(suffix, StringComparison.Ordinal))
				return $"{host.ContainingNamespace.ToDisplayString()}.{host.Name.Substring(0, host.Name.Length - suffix.Length)}";
		return null;
	}
	private static readonly string[] ForeignKeyExtensionsSuffixes = { "PreparedQueryExtensions", "QueryExtensions" };

	/// <summary>The <c>[DataCache]</c> documents a bound join's return type names, by metadata name.</summary>
	private static void CollectDocuments(ITypeSymbol type, SortedSet<string> documents, int depth) {
		if (depth > 16 || type is not INamedTypeSymbol named)
			return;
		if (FindAttribute(named, AttributeNames.DataCache) is not null)
			documents.Add(MetadataName(named));
		foreach (var argument in named.TypeArguments)
			CollectDocuments(argument, documents, depth + 1);
	}

	private static string MetadataName(INamedTypeSymbol type)
		=> type.ContainingType is { } outer ? MetadataName(outer) + "+" + type.MetadataName
			: type.ContainingNamespace.IsGlobalNamespace ? type.MetadataName
			: type.ContainingNamespace.ToDisplayString() + "." + type.MetadataName;
	private static readonly HashSet<string> BranchMethods = new(StringComparer.Ordinal) { "Or", "If", "IfElse", "Match", "Case", "Default" };

	private static bool IsWithCall(SyntaxNode node)
		=> node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name } }
			&& (MemberOf(name) is not null || JoinTargetOf(name) is not null);

	/// <summary>The <c>{T}[By{Prop}]</c> part of a <c>JoinWith</c> / <c>InnerJoinWith</c> / <c>CountJoinWith</c> name, or null.</summary>
	private static string? JoinTargetOf(string name) {
		foreach (var prefix in JoinPrefixes)
			if (name.Length > prefix.Length && name.StartsWith(prefix, StringComparison.Ordinal) && char.IsUpper(name[prefix.Length]))
				return name.Substring(prefix.Length);
		return null;
	}

	/// <summary>The member a <c>WithX</c> / <c>WithoutX</c> name narrows, or null.</summary>
	private static string? MemberOf(string name)
		=> name.Length > 7 && name.StartsWith("Without", StringComparison.Ordinal) && char.IsUpper(name[7]) ? name.Substring(7)
			: name.Length > 4 && name.StartsWith("With", StringComparison.Ordinal) && char.IsUpper(name[4]) ? name.Substring(4)
			: null;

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
		var methodName = access.Name.Identifier.ValueText;
		var model = context.SemanticModel;
		var info = model.GetSymbolInfo(call, ct);
		var method = info.Symbol as IMethodSymbol ?? info.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();

		// A join: the receiver's cache and the name are resolved against the foreign keys later. A bound one also
		// names, in its return type, the documents on both sides, which a reverse join needs from metadata.
		if (JoinTargetOf(methodName) is { } target) {
			var joined = TraceCache(model, access.Expression, ct, 0);
			if (joined is null)
				return ImmutableArray<(string, int, string, int, string, Location?)>.Empty;
			var documents = new SortedSet<string>(StringComparer.Ordinal);
			if (method is not null)
				CollectDocuments(method.ReturnType, documents, 0);
			var encoded = target + (documents.Count > 0 ? "|" + string.Join("|", documents) : "");
			return ImmutableArray.Create(joined.Value.Exact
				? (joined.Value.Name, SiteExact, encoded, UseJoin, "", (Location?)null)
				: (joined.Value.Name, SiteByName, encoded, UseJoin, LookupScope(model, call, BaseCacheName(joined.Value.Name), ct), (Location?)null));
		}

		var member = MemberOf(methodName)!;
		var without = methodName.StartsWith("Without", StringComparison.Ordinal);
		if (method is not null) {
			var host = method.ContainingType;
			if (host is null)
				return ImmutableArray<(string, int, string, int, string, Location?)>.Empty;
			// A foreign key's own WithX lives with the cache's other extensions: a candidate foreign-key use, kept
			// only if the member is a derived foreign key of that cache.
			var cache = DerivedHostCache(host);
			if (cache is null) {
				foreach (var suffix in ForeignKeyExtensionsSuffixes)
					if (host.Name.EndsWith(suffix, StringComparison.Ordinal))
						return ImmutableArray.Create(($"{host.ContainingNamespace.ToDisplayString()}.{host.Name.Substring(0, host.Name.Length - suffix.Length)}",
							SiteExact, member, UseForeignKey, "", (Location?)null));
				return ImmutableArray<(string, int, string, int, string, Location?)>.Empty;
			}
			// The method's own parameters tell: none, a range builder or two bounds and more, or a value. Not the return
			// type: a prepared one also names every narrower earlier in the chain, the document and the joined types.
			var declared = (method.ReducedFrom ?? method).OriginalDefinition.Parameters;
			var parameters = declared.Length - 1; // less the builder
			var use = without ? (parameters == 0 ? UseNoValue : UseNotEqual)
				: parameters == 0 ? UseHasValue
				: parameters >= 2 || TakesRangeBuilder(declared[1].Type) ? UseRange
				: UseEquality;
			if (use == UseRange && ConstantWindow(model, call, ct) is { } boundWindow) {
				use = UseWindow;
				member += WindowMark + boundWindow;
			}
			if (use == UseNotEqual)
				return ImmutableArray.Create(NotEqualSite(model, call, cache, SiteExact, member, "", ct));
			return ImmutableArray.Create((cache, SiteExact, member, use, "", (Location?)null));
		}

		var classified = without ? (call.ArgumentList.Arguments.Count == 0 ? UseNoValue : UseNotEqual)
			: call.ArgumentList.Arguments.Count == 0 ? UseHasValue : ClassifyUse(call);
		if (classified == UseRange && ConstantWindow(model, call, ct) is { } window) {
			classified = UseWindow;
			member += WindowMark + window;
		}
		var found = TraceCache(model, access.Expression, ct, 0);
		if (found is null)
			return ImmutableArray.Create(("", SiteUnknown, member, classified, "", (Location?)access.Name.GetLocation()));
		var (name, exact) = found.Value;
		if (classified == UseNotEqual)
			return ImmutableArray.Create(exact
				? NotEqualSite(model, call, name, SiteExact, member, "", ct)
				: NotEqualSite(model, call, name, SiteByName, member, LookupScope(model, call, BaseCacheName(name), ct), ct));
		return ImmutableArray.Create(exact
			? (name, SiteExact, member, classified, "", (Location?)null)
			: (name, SiteByName, member, classified, LookupScope(model, call, BaseCacheName(name), ct), (Location?)access.Name.GetLocation()));
	}

	/// <summary>A <c>Func&lt;RangeQueryBuilder&lt;T&gt;, …&gt;</c>.</summary>
	private static bool TakesRangeBuilder(ITypeSymbol type)
		=> type is INamedTypeSymbol { Name: "Func", TypeArguments: { Length: > 0 } arguments } && arguments[0].Name == "RangeQueryBuilder";

	/// <summary>Separates a traced cache from the joins its builder went through: <c>"TicketCache&gt;Show"</c>.</summary>
	private const char JoinStep = '>';

	private static string BaseCacheName(string traced) {
		var step = traced.IndexOf(JoinStep);
		return step < 0 ? traced : traced.Substring(0, step);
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
			if (lambda is not { Parent: ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax branch } } })
				continue;
			var branchName = branch.Name.Identifier.ValueText;
			if (BranchMethods.Contains(branchName))
				return TraceCache(model, branch.Expression, ct, depth + 1);
			// A join's filter narrows the joined cache: the receiver's cache, then the join's far side, which
			// ExecuteDerivedIndexes resolves through the foreign keys ("Receiver>Target").
			if (JoinTargetOf(branchName) is { } joinTarget && TraceCache(model, branch.Expression, ct, depth + 1) is { } receiver)
				return (receiver.Name + JoinStep + joinTarget, receiver.Exact);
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
	///   The window of a range with fixed, constant bounds, <c>rb =&gt; rb.Gt(0).Lte(Max)</c>, encoded as
	///   <c>lowerType, lower, upperType, upper</c> (types as <c>RangeValueType</c>, bounds as C# constants); null for any
	///   other range.
	/// </summary>
	private static string? ConstantWindow(SemanticModel model, InvocationExpressionSyntax call, CancellationToken ct) {
		var arguments = call.ArgumentList.Arguments;
		if (arguments.Count != 1)
			return null;
		var parameter = arguments[0].Expression switch {
			SimpleLambdaExpressionSyntax simple => simple.Parameter.Identifier.ValueText,
			ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters.Count: 1 } p => p.ParameterList.Parameters[0].Identifier.ValueText,
			_ => null
		};
		if (parameter is null || ((LambdaExpressionSyntax)arguments[0].Expression).Body is not InvocationExpressionSyntax body)
			return null;
		int lowerType = 0, upperType = 0;
		string lower = "null", upper = "null";
		ExpressionSyntax receiver = body;
		while (receiver is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access, ArgumentList.Arguments.Count: 1 } step) {
			var bound = step.ArgumentList.Arguments[0].Expression;
			var constant = model.GetConstantValue(bound, ct);
			if (!constant.HasValue || constant.Value is null || ConstantLiteral(constant.Value, model.GetTypeInfo(bound, ct).Type) is not { } literal)
				return null;
			switch (access.Name.Identifier.ValueText) {
				case "Gt" or "Gte" when lowerType == 0:
					lowerType = access.Name.Identifier.ValueText == "Gt" ? 1 : 2;
					lower = literal;
					break;
				case "Lt" or "Lte" when upperType == 0:
					upperType = access.Name.Identifier.ValueText == "Lt" ? 1 : 2;
					upper = literal;
					break;
				default:
					return null;
			}
			receiver = access.Expression;
		}
		if (receiver is not IdentifierNameSyntax { Identifier.ValueText: var id } || id != parameter || lowerType + upperType == 0)
			return null;
		return string.Join(WindowPart.ToString(), lowerType, lower, upperType, upper);
	}

	/// <summary>
	///   A constant as a C# expression of its own type, valid as an attribute argument: <c>(global::System.Int32)(0)</c>,
	///   <c>"x"</c>. Null for what an attribute cannot hold (decimal) or a literal cannot spell (NaN, infinity).
	/// </summary>
	private static string? ConstantLiteral(object value, ITypeSymbol? type) {
		if (type is null)
			return null;
		if (type.TypeKind == TypeKind.Enum)
			return $"({type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})({SymbolDisplay.FormatPrimitive(value, false, false)})";
		switch (value) {
			case string text:
				return SymbolDisplay.FormatLiteral(text, true);
			case char c:
				return SymbolDisplay.FormatLiteral(c, true);
			case bool b:
				return b ? "true" : "false";
			case decimal:
				return null;
			case double d when double.IsNaN(d) || double.IsInfinity(d):
				return null;
			case float f when float.IsNaN(f) || float.IsInfinity(f):
				return null;
		}
		return $"({type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})({SymbolDisplay.FormatPrimitive(value, false, false)})";
	}

	/// <summary>
	///   A <c>WithoutX(value)</c> site: the member carries the constant (<c>Severity\u0003"info"</c>); a value that is not
	///   a constant keeps the bare member and the argument's location, for CACHE057.
	/// </summary>
	private static (string Cache, int Kind, string Member, int Use, string Scope, Location? Location) NotEqualSite(SemanticModel model,
		InvocationExpressionSyntax call, string cache, int kind, string member, string scope, CancellationToken ct) {
		var argument = call.ArgumentList.Arguments[0].Expression;
		var constant = model.GetConstantValue(argument, ct);
		return constant.HasValue && constant.Value is not null && ConstantLiteral(constant.Value, model.GetTypeInfo(argument, ct).Type) is { } literal
			? (cache, kind, member + NotEqualMark + literal, UseNotEqual, scope, null)
			: (cache, kind, member, UseNotEqual, scope, argument.GetLocation());
	}

	private static readonly DiagnosticDescriptor NonConstantWithout = new(
		"CACHE057",
		"Derived index: WithoutX needs a constant",
		"'Without{0}' is given a value that is not a constant, so no index was recorded for it and building the query throws unless another query passes the same constant. Pass a constant, or narrow with an Or of With{0} values.",
		"CacheGenerator",
		DiagnosticSeverity.Warning,
		true);

	/// <summary>A recorded window bound back as the literal it was written from: <c>"null"</c> for an open bound.</summary>
	private static string? RecordedBound(TypedConstant bound)
		=> bound.IsNull || bound.Value is null ? "null" : ConstantLiteral(bound.Value, bound.Type);

	/// <summary>
	///   Range or equality from the call's shape (it does not bind): two or more arguments are the optional-bounds
	///   form, and a lambda returning range bounds chained on its first parameter is a range builder
	///   (<c>rb =&gt; rb.Gte(1)</c>, from any <c>return</c> or conditional branch). Anything else is an equality use: a
	///   one-parameter lambda that goes through a method of the user's own cannot be told from <c>a =&gt; a.GetCode()</c>.
	/// </summary>
	private static int ClassifyUse(InvocationExpressionSyntax call) {
		var arguments = call.ArgumentList.Arguments;
		if (arguments.Count >= 2)
			return UseRange;
		if (arguments.Count == 1 && arguments[0].Expression is LambdaExpressionSyntax lambda) {
			// (rb, args) => …: only a range overload takes two parameters.
			if (lambda is ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters.Count: 2 })
				return UseRange;
			var parameter = lambda switch {
				SimpleLambdaExpressionSyntax simple => simple.Parameter.Identifier.ValueText,
				ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters.Count: > 0 } p => p.ParameterList.Parameters[0].Identifier.ValueText,
				_ => null
			};
			if (parameter is not null && ReturnedBy(lambda).Any(result => IsBoundChain(result, parameter)))
				return UseRange;
		}
		return UseEquality;
	}

	/// <summary>The expressions a lambda can return, its nested functions' own returns left out.</summary>
	private static IEnumerable<ExpressionSyntax> ReturnedBy(LambdaExpressionSyntax lambda) {
		if (lambda.Body is ExpressionSyntax body)
			return Results(body);
		return lambda.Body.DescendantNodes(static n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
			.OfType<ReturnStatementSyntax>()
			.Where(static r => r.Expression is not null)
			.SelectMany(static r => Results(r.Expression!));

		static IEnumerable<ExpressionSyntax> Results(ExpressionSyntax expression) => expression switch {
			ParenthesizedExpressionSyntax parenthesized => Results(parenthesized.Expression),
			ConditionalExpressionSyntax conditional => Results(conditional.WhenTrue).Concat(Results(conditional.WhenFalse)),
			SwitchExpressionSyntax choice => choice.Arms.SelectMany(static arm => Results(arm.Expression)),
			_ => new[] { expression }
		};
	}

	/// <summary><c>rb.Gte(a).Lt(b)</c>: range bounds, one or more, chained on <paramref name="parameter" />.</summary>
	private static bool IsBoundChain(ExpressionSyntax expression, string parameter) {
		var current = expression;
		while (current is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax step } && RangeBounds.Contains(step.Name.Identifier.ValueText))
			current = step.Expression;
		return current != expression && current is IdentifierNameSyntax { Identifier.ValueText: var id } && id == parameter;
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
		ImmutableArray<(string Cache, int Kind, string Member, int Use, string Scope, Location? Location)> sites,
		ImmutableArray<string> globalUsings, SourceProductionContext context) {
		// The caches this run generates, by full name; derived or not (a reverse join from a plain cache can need a
		// derived cache's foreign-key index).
		var own = new Dictionary<string, (string FullName, INamedTypeSymbol Document)>(StringComparer.Ordinal);
		foreach (var type in types) {
			if (compilation.GetSemanticModel(type.SyntaxTree).GetDeclaredSymbol(type) is not INamedTypeSymbol document)
				continue;
			if (CacheFullNameOf(document) is { } fullName)
				own[fullName] = (fullName, document);
		}
		var ownDocuments = own.Values.Select(o => o.Document).ToList();
		// A foreign-key member: of a cache this run generates, direct or dual-form among its documents; of a compiled
		// one, the member its project emitted the index factory for (a dual form's anchor need not be visible here).
		bool IsForeignKeyMember((string FullName, INamedTypeSymbol Document) target, string member)
			=> own.ContainsKey(target.FullName)
				? IsDerivedForeignKeyMember(target.Document, member, ownDocuments)
				: HasDerivedForeignKeyFactory(compilation.GetTypeByMetadataName(target.FullName), member);
		// A document's derived members, built once per run rather than once per call site.
		var derivedMembers = new Dictionary<INamedTypeSymbol, HashSet<string>>(SymbolEqualityComparer.Default);
		bool IsDerivedMember(INamedTypeSymbol document, string member) {
			if (!derivedMembers.TryGetValue(document, out var names))
				derivedMembers[document] = names = new HashSet<string>(
					GetDerivedMembers(document, GetKeyPropertyName(document), ExplicitlyIndexed(document, ownDocuments)).Select(m => m.Property.Name),
					StringComparer.Ordinal);
			return names.Contains(member);
		}

		// cache full name -> (document, member -> uses); a window is its own entry, "Stock\u0001<window>" -> Window
		var uses = new Dictionary<string, (INamedTypeSymbol Document, SortedDictionary<string, SortedSet<int>> Members)>();
		void Add(string cacheFullName, INamedTypeSymbol document, string member, int use) {
			if (!uses.TryGetValue(cacheFullName, out var entry))
				uses[cacheFullName] = entry = (document, new SortedDictionary<string, SortedSet<int>>(StringComparer.Ordinal));
			if (!entry.Members.TryGetValue(member, out var set))
				entry.Members[member] = set = new SortedSet<int>();
			set.Add(use);
		}

		foreach (var (cache, kind, member, use, scope, location) in sites) {
			var baseMember = member.Split(WindowMark, NotEqualMark)[0];
			var nonConstant = use == UseNotEqual && baseMember == member; // WithoutX(value) whose value is not a constant
			var steps = cache.Split(JoinStep);
			var receiver = kind switch {
				SiteExact => ResolveExactCache(compilation, own, steps[0]),
				SiteByName => ResolveByScope(own, steps[0], scope, globalUsings),
				_ => null
			};
			var targets = new List<(string FullName, INamedTypeSymbol Document)>();
			if (receiver is { } r)
				targets.Add(r);
			for (var i = 1; i < steps.Length; i++)
				targets = targets.SelectMany(t => JoinedDocuments(own, t.Document, steps[i]))
					.Select(d => (CacheFullNameOf(d)!, d))
					.ToList();
			foreach (var t in targets) {
				if (use == UseJoin) {
					// Only a foreign key whose cache emitted a factory: one with an explicit index joins through that.
					foreach (var (cacheFullName, document, foreignKey) in ResolveJoin(compilation, own, t, member))
						if (IsForeignKeyMember((cacheFullName, document), foreignKey))
							Add(cacheFullName, document, foreignKey, UseForeignKey);
				} else if (IsForeignKeyMember(t, member)) {
					Add(t.FullName, t.Document, member, UseForeignKey);
				} else if (use != UseForeignKey && IsDeriveIndexes(t.Document) && IsDerivedMember(t.Document, baseMember)) {
					if (nonConstant)
						context.ReportDiagnostic(Diagnostic.Create(NonConstantWithout, location, member));
					else
						Add(t.FullName, t.Document, member, use);
				}
			}
			if (targets.Count == 0 && location is not null && own.Values.Any(o => IsDeriveIndexes(o.Document) && IsDerivedMember(o.Document, baseMember))) {
				context.ReportDiagnostic(Diagnostic.Create(UntracedWithCall, location, (use is UseNoValue or UseNotEqual ? "Without" : "With") + baseMember, baseMember));
			}
		}

		if (uses.Count > 0)
			context.AddSource("PragueIndexUses.g.cs", EmitIndexUseAttributes(uses));

		if (compilation.Options.OutputKind is not (OutputKind.ConsoleApplication or OutputKind.WindowsApplication))
			return;

		// An executable: add what every referenced assembly recorded.
		foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
		foreach (var attribute in assembly.GetAttributes()) {
			var arguments = attribute.ConstructorArguments;
			if (attribute.AttributeClass?.ToDisplayString() != PragueIndexUseName || arguments.Length is not (3 or 4 or 7))
				continue;
			if (arguments[0].Value is not INamedTypeSymbol cache
			    || arguments[1].Value is not string member
			    || arguments[2].Value is not int use)
				continue;
			var document = DocumentTypeOf(cache);
			if (document is null || !(use == UseForeignKey ? HasDerivedForeignKeyFactory(cache, member) : IsDerivedMember(document, member)))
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
		return document is not null ? (cacheType, document) : null;
	}

	/// <summary>The full name of the cache class generated for a <c>[DataCache]</c> document, or null.</summary>
	private static string? CacheFullNameOf(INamedTypeSymbol document) {
		var attribute = FindAttribute(document, AttributeNames.DataCache);
		if (attribute is null)
			return null;
		var cacheName = GetCacheClassNameFromAttribute(attribute) ?? $"{document.Name}Cache";
		return document.ContainingNamespace.IsGlobalNamespace ? cacheName : $"{document.ContainingNamespace.ToDisplayString()}.{cacheName}";
	}

	private static bool IsDerivedForeignKeyMember(INamedTypeSymbol document, string member, IEnumerable<INamedTypeSymbol> candidates)
		=> IsDeriveIndexes(document) && ForeignKeyMembers(document, candidates).Contains(member);

	/// <summary>A compiled derived cache's foreign-key member: its project emitted the index factory for it.</summary>
	private static bool HasDerivedForeignKeyFactory(INamedTypeSymbol? cache, string member)
		=> cache is not null && !cache.GetMembers(DerivedForeignKeyFactoryName(member)).IsEmpty;

	/// <summary>
	///   The documents on the far side of a <c>JoinWith{T}[By{Prop}]</c> from <paramref name="receiver" />: the target
	///   of a matching forward foreign key, the declaring document of a matching reverse one.
	/// </summary>
	private static IEnumerable<INamedTypeSymbol> JoinedDocuments(Dictionary<string, (string FullName, INamedTypeSymbol Document)> own,
		INamedTypeSymbol receiver, string target) {
		foreach (var fk in ExtractForeignKeyProperties(receiver))
			if (fk.ReferencedType is { } referenced && target == referenced.Name + ForeignKeyJoinSuffix(receiver, fk.Property, referenced))
				yield return referenced;
		foreach (var entry in own.Values)
		foreach (var fk in ExtractForeignKeyProperties(entry.Document))
			if (SymbolEqualityComparer.Default.Equals(fk.ReferencedType, receiver)
			    && target == entry.Document.Name + ForeignKeyJoinSuffix(entry.Document, fk.Property, receiver))
				yield return entry.Document;
		// Dual form: forward from the holder to the anchor, reverse from the anchor (always plain JoinWith{T}).
		foreach (var entry in own.Values)
		foreach (var dual in DualForeignKeys(entry.Document))
			if (SymbolEqualityComparer.Default.Equals(dual.Holder, receiver)
			    && target == entry.Document.Name + ForeignKeyJoinSuffix(receiver, dual.Property, entry.Document))
				yield return entry.Document;
		foreach (var dual in DualForeignKeys(receiver))
			if (target == dual.Holder.Name)
				yield return dual.Holder;
	}

	/// <summary>
	///   The derived foreign keys a <c>JoinWith{T}[By{Prop}]</c> call on <paramref name="receiver" /> joins through,
	///   named the way the generator names the join: forward, a foreign key of the receiver's document whose target is
	///   <c>T</c>; reverse, a foreign key of document <c>T</c> whose target is the receiver's document. The candidates
	///   for <c>T</c> are the documents this run generates and those the bound call's type named.
	/// </summary>
	private static IEnumerable<(string CacheFullName, INamedTypeSymbol Document, string Member)> ResolveJoin(Compilation compilation,
		Dictionary<string, (string FullName, INamedTypeSymbol Document)> own, (string FullName, INamedTypeSymbol Document) receiver,
		string encoded) {
		var parts = encoded.Split('|');
		var target = parts[0];
		var receiverDocument = receiver.Document;

		if (IsDeriveIndexes(receiverDocument))
			foreach (var fk in ExtractForeignKeyProperties(receiverDocument))
				if (fk.ReferencedType is { } referenced
				    && target == referenced.Name + ForeignKeyJoinSuffix(receiverDocument, fk.Property, referenced))
					yield return (receiver.FullName, receiverDocument, fk.Property.Name);

		var candidates = new List<INamedTypeSymbol>();
		foreach (var entry in own.Values)
			candidates.Add(entry.Document);
		for (var i = 1; i < parts.Length; i++)
			if (compilation.GetTypeByMetadataName(parts[i]) is { } named && !candidates.Contains(named, SymbolEqualityComparer.Default))
				candidates.Add(named);
		foreach (var declaring in candidates) {
			if (!IsDeriveIndexes(declaring) || CacheFullNameOf(declaring) is not { } declaringCache)
				continue;
			foreach (var fk in ExtractForeignKeyProperties(declaring))
				if (SymbolEqualityComparer.Default.Equals(fk.ReferencedType, receiverDocument)
				    && target == declaring.Name + ForeignKeyJoinSuffix(declaring, fk.Property, receiverDocument))
					yield return (declaringCache, declaring, fk.Property.Name);
		}

		// Dual form, forward: the receiver holds the key an anchor among the candidates declared; the join is named
		// as a direct one's. Reverse: the receiver is the anchor, and its join to the holder is plain JoinWith{T}.
		if (IsDeriveIndexes(receiverDocument))
			foreach (var anchor in candidates)
			foreach (var dual in DualForeignKeys(anchor))
				if (SymbolEqualityComparer.Default.Equals(dual.Holder, receiverDocument)
				    && target == anchor.Name + ForeignKeyJoinSuffix(receiverDocument, dual.Property, anchor))
					yield return (receiver.FullName, receiverDocument, dual.Property.Name);
		foreach (var dual in DualForeignKeys(receiverDocument))
			if (target == dual.Holder.Name && IsDeriveIndexes(dual.Holder) && CacheFullNameOf(dual.Holder) is { } holderCache)
				yield return (holderCache, dual.Holder, dual.Property.Name);
	}

	/// <summary>
	///   A cache name as written, resolved the way C# will once the cache class exists: an alias of the name first,
	///   else the one generated cache of that name in a namespace the call site can see. None or more than one is
	///   untraceable, which the compiler would reject too.
	/// </summary>
	private static (string FullName, INamedTypeSymbol Document)? ResolveByScope(
		Dictionary<string, (string FullName, INamedTypeSymbol Document)> own, string name, string scope, ImmutableArray<string> globalUsings) {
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

	/// <summary>A <c>global using Some.Namespace;</c>: neither an alias nor <c>static</c>.</summary>
	private static bool IsGlobalNamespaceUsing(SyntaxNode node)
		=> node is UsingDirectiveSyntax { Alias: null, Name: not null } directive
			&& directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword) && !directive.StaticKeyword.IsKind(SyntaxKind.StaticKeyword);

	/// <summary>The <c>TValue</c> of a compiled cache class, from its <c>IDataCache&lt;TCache, TKey, TValue&gt;</c>.</summary>
	private static INamedTypeSymbol? DocumentTypeOf(INamedTypeSymbol cache) {
		foreach (var face in cache.AllInterfaces)
			if (face.TypeArguments.Length == 3 && face.ToDisplayString().StartsWith(DataCacheItemPrefix, StringComparison.Ordinal))
				return face.TypeArguments[2] as INamedTypeSymbol;
		return null;
	}

	private static string? GetKeyPropertyName(INamedTypeSymbol document) {
		foreach (var property in document.GetMembers().OfType<IPropertySymbol>())
			if (FindAttribute(property, AttributeNames.DataCacheKey) is not null)
				return property.Name;
		return null;
	}

	/// <summary>
	///   Members with an index of their own: an explicit <c>[DataCacheIndex]</c>, a direct foreign key, or a dual-form
	///   one a document among <paramref name="candidates" /> declares onto this one.
	/// </summary>
	private static HashSet<string> ExplicitlyIndexed(INamedTypeSymbol document, IEnumerable<INamedTypeSymbol>? candidates = null) {
		var names = new HashSet<string>(StringComparer.Ordinal);
		foreach (var indexed in ExtractIndexedProperties(document))
			names.Add(indexed.Property.Name);
		foreach (var foreignKey in ExtractForeignKeyProperties(document, includeMismatched: true))
			names.Add(foreignKey.Property.Name);
		if (candidates is not null)
			foreach (var anchor in candidates)
			foreach (var dual in DualForeignKeys(anchor))
				if (SymbolEqualityComparer.Default.Equals(dual.Holder, document))
					names.Add(dual.Property.Name);
		return names;
	}

	private static string EmitIndexUseAttributes(
		Dictionary<string, (INamedTypeSymbol Document, SortedDictionary<string, SortedSet<int>> Members)> uses) {
		var sb = new StringBuilder();
		sb.AppendLine("// <auto-generated/>");
		sb.AppendLine(OutputMarker + " DO NOT EDIT!");
		foreach (var cache in uses.Keys.OrderBy(k => k, StringComparer.Ordinal))
		foreach (var member in uses[cache].Members)
		foreach (var use in member.Value) {
			var window = member.Key.Split(WindowMark);
			var notEqual = member.Key.Split(NotEqualMark);
			sb.AppendLine(notEqual.Length == 2
				? $"[assembly: global::Prague.Core.PragueIndexUse(typeof(global::{cache}), \"{notEqual[0]}\", global::Prague.Core.DerivedIndexUse.NotEqual, {notEqual[1]})]"
				: window.Length == 2
				? $"[assembly: global::Prague.Core.PragueIndexUse(typeof(global::{cache}), \"{window[0]}\", global::Prague.Core.DerivedIndexUse.Window, {string.Join(", ", window[1].Split(WindowPart))})]"
				: $"[assembly: global::Prague.Core.PragueIndexUse(typeof(global::{cache}), \"{member.Key}\", global::Prague.Core.DerivedIndexUse.{UseNames[use]})]");
		}
		return sb.ToString();
	}

	/// <summary>
	///   The comparison a window's key set admits a row by, as <c>[DataCacheValueIndex]</c> writes it: operators for a
	///   number, char or enum (lifted over a nullable one, so a null row is outside), the default comparer otherwise.
	/// </summary>
	private static string WindowPredicate(DerivedMember info, string[] parts) {
		var name = info.Property.Name;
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
				if (member.Value.Contains(UseForeignKey)) {
					// The cache's project emitted the factory: the foreign key's shape decides the index, not the use.
					sb.AppendLine($"                cache.Cache.TryAddDerivedIndex(\"{member.Key}\", global::Prague.Core.DerivedIndexUse.ForeignKey, static c => global::{cache}.{DerivedForeignKeyFactoryName(member.Key)}(c));");
					continue;
				}
				if (member.Key.Split(NotEqualMark) is { Length: 2 } differs) {
					// WithoutX(constant): [DataCacheNoValueIndex(CompareOp.Equal, constant)]'s key set and comparison. A
					// nullable member's lifted != keeps the null rows.
					var notInfo = derived[differs[0]];
					sb.AppendLine($"                cache.Cache.TryAddDerivedNotEqual<{notInfo.KeyTypeName}>(\"{differs[0]}\", ({notInfo.KeyTypeName})({differs[1]}), static (key, doc) => doc.{differs[0]} != ({notInfo.KeyTypeName})({differs[1]}));");
					continue;
				}
				if (member.Key.Split(WindowMark) is { Length: 2 } windowed) {
					// A constant window: [DataCacheValueIndex]'s key set, its comparison written out.
					var windowInfo = derived[windowed[0]];
					var parts = windowed[1].Split(WindowPart);
					var keyType = windowInfo.KeyTypeName;
					string Bound(string literal) => literal == "null" ? $"default({keyType})" : $"({keyType})({literal})";
					sb.AppendLine($"                cache.Cache.TryAddDerivedWindow<{keyType}>(\"{windowed[0]}\", (global::Prague.Core.RangeValueType){parts[0]}, {Bound(parts[1])}, (global::Prague.Core.RangeValueType){parts[2]}, {Bound(parts[3])}, static (key, doc) => {WindowPredicate(windowInfo, parts)});");
					continue;
				}
				var info = derived[member.Key];
				if (info.IsCollection) {
					// A null list holds no element: the row is in no bucket.
					var list = $"global::System.Collections.Generic.IReadOnlyList<{info.KeyTypeName}>";
					var elements = info.IsOptional ? $"({list})doc.{member.Key} ?? global::System.Array.Empty<{info.KeyTypeName}>()" : $"doc.{member.Key}";
					sb.AppendLine($"                cache.Cache.TryAddDerivedIndex(\"{member.Key}\", global::Prague.Core.DerivedIndexUse.Equality, static c => c.CacheCollectionSymmetricKeyValueListIndex<{info.KeyTypeName}>(static (key, doc) => {elements}));");
					continue;
				}
				// A nullable member's index skips null rows: its selector reads only present values.
				var selector = !info.IsOptional ? $"doc.{member.Key}"
					: info.Property.Type.IsValueType ? $"doc.{member.Key}.GetValueOrDefault()" : $"doc.{member.Key}!";
				var hasValue = info.Property.Type.IsValueType ? $"doc.{member.Key}.HasValue" : $"doc.{member.Key} is not null";
				foreach (var use in member.Value) {
					if (use is UseHasValue or UseNoValue) {
						var predicate = use == UseHasValue ? hasValue : $"!({hasValue})";
						sb.AppendLine($"                cache.Cache.TryAddDerivedIndex(\"{member.Key}\", global::Prague.Core.DerivedIndexUse.{UseNames[use]}, static c => c.AddKeySetIndex(static (key, doc) => {predicate}));");
						continue;
					}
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
					var useName = UseNames[use];
					sb.AppendLine($"                cache.Cache.TryAddDerivedIndex(\"{member.Key}\", global::Prague.Core.DerivedIndexUse.{useName}, static c => c.{create}({arguments}));");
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
