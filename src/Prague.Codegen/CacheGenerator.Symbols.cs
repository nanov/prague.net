namespace Prague.Codegen;

using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

public partial class CacheGenerator {
	private static string GetIndexType(AttributeData indexAttribute) {
		// Check constructor argument first. Only an enum-typed argument selects the
		// index type — the (int initialCapacity) constructor also has a single
		// argument, but it is a plain Int32.
		if (indexAttribute.ConstructorArguments.Length > 0) {
			var arg = indexAttribute.ConstructorArguments[0];
			if (arg.Type?.TypeKind == TypeKind.Enum && arg.Value is int indexTypeValue)
				return indexTypeValue switch {
					0 => "Many",
					1 => "Unique",
					2 => "Range",
					_ => "Many"
				};
		}

		// Check named argument
		var indexTypeArg = indexAttribute.NamedArguments
			.FirstOrDefault(kvp => kvp.Key == "IndexType");

		if (indexTypeArg.Value.Value is int namedValue)
			return namedValue switch {
				0 => "Many",
				1 => "Unique",
				2 => "Range",
				_ => "Many"
			};

		return "Many"; // Default
	}

	/// <summary>
	///   Returns <c>true</c> when a <c>[DataCacheIndex]</c> attribute has <c>Symmetric = true</c>.
	/// </summary>
	private static bool GetIndexSymmetric(AttributeData indexAttribute) {
		var arg = indexAttribute.NamedArguments.FirstOrDefault(kvp => kvp.Key == "Symmetric");
		return arg.Value.Value is bool v && v;
	}

	/// <summary>
	///   Returns the <c>InitialCapacity</c> sizing hint of a
	///   <c>[DataCacheIndex]</c> attribute, or 0 when unset (list-index buckets then
	///   use PooledSet's own default first capacity).
	/// </summary>
	private static int GetIndexInitialCapacity(AttributeData indexAttribute) {
		// Every constructor spelling carries the hint as the trailing plain-Int32
		// argument (index types are enum-typed, names are strings). Negative values —
		// including the attribute's own NonSetCapacity (-1) default — mean "not set";
		// 0 is a legal explicit minimal capacity.
		const int nonSetCapacity = -1; // mirrors DataCacheIndexAttribute.NonSetCapacity
		var ctorArgs = indexAttribute.ConstructorArguments;
		if (ctorArgs.Length > 0) {
			var last = ctorArgs[ctorArgs.Length - 1];
			if (last.Type?.SpecialType == SpecialType.System_Int32 && last.Value is int fromCtor and >= 0)
				return fromCtor;
		}

		var arg = indexAttribute.NamedArguments.FirstOrDefault(kvp => kvp.Key == "InitialCapacity");
		return arg.Value.Value is int named and >= 0 ? named : nonSetCapacity;
	}

	/// <summary>
	///   Renders the optional second factory argument for list indexes:
	///   ", initialBucketCapacity: N" when a hint is set (N >= 0), empty otherwise (so
	///   unhinted indexes emit exactly the same call as before).
	/// </summary>
	private static string RenderInitialCapacityArgument(int initialBucketCapacity) =>
		initialBucketCapacity >= 0 ? $", initialBucketCapacity: {initialBucketCapacity}" : string.Empty;

	/// <summary>
	///   Gets the JoinType from a DataCacheForeignKeyAttribute.
	///   Returns "OneToOne", "OneToMany", or "ManyToOne".
	/// </summary>
	private static string GetForeignKeyJoinType(AttributeData foreignKeyAttribute) {
		// The JoinType is the first constructor argument
		if (foreignKeyAttribute.ConstructorArguments.Length > 0) {
			var arg = foreignKeyAttribute.ConstructorArguments[0];
			if (arg.Value is int joinTypeValue)
				return joinTypeValue switch {
					0 => "OneToOne",
					1 => "OneToMany",
					2 => "ManyToOne",
					_ => "OneToMany"
				};
		}

		return "OneToMany"; // Default
	}

	/// <summary>
	///   Gets the index type to auto-create for a foreign key based on its JoinType.
	///   OneToOne → Unique; OneToMany / ManyToOne → Many.
	/// </summary>
	private static string GetIndexTypeForForeignKey(string joinType) {
		return joinType == "OneToOne" ? "Unique" : "Many";
	}

	/// <summary>
	///   Whether the FK requires a symmetric variant of the auto-emitted index.
	///   Only ManyToOne does — it needs <c>CacheSymmetricKeyValueListIndex</c> so JoinWith{Entity}
	///   sugar can use the LeftSym resolver via the index's <c>.Reverse</c> lookup.
	/// </summary>
	private static bool IsSymmetricForeignKey(string joinType) {
		return joinType == "ManyToOne";
	}

	private static bool IsBuiltInComparable(ITypeSymbol type) {
		var typeName = type.ToDisplayString();
		return typeName is "int" or "long" or "short" or "byte" or "sbyte"
			or "uint" or "ulong" or "ushort" or "float" or "double" or "decimal"
			or "char" or "string" or "System.DateTime" or "System.DateTimeOffset"
			or "System.TimeSpan" or "System.Guid";
	}

	/// <summary>
	/// Checks whether <paramref name="propertyType"/> (typically produced by
	/// <see cref="SymbolDisplayFormat.FullyQualifiedFormat"/>) matches the given
	/// <paramref name="typeName"/> in any of its forms: as-is, nullable, "global::"-prefixed,
	/// or both. Use only when nullable and non-nullable variants are handled identically.
	/// </summary>
	private static bool IsType(string propertyType, string typeName) =>
		propertyType == typeName
		|| propertyType == typeName + "?"
		|| propertyType == "global::" + typeName
		|| propertyType == "global::" + typeName + "?";

	private static List<(string PropertyName, int Direction)> ExtractSortProperties(AttributeData sortAttr,
		INamedTypeSymbol classSymbol) {
		var result = new List<(string, int)>();

		// The second constructor argument is the params string array
		if (sortAttr.ConstructorArguments.Length > 1) {
			var sortPropsArg = sortAttr.ConstructorArguments[1];

			if (sortPropsArg.Kind == TypedConstantKind.Array)
				foreach (var item in sortPropsArg.Values) {
					var sortSpec = item.Value?.ToString();
					if (string.IsNullOrEmpty(sortSpec))
						continue;

					// Parse format "PropertyName:1" or "PropertyName:-1"
					var parts = sortSpec!.Split(':');
					if (parts.Length == 2) {
						var propName = parts[0].Trim();
						if (int.TryParse(parts[1].Trim(), out var direction)) result.Add((propName, direction));
					}
				}
		}

		return result;
	}

	private static bool IsStringProperty(INamedTypeSymbol classSymbol, string propertyName) =>
		classSymbol.GetMembers(propertyName).OfType<IPropertySymbol>().FirstOrDefault()?.Type.SpecialType == SpecialType.System_String;

	private static string GetPropertyType(INamedTypeSymbol classSymbol, string propertyName) {
		var property = classSymbol.GetMembers(propertyName)
			.OfType<IPropertySymbol>()
			.FirstOrDefault();

		return property?.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? "object";
	}

	/// <summary>
	/// Attribute name constants to avoid string duplication.
	/// </summary>
	private static class AttributeNames {
		public const string DataCache = "Prague.Core.DataCacheAttribute";
		public const string DataCacheGeneric = "Prague.Core.DataCacheAttribute<TCacheItem>";
		public const string DataCacheKey = "Prague.Core.DataCacheKeyAttribute";
		public const string DataCacheIndex = "Prague.Core.DataCacheIndexAttribute";
		public const string DataCacheHasValueIndex = "Prague.Core.DataCacheHasValueIndexAttribute";
		public const string DataCacheHasNotValueIndex = "Prague.Core.DataCacheHasNotValueIndexAttribute";
		public const string DataCacheNoValueIndex = "Prague.Core.DataCacheNoValueIndexAttribute";
		public const string DataCacheValueIndex = "Prague.Core.DataCacheValueIndexAttribute";
		public const string DataCacheForeignKey = "Prague.Core.DataCacheForeignKeyAttribute<T>";
		public const string DataCacheForeignKeySelector = "Prague.Core.DataCacheForeignKeyAttribute<T, TSelector>";
		public const string IForeignKeySelectorOriginalDefinition = "Prague.Core.IForeignKeySelector<TFk, TPk>";
		public const string DataCacheTopic = "Prague.Core.DataCacheTopicAttribute";
		public const string DataCacheGlobalLastUpdateIndex = "Prague.Core.DataCacheGlobalLastUpdateIndexAttribute<TIndex>";
		public const string DataCacheGlobalLastUpdateIndexFiltered = "Prague.Core.DataCacheGlobalLastUpdateIndexAttribute<TIndex, TFilter>";
		public const string IDataCacheGlobalLastUpdateFilterOriginalDefinition = "Prague.Core.IDataCacheGlobalLastUpdateFilter<TValue>";
		public const string DataCacheItem = "Prague.Core.IDataCacheItem<TKey, TValue>";
		public const string PragueReadOnly = "Prague.Core.PragueReadOnlyAttribute";
	}

	/// <summary>
	/// Finds an attribute by its full name on a symbol.
	/// </summary>
	private static AttributeData? FindAttribute(ISymbol symbol, string fullAttributeName, bool useOriginalDefinition = false) {
		return symbol.GetAttributes().FirstOrDefault(a => {
			if (a.AttributeClass == null) return false;
			var displayString = useOriginalDefinition
				? a.AttributeClass.OriginalDefinition.ToDisplayString()
				: a.AttributeClass.ToDisplayString();
			return displayString == fullAttributeName;
		});
	}

	/// <summary>
	/// Finds all attributes matching the full name on a symbol.
	/// </summary>
	private static IEnumerable<AttributeData> FindAttributes(ISymbol symbol, string fullAttributeName, bool useOriginalDefinition = false) {
		return symbol.GetAttributes().Where(a => {
			if (a.AttributeClass == null) return false;
			var displayString = useOriginalDefinition
				? a.AttributeClass.OriginalDefinition.ToDisplayString()
				: a.AttributeClass.ToDisplayString();
			return displayString == fullAttributeName;
		});
	}

	/// <summary>
	/// Gets a generic type argument from an attribute safely.
	/// </summary>
	private static INamedTypeSymbol? GetGenericTypeArgument(AttributeData attribute, int index = 0) {
		if (attribute.AttributeClass is INamedTypeSymbol namedAttr &&
		    namedAttr.TypeArguments.Length > index &&
		    namedAttr.TypeArguments[index] is INamedTypeSymbol typeArg) {
			return typeArg;
		}
		return null;
	}

	/// <summary>
	///   True if <paramref name="type"/> can be named from generator-emitted code. Generated code lives in
	///   the same assembly and namespace as the entity but in a separate file and is not nested inside the
	///   user's types, so the type (and every containing type) must be at least internal-accessible and not
	///   file-local. A <c>private</c>/<c>protected</c>/<c>private protected</c>/<c>file</c> selector or filter
	///   would otherwise compile to a confusing CS0122 in the generated output.
	/// </summary>
	private static bool IsAccessibleToGeneratedCode(INamedTypeSymbol type) {
		for (INamedTypeSymbol? t = type; t is not null; t = t.ContainingType) {
			if (t.IsFileLocal)
				return false;
			switch (t.DeclaredAccessibility) {
				case Accessibility.Public:
				case Accessibility.Internal:
				case Accessibility.ProtectedOrInternal:
					continue;
				default:
					return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Gets a constructor argument value from an attribute.
	/// </summary>
	private static T? GetConstructorArgument<T>(AttributeData attribute, int index = 0) where T : class {
		if (attribute.ConstructorArguments.Length > index) {
			return attribute.ConstructorArguments[index].Value as T;
		}
		return null;
	}

	/// <summary>
	/// Gets a constructor argument value (struct) from an attribute.
	/// </summary>
	private static T? GetConstructorArgumentValue<T>(AttributeData attribute, int index = 0) where T : struct {
		if (attribute.ConstructorArguments.Length > index && attribute.ConstructorArguments[index].Value is T value) {
			return value;
		}
		return null;
	}

	/// <summary>
	/// Gets a named argument value from an attribute.
	/// </summary>
	private static T? GetNamedArgument<T>(AttributeData attribute, string name) where T : class {
		var namedArg = attribute.NamedArguments.FirstOrDefault(a => a.Key == name);
		return namedArg.Value.Value as T;
	}

	/// <summary>
	/// Extracts key property information from a class symbol.
	/// Returns the key property (if found) and key type name (with fallback to IDataCacheItem or string).
	/// </summary>
	private static (IPropertySymbol? KeyProperty, string KeyTypeName, string? KeyPropertyName) ExtractKeyInfo(INamedTypeSymbol classSymbol) {
		// Find property with [DataCacheKey] attribute
		var keyProperty = classSymbol.GetMembers()
			.OfType<IPropertySymbol>()
			.FirstOrDefault(p => FindAttribute(p, AttributeNames.DataCacheKey) != null);

		if (keyProperty != null) {
			return (keyProperty, keyProperty.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), keyProperty.Name);
		}

		// Fallback: try to get key type from IDataCacheItem<TKey, TValue> interface
		var dataCacheItemInterface = classSymbol.AllInterfaces
			.FirstOrDefault(i => i.OriginalDefinition.ToDisplayString() == AttributeNames.DataCacheItem);

		if (dataCacheItemInterface != null && dataCacheItemInterface.TypeArguments.Length >= 2) {
			return (null, dataCacheItemInterface.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), null);
		}

		// Default to string
		return (null, "string", null);
	}

	/// <summary>
	/// Extracts topic name from a class symbol.
	/// </summary>
	private static string ExtractTopicName(INamedTypeSymbol classSymbol, string defaultTopicName) {
		var topicAttribute = FindAttribute(classSymbol, AttributeNames.DataCacheTopic);
		if (topicAttribute != null) {
			var constructorArg = GetConstructorArgument<string>(topicAttribute);
			return constructorArg ?? defaultTopicName;
		}
		return defaultTopicName;
	}

	/// <summary>
	/// Extracts indexed properties from a class symbol.
	/// </summary>
	private static List<(IPropertySymbol Property, AttributeData IndexAttribute, string IndexType, string IndexName, string? CustomIndexName)> ExtractIndexedProperties(INamedTypeSymbol classSymbol) {
		return classSymbol.GetMembers()
			.OfType<IPropertySymbol>()
			.Select(p => (Property: p, IndexAttribute: FindAttribute(p, AttributeNames.DataCacheIndex)))
			.Where(x => x.IndexAttribute != null)
			.Select(x => {
				var indexType = GetIndexType(x.IndexAttribute!);
				var customIndexName = GetNamedArgument<string>(x.IndexAttribute!, "Name");
				var indexName = (customIndexName ?? x.Property.Name) + "Index";
				return (x.Property, x.IndexAttribute!, indexType, indexName, customIndexName);
			})
			.ToList();
	}

	/// <summary>
	/// Extracts DIRECT-form foreign key properties from a class symbol. Handles both the
	/// 1-T (<c>[DataCacheForeignKey&lt;T&gt;(joinType)]</c>) and 2-T selector variant
	/// (<c>[DataCacheForeignKey&lt;T, TSelector&gt;(joinType)]</c>). Dual-form declarations
	/// (with a <c>rightProperty</c> argument) are hoisted via
	/// <see cref="ExtractVirtualForeignKeysOnEntity"/>.
	/// SelectorType is non-null only for the selector variant.
	/// </summary>
	private static List<(IPropertySymbol Property, AttributeData ForeignKeyAttribute, INamedTypeSymbol? ReferencedType, string JoinType, INamedTypeSymbol? SelectorType)> ExtractForeignKeyProperties(INamedTypeSymbol classSymbol, bool includeMismatched = false) {
		var result = new List<(IPropertySymbol, AttributeData, INamedTypeSymbol?, string, INamedTypeSymbol?)>();
		foreach (var prop in classSymbol.GetMembers().OfType<IPropertySymbol>())
		foreach (var attr in prop.GetAttributes()) {
			if (attr.AttributeClass is null) continue;
			var origName = attr.AttributeClass.OriginalDefinition.ToDisplayString();
			var isSelector = origName == AttributeNames.DataCacheForeignKeySelector;
			var isPlain = origName == AttributeNames.DataCacheForeignKey;
			if (!isSelector && !isPlain) continue;
			// Direct form: 1 ctor arg (joinType only). Dual form (2 args, joinType + rightProperty) is hoisted elsewhere.
			if (attr.ConstructorArguments.Length != 1) continue;
			var typeArgs = attr.AttributeClass.TypeArguments;
			var referencedType = typeArgs.Length > 0 ? typeArgs[0] as INamedTypeSymbol : null;
			var selectorType = isSelector && typeArgs.Length > 1 ? typeArgs[1] as INamedTypeSymbol : null;
			var joinType = GetForeignKeyJoinType(attr);
			if (!includeMismatched && IsMismatchedForeignKey(prop, referencedType, selectorType))
				continue;
			result.Add((prop, attr, referencedType, joinType, selectorType));
		}
		return result;
	}

	/// <summary>
	/// The key type of a <c>[DataCache]</c> type: its <c>[DataCacheKey]</c> property's type, else the
	/// <c>TKey</c> of its <c>IDataCacheItem&lt;TKey, TValue&gt;</c>. Null when neither is there.
	/// </summary>
	private static ITypeSymbol? GetReferencedKeyType(INamedTypeSymbol? referencedType) {
		if (referencedType is null) return null;
		var keyProperty = referencedType.GetMembers()
			.OfType<IPropertySymbol>()
			.FirstOrDefault(p => FindAttribute(p, AttributeNames.DataCacheKey) != null);
		if (keyProperty != null) return keyProperty.Type;
		var item = referencedType.AllInterfaces
			.FirstOrDefault(i => i.OriginalDefinition.ToDisplayString() == AttributeNames.DataCacheItem);
		return item is { TypeArguments.Length: >= 2 } ? item.TypeArguments[0] : null;
	}

	/// <summary>
	/// The referenced cache's key type when <paramref name="prop"/> is an enum foreign key over it: a
	/// direct-form, non-selector <c>[DataCacheForeignKey&lt;T&gt;]</c> on an enum whose underlying type is
	/// T's key type. Null otherwise. An enum cannot be a cache key (it is not <c>IEquatable&lt;T&gt;</c>), so
	/// the FK's index is keyed by the key type and filled with a cast: every join family then sees an FK of
	/// the key type, and the cast costs nothing at run time.
	/// </summary>
	private static ITypeSymbol? GetEnumForeignKeyKeyType(IPropertySymbol prop) {
		if (prop.Type is not INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying })
			return null;
		foreach (var attr in prop.GetAttributes()) {
			if (attr.AttributeClass?.OriginalDefinition.ToDisplayString() != AttributeNames.DataCacheForeignKey) continue;
			if (attr.ConstructorArguments.Length != 1) continue;
			if (attr.AttributeClass.TypeArguments.FirstOrDefault() is not INamedTypeSymbol referenced) continue;
			var keyType = GetReferencedKeyType(referenced);
			if (SymbolEqualityComparer.Default.Equals(keyType, underlying))
				return keyType;
		}
		return null;
	}

	/// <summary>The type an FK's auto index is keyed by: the key type for an enum FK, else the property's own type.</summary>
	private static string ForeignKeyIndexKeyTypeName(IPropertySymbol prop) =>
		(GetEnumForeignKeyKeyType(prop) ?? prop.Type).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

	/// <summary>The FK value as its index stores it: <c>doc.Prop</c>, cast to the key type for an enum FK.</summary>
	private static string ForeignKeyValue(IPropertySymbol prop) {
		var keyType = GetEnumForeignKeyKeyType(prop);
		return keyType is null
			? $"doc.{prop.Name}"
			: $"({keyType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})doc.{prop.Name}";
	}

	/// <summary>
	/// A non-selector FK whose property type cannot key the referenced cache (CACHE009, CACHE049, CACHE052).
	/// Such an FK is dropped from every FK list once its diagnostic is reported, so no index or join is
	/// emitted over it: otherwise the joins fail to bind and bury the one real error under cascade errors.
	/// </summary>
	private static bool IsMismatchedForeignKey(IPropertySymbol prop, INamedTypeSymbol? referencedType, INamedTypeSymbol? selectorType) {
		if (selectorType != null) return false; // CACHE045/CACHE046 check the selector's types
		var keyType = GetReferencedKeyType(referencedType);
		if (keyType is null) return false;
		if (IsCollectionType(prop.Type, out var elementType))
			return !SymbolEqualityComparer.Default.Equals(elementType, keyType);
		if (SymbolEqualityComparer.Default.Equals(prop.Type, keyType)) return false;
		// An enum FK owns its index; an explicit [DataCacheIndex] on it would be keyed by the enum instead.
		return GetEnumForeignKeyKeyType(prop) is null || IsIndexedEnumForeignKey(prop);
	}

	/// <summary>
	/// Tells apart the join methods of several FKs from one entity to the same target: "" when
	/// <paramref name="declaring"/> has a single direct-form FK to <paramref name="target"/>, else
	/// <c>By{Property}</c>. Both directions use it, so <c>Rate.Base</c> and <c>Rate.Quote</c> to
	/// <c>Currency</c> give <c>JoinWithCurrencyByBase()</c> / <c>JoinWithCurrencyByQuote()</c> on the rate
	/// and <c>JoinWithRateByBase()</c> / <c>JoinWithRateByQuote()</c> on the currency. A single FK keeps
	/// the plain name.
	/// </summary>
	private static string ForeignKeyJoinSuffix(INamedTypeSymbol declaring, IPropertySymbol fkProperty, ITypeSymbol target) {
		var count = 0;
		foreach (var fk in ExtractForeignKeyProperties(declaring))
			if (SymbolEqualityComparer.Default.Equals(fk.ReferencedType, target))
				count++;
		return count > 1 ? $"By{fkProperty.Name}" : "";
	}

	/// <summary>An enum FK that also carries <c>[DataCacheIndex]</c> (CACHE052).</summary>
	private static bool IsIndexedEnumForeignKey(IPropertySymbol prop) =>
		FindAttribute(prop, AttributeNames.DataCacheIndex) != null && GetEnumForeignKeyKeyType(prop) != null;

	/// <summary>
	/// Inverts a cardinality string for the dual-form transform.
	/// <c>OneToMany</c> ↔ <c>ManyToOne</c>; <c>OneToOne</c> is its own inverse.
	/// </summary>
	private static string InvertJoinType(string joinType) {
		return joinType switch {
			"OneToMany" => "ManyToOne",
			"ManyToOne" => "OneToMany",
			"OneToOne" => "OneToOne",
			_ => "OneToMany"
		};
	}

	/// <summary>
	/// Discovers DUAL-form FK declarations on OTHER entities that target <paramref name="targetEntity"/>.
	/// Each match is hoisted into the equivalent direct-form virtual FK on
	/// <c>targetEntity.{rightProperty}</c> with the inverted cardinality.
	/// Validates:
	///   <list type="bullet">
	///     <item>The right property exists on <paramref name="targetEntity"/> (CACHE043).</item>
	///     <item>The right property's type matches the anchor property's type (CACHE044).</item>
	///   </list>
	/// Returns a list shaped identically to <see cref="ExtractForeignKeyProperties"/> so callers can
	/// concatenate the two.
	/// </summary>
	private static List<(IPropertySymbol Property, AttributeData ForeignKeyAttribute, INamedTypeSymbol? ReferencedType, string JoinType, INamedTypeSymbol? SelectorType)>
		ExtractVirtualForeignKeysOnEntity(
			INamedTypeSymbol targetEntity,
			List<(string Namespace, string CacheClassName, string FullCacheClassName, INamedTypeSymbol ClassSymbol)> allCacheInfo,
			SourceProductionContext context) {
		var result = new List<(IPropertySymbol, AttributeData, INamedTypeSymbol?, string, INamedTypeSymbol?)>();

		foreach (var info in allCacheInfo) {
			var anchorEntity = info.ClassSymbol;
			if (SymbolEqualityComparer.Default.Equals(anchorEntity, targetEntity))
				continue; // dual declarations point AT another entity — self-pointing is not the dual form

			foreach (var anchorProp in anchorEntity.GetMembers().OfType<IPropertySymbol>()) {
				foreach (var attr in anchorProp.GetAttributes()) {
					if (attr.AttributeClass is null)
						continue;
					var origName = attr.AttributeClass.OriginalDefinition.ToDisplayString();
					var isSelectorForm = origName == AttributeNames.DataCacheForeignKeySelector;
					var isPlainForm = origName == AttributeNames.DataCacheForeignKey;
					if (!isSelectorForm && !isPlainForm)
						continue;
					// Dual form: 2 constructor args (joinType, rightProperty).
					if (attr.ConstructorArguments.Length != 2)
						continue;

					var typeArg = attr.AttributeClass.TypeArguments.FirstOrDefault() as INamedTypeSymbol;
					if (typeArg is null)
						continue;
					if (!SymbolEqualityComparer.Default.Equals(typeArg, targetEntity))
						continue;
					var selectorType = isSelectorForm && attr.AttributeClass.TypeArguments.Length > 1
						? attr.AttributeClass.TypeArguments[1] as INamedTypeSymbol
						: null;

					var rightPropName = attr.ConstructorArguments[1].Value as string;
					if (string.IsNullOrEmpty(rightPropName))
						continue;

					// Look up the right property on the target entity.
					var rightProp = targetEntity.GetMembers(rightPropName!)
						.OfType<IPropertySymbol>()
						.FirstOrDefault(p => p.DeclaredAccessibility == Accessibility.Public);
					if (rightProp is null) {
						context.ReportDiagnostic(Diagnostic.Create(
							new DiagnosticDescriptor(
								"CACHE043",
								"Dual-form FK references unknown property",
								"[DataCacheForeignKey<{0}>({1}, \"{2}\")] on '{3}.{4}' references property '{2}' on '{0}', but no such public property exists.",
								"CacheGenerator",
								DiagnosticSeverity.Error,
								true),
							anchorProp.Locations.FirstOrDefault(),
							targetEntity.Name,
							GetForeignKeyJoinType(attr),
							rightPropName,
							anchorEntity.Name,
							anchorProp.Name));
						continue;
					}

					// Type match: rightProp.Type must equal anchorProp.Type.
					if (!SymbolEqualityComparer.Default.Equals(rightProp.Type, anchorProp.Type)) {
						context.ReportDiagnostic(Diagnostic.Create(
							new DiagnosticDescriptor(
								"CACHE044",
								"Dual-form FK type mismatch",
								"[DataCacheForeignKey<{0}>(..., \"{1}\")] on '{2}.{3}' (type '{4}') references '{0}.{1}' which has type '{5}'. The types must match.",
								"CacheGenerator",
								DiagnosticSeverity.Error,
								true),
							anchorProp.Locations.FirstOrDefault(),
							targetEntity.Name,
							rightPropName,
							anchorEntity.Name,
							anchorProp.Name,
							anchorProp.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
							rightProp.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
						continue;
					}

					var anchorJoinType = GetForeignKeyJoinType(attr);
					var invertedJoinType = InvertJoinType(anchorJoinType);
					// Virtual FK: rightProp (on targetEntity) → anchorEntity, cardinality = invertedJoinType.
					result.Add((rightProp, attr, anchorEntity, invertedJoinType, selectorType));
				}
			}
		}

		return result;
	}

	/// <summary>
	/// Extracts has-value index properties from a class symbol.
	/// These are properties marked with [DataCacheHasValueIndex] for tracking non-null values.
	/// </summary>
	private static List<(IPropertySymbol Property, AttributeData Attribute, string IndexName)> ExtractHasValueIndexProperties(INamedTypeSymbol classSymbol) {
		return classSymbol.GetMembers()
			.OfType<IPropertySymbol>()
			.Select(p => (Property: p, Attribute: FindAttribute(p, AttributeNames.DataCacheHasValueIndex)))
			.Where(x => x.Attribute != null)
			.Select(x => {
				var customIndexName = GetNamedArgument<string>(x.Attribute!, "IndexName");
				var indexName = customIndexName ?? $"Has{x.Property.Name}Index";
				return (x.Property, x.Attribute!, indexName);
			})
			.ToList();
	}

	/// <summary>
	/// Extracts has-not-value index properties from a class symbol.
	/// These are properties marked with [DataCacheHasNotValueIndex] to index items where the property is null.
	/// </summary>
	private static List<(IPropertySymbol Property, AttributeData Attribute, string IndexName)> ExtractHasNotValueIndexProperties(INamedTypeSymbol classSymbol) {
		return classSymbol.GetMembers()
			.OfType<IPropertySymbol>()
			.Select(p => (Property: p, Attribute: FindAttribute(p, AttributeNames.DataCacheHasNotValueIndex)))
			.Where(x => x.Attribute != null)
			.Select(x => {
				var customIndexName = GetNamedArgument<string>(x.Attribute!, "IndexName");
				var indexName = customIndexName ?? $"HasNot{x.Property.Name}Index";
				return (x.Property, x.Attribute!, indexName);
			})
			.ToList();
	}

	/// <summary>
	/// Extracts value index properties from a class symbol.
	/// These are properties marked with [DataCacheValueIndex] for tracking values matching a comparison condition.
	/// </summary>
	private static List<(IPropertySymbol Property, AttributeData Attribute, string IndexName, int Operation, object? Value, string ValueLiteral)> ExtractValueIndexProperties(INamedTypeSymbol classSymbol) {
		var result = new List<(IPropertySymbol Property, AttributeData Attribute, string IndexName, int Operation, object? Value, string ValueLiteral)>();

		foreach (var prop in classSymbol.GetMembers().OfType<IPropertySymbol>()) {
			foreach (var attr in FindAttributes(prop, AttributeNames.DataCacheValueIndex)) {
				// Get constructor arguments: (CompareOp op, object value)
				var args = attr.ConstructorArguments;
				if (args.Length < 2) continue;

				var operation = (int)args[0].Value!;
				var value = args[1].Value;

				// Generate index name and value literal based on operation and value
				var customIndexName = GetNamedArgument<string>(attr, "IndexName");
				var (indexName, valueLiteral) = GenerateValueIndexName(prop.Name, operation, value, args[1].Type, customIndexName);

				result.Add((prop, attr, indexName, operation, value, valueLiteral));
			}
		}

		return result;
	}

	/// <summary>
	/// Extracts no-value index properties from a class symbol.
	/// These are properties marked with [DataCacheNoValueIndex] for tracking values NOT matching a comparison condition.
	/// </summary>
	private static List<(IPropertySymbol Property, AttributeData Attribute, string IndexName, int Operation, object? Value, string ValueLiteral)> ExtractNoValueIndexProperties(INamedTypeSymbol classSymbol) {
		var result = new List<(IPropertySymbol Property, AttributeData Attribute, string IndexName, int Operation, object? Value, string ValueLiteral)>();

		foreach (var prop in classSymbol.GetMembers().OfType<IPropertySymbol>()) {
			foreach (var attr in FindAttributes(prop, AttributeNames.DataCacheNoValueIndex)) {
				// Get constructor arguments: (CompareOp op, object value)
				var args = attr.ConstructorArguments;
				if (args.Length < 2) continue;

				var operation = (int)args[0].Value!;
				var value = args[1].Value;

				// Generate index name and value literal based on operation and value
				var customIndexName = GetNamedArgument<string>(attr, "IndexName");
				var (indexName, valueLiteral) = GenerateNoValueIndexName(prop.Name, operation, value, args[1].Type, customIndexName);

				result.Add((prop, attr, indexName, operation, value, valueLiteral));
			}
		}

		return result;
	}

	/// <summary>
	/// Generates the index name and value literal for a value index.
	/// </summary>
	private static (string IndexName, string ValueLiteral) GenerateValueIndexName(string propertyName, int operation, object? value, ITypeSymbol? valueType, string? customIndexName) {
		// Map operation to name suffix
		var opName = operation switch {
			0 => "Equal",         // CompareOp.Equal
			1 => "NotEqual",      // CompareOp.NotEqual
			2 => "GreaterThan",   // CompareOp.GreaterThan
			3 => "GreaterThanOrEqual", // CompareOp.GreaterThanOrEqual
			4 => "LessThan",      // CompareOp.LessThan
			5 => "LessThanOrEqual", // CompareOp.LessThanOrEqual
			_ => "Unknown"
		};

		// Generate value literal for code generation
		string valueLiteral;
		string valueName;

		if (value == null) {
			valueLiteral = "null";
			valueName = "Null";
		}
		else if (valueType != null && valueType.TypeKind == TypeKind.Enum) {
			// For enums, use the full type name
			var enumTypeName = valueType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
			var enumMemberName = value.ToString()!;
			// Try to find the enum member name from the numeric value
			if (valueType is INamedTypeSymbol namedType) {
				var member = namedType.GetMembers()
					.OfType<IFieldSymbol>()
					.FirstOrDefault(f => f.HasConstantValue && f.ConstantValue?.Equals(value) == true);
				if (member != null) {
					enumMemberName = member.Name;
				}
			}
			valueLiteral = $"{enumTypeName}.{enumMemberName}";
			valueName = enumMemberName;
		}
		else if (value is string strVal) {
			valueLiteral = $"\"{strVal.Replace("\"", "\\\"")}\"";
			valueName = strVal.Replace(" ", "").Replace("-", "").Replace(".", "");
		}
		else if (value is bool boolVal) {
			valueLiteral = boolVal ? "true" : "false";
			valueName = boolVal ? "True" : "False";
		}
		else if (value is char charVal) {
			valueLiteral = $"'{charVal}'";
			valueName = charVal.ToString();
		}
		else if (value is double doubleVal) {
			valueLiteral = doubleVal.ToString(System.Globalization.CultureInfo.InvariantCulture) + "d";
			valueName = doubleVal.ToString(System.Globalization.CultureInfo.InvariantCulture).Replace(".", "_").Replace("-", "Neg");
		}
		else if (value is float floatVal) {
			valueLiteral = floatVal.ToString(System.Globalization.CultureInfo.InvariantCulture) + "f";
			valueName = floatVal.ToString(System.Globalization.CultureInfo.InvariantCulture).Replace(".", "_").Replace("-", "Neg");
		}
		else if (value is decimal decVal) {
			valueLiteral = decVal.ToString(System.Globalization.CultureInfo.InvariantCulture) + "m";
			valueName = decVal.ToString(System.Globalization.CultureInfo.InvariantCulture).Replace(".", "_").Replace("-", "Neg");
		}
		else if (value is long longVal) {
			valueLiteral = longVal.ToString() + "L";
			valueName = longVal < 0 ? $"Neg{Math.Abs(longVal)}" : longVal.ToString();
		}
		else if (value is ulong ulongVal) {
			valueLiteral = ulongVal.ToString() + "UL";
			valueName = ulongVal.ToString();
		}
		else {
			// Default for int, short, byte, etc.
			valueLiteral = value.ToString()!;
			valueName = value.ToString()!.Replace("-", "Neg");
		}

		var indexName = customIndexName ?? $"{propertyName}{opName}{valueName}Index";
		return (indexName, valueLiteral);
	}

	/// <summary>
	/// Generates the index name and value literal for a no-value index.
	/// </summary>
	private static (string IndexName, string ValueLiteral) GenerateNoValueIndexName(string propertyName, int operation, object? value, ITypeSymbol? valueType, string? customIndexName) {
		// Map operation to name suffix (inverted for "no value")
		var opName = operation switch {
			0 => "NotEqual",      // CompareOp.Equal -> NOT equal
			1 => "Equal",         // CompareOp.NotEqual -> NOT not-equal = equal
			2 => "LessThanOrEqual",    // CompareOp.GreaterThan -> NOT greater than = less than or equal
			3 => "LessThan",           // CompareOp.GreaterThanOrEqual -> NOT >= = <
			4 => "GreaterThanOrEqual", // CompareOp.LessThan -> NOT < = >=
			5 => "GreaterThan",        // CompareOp.LessThanOrEqual -> NOT <= = >
			_ => "Unknown"
		};

		// Generate value literal for code generation (same as value index)
		string valueLiteral;
		string valueName;

		if (value == null) {
			valueLiteral = "null";
			valueName = "Null";
		}
		else if (valueType != null && valueType.TypeKind == TypeKind.Enum) {
			// For enums, use the full type name
			var enumTypeName = valueType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
			var enumMemberName = value.ToString()!;
			// Try to find the enum member name from the numeric value
			if (valueType is INamedTypeSymbol namedType) {
				var member = namedType.GetMembers()
					.OfType<IFieldSymbol>()
					.FirstOrDefault(f => f.HasConstantValue && f.ConstantValue?.Equals(value) == true);
				if (member != null) {
					enumMemberName = member.Name;
				}
			}
			valueLiteral = $"{enumTypeName}.{enumMemberName}";
			valueName = enumMemberName;
		}
		else if (value is string strVal) {
			valueLiteral = $"\"{strVal.Replace("\"", "\\\"")}\"";
			valueName = strVal.Replace(" ", "").Replace("-", "").Replace(".", "");
		}
		else if (value is bool boolVal) {
			valueLiteral = boolVal ? "true" : "false";
			valueName = boolVal ? "True" : "False";
		}
		else if (value is char charVal) {
			valueLiteral = $"'{charVal}'";
			valueName = charVal.ToString();
		}
		else if (value is double doubleVal) {
			valueLiteral = doubleVal.ToString(System.Globalization.CultureInfo.InvariantCulture) + "d";
			valueName = doubleVal.ToString(System.Globalization.CultureInfo.InvariantCulture).Replace(".", "_").Replace("-", "Neg");
		}
		else if (value is float floatVal) {
			valueLiteral = floatVal.ToString(System.Globalization.CultureInfo.InvariantCulture) + "f";
			valueName = floatVal.ToString(System.Globalization.CultureInfo.InvariantCulture).Replace(".", "_").Replace("-", "Neg");
		}
		else if (value is decimal decVal) {
			valueLiteral = decVal.ToString(System.Globalization.CultureInfo.InvariantCulture) + "m";
			valueName = decVal.ToString(System.Globalization.CultureInfo.InvariantCulture).Replace(".", "_").Replace("-", "Neg");
		}
		else if (value is long longVal) {
			valueLiteral = longVal.ToString() + "L";
			valueName = longVal < 0 ? $"Neg{Math.Abs(longVal)}" : longVal.ToString();
		}
		else if (value is ulong ulongVal) {
			valueLiteral = ulongVal.ToString() + "UL";
			valueName = ulongVal.ToString();
		}
		else {
			valueLiteral = value.ToString()!;
			valueName = value.ToString()!.Replace("-", "Neg");
		}

		var indexName = customIndexName ?? $"{propertyName}{opName}{valueName}Index";
		return (indexName, valueLiteral);
	}

	/// <summary>
	/// Generates the comparison expression for a value index.
	/// </summary>
	private static string GenerateComparisonExpression(string propertyAccess, int operation, string valueLiteral) {
		return operation switch {
			0 => $"{propertyAccess} == {valueLiteral}",         // CompareOp.Equal
			1 => $"{propertyAccess} != {valueLiteral}",         // CompareOp.NotEqual
			2 => $"{propertyAccess} > {valueLiteral}",          // CompareOp.GreaterThan
			3 => $"{propertyAccess} >= {valueLiteral}",         // CompareOp.GreaterThanOrEqual
			4 => $"{propertyAccess} < {valueLiteral}",          // CompareOp.LessThan
			5 => $"{propertyAccess} <= {valueLiteral}",         // CompareOp.LessThanOrEqual
			_ => $"{propertyAccess} == {valueLiteral}"
		};
	}

	/// <summary>
	/// Generates the inverted comparison expression for a no-value index.
	/// </summary>
	private static string GenerateInvertedComparisonExpression(string propertyAccess, int operation, string valueLiteral) {
		return operation switch {
			0 => $"{propertyAccess} != {valueLiteral}",         // NOT Equal = NotEqual
			1 => $"{propertyAccess} == {valueLiteral}",         // NOT NotEqual = Equal
			2 => $"{propertyAccess} <= {valueLiteral}",         // NOT GreaterThan = LessThanOrEqual
			3 => $"{propertyAccess} < {valueLiteral}",          // NOT GreaterThanOrEqual = LessThan
			4 => $"{propertyAccess} >= {valueLiteral}",         // NOT LessThan = GreaterThanOrEqual
			5 => $"{propertyAccess} > {valueLiteral}",          // NOT LessThanOrEqual = GreaterThan
			_ => $"{propertyAccess} != {valueLiteral}"
		};
	}

	/// <summary>
	/// Gets the human-readable description for a comparison operation.
	/// </summary>
	private static string GetComparisonDescription(int operation, string valueLiteral) {
		return operation switch {
			0 => $"equals {valueLiteral}",
			1 => $"does not equal {valueLiteral}",
			2 => $"is greater than {valueLiteral}",
			3 => $"is greater than or equal to {valueLiteral}",
			4 => $"is less than {valueLiteral}",
			5 => $"is less than or equal to {valueLiteral}",
			_ => $"matches {valueLiteral}"
		};
	}

	/// <summary>
	/// Checks if a property type is nullable (reference type or nullable value type) or boolean.
	/// Boolean types are allowed for HasValue/HasNotValue indexes (true = has value, false = no value).
	/// </summary>
	private static bool IsNullableOrBooleanType(IPropertySymbol property) {
		var type = property.Type;
		// Check for nullable value type (Nullable<T>)
		if (type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
			return true;
		// Check for reference type (classes, interfaces, arrays, etc.)
		if (type.IsReferenceType)
			return true;
		// Check for boolean type
		if (type.SpecialType == SpecialType.System_Boolean)
			return true;
		return false;
	}

	/// <summary>
	/// Extracts global last update index properties from a class symbol.
	/// </summary>
	private static List<(IPropertySymbol Property, AttributeData Attribute, INamedTypeSymbol? IndexType, string? TimestampPropertyName, INamedTypeSymbol? FilterType)> ExtractGlobalLastUpdateIndexProperties(INamedTypeSymbol classSymbol) {
		return classSymbol.GetMembers()
			.OfType<IPropertySymbol>()
			.SelectMany(p => FindAttributes(p, AttributeNames.DataCacheGlobalLastUpdateIndex, useOriginalDefinition: true)
				.Concat(FindAttributes(p, AttributeNames.DataCacheGlobalLastUpdateIndexFiltered, useOriginalDefinition: true))
				.Select(a => (Property: p, Attribute: a)))
			.Select(x => {
				var indexType = GetGenericTypeArgument(x.Attribute);
				var filterType = GetGenericTypeArgument(x.Attribute, 1);
				var timestampPropertyName = GetConstructorArgument<string>(x.Attribute);
				return (x.Property, x.Attribute, indexType, timestampPropertyName, filterType);
			})
			.Where(x => x.indexType != null)
			.ToList();
	}

	/// <summary>
	/// Checks if a type implements IParsable&lt;T&gt; for itself.
	/// </summary>
	private static bool IsTypeParsable(ITypeSymbol? keyType) {
		if (keyType == null) return false;
		return keyType.AllInterfaces.Any(i =>
			i.IsGenericType &&
			i.ConstructedFrom.ToDisplayString() == "System.IParsable<T>" &&
			i.TypeArguments.Length > 0 &&
			SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], keyType));
	}

	/// <summary>
	/// Gets the referenced cache class name from a foreign key attribute.
	/// </summary>
	private static (string? CacheClassName, string? Namespace, string? FullCacheClassName)? GetReferencedCacheInfo(INamedTypeSymbol referencedType) {
		var referencedCacheAttr = FindAttribute(referencedType, AttributeNames.DataCache);
		if (referencedCacheAttr == null) return null;

		var referencedCacheClassName = GetCacheClassNameFromAttribute(referencedCacheAttr) ?? $"{referencedType.Name}Cache";
		var referencedNamespaceName = referencedType.ContainingNamespace.ToDisplayString();
		var fullReferencedCacheClassName = $"global::{referencedNamespaceName}.{referencedCacheClassName}";

		return (referencedCacheClassName, referencedNamespaceName, fullReferencedCacheClassName);
	}
}
