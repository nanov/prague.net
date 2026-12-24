namespace Prague.Codegen;

using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

public partial class CacheGenerator {
	private static string? GenerateCacheClass(INamedTypeSymbol classSymbol, Compilation compilation,
		SourceProductionContext context,
		List<(string Namespace, string CacheClassName, string FullCacheClassName, INamedTypeSymbol ClassSymbol)>
			allCacheInfo, int maxJoinLevels) {
		var attribute = FindAttribute(classSymbol, AttributeNames.DataCache);

		if (attribute == null)
			return null;

		// Check if class is nested inside another class
		if (classSymbol.ContainingType != null) {
			var diagnostic = Diagnostic.Create(
				new DiagnosticDescriptor(
					"CACHE004",
					"Nested cache class not supported",
					"Class '{0}' is nested inside another class. Cache classes must be declared at the namespace level, not nested inside other classes.",
					"CacheGenerator",
					DiagnosticSeverity.Error,
					true),
				classSymbol.Locations.FirstOrDefault(),
				classSymbol.Name);
			context.ReportDiagnostic(diagnostic);
			return null;
		}

		var namespaceName = classSymbol.ContainingNamespace.ToDisplayString();
		var documentClassName = classSymbol.Name;
		var documentTypeName = classSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

		// Find property with [DataCacheKey] attribute - need to check for multiple
		var keyProperties = classSymbol.GetMembers()
			.OfType<IPropertySymbol>()
			.Where(p => FindAttribute(p, AttributeNames.DataCacheKey) != null)
			.ToList();

		// Check for multiple key properties
		if (keyProperties.Count > 1) {
			var diagnostic = Diagnostic.Create(
				new DiagnosticDescriptor(
					"CACHE001",
					"Multiple DataCacheKey attributes",
					"Class '{0}' has multiple properties marked with [DataCacheKey]. Only one property can be marked as the cache key.",
					"CacheGenerator",
					DiagnosticSeverity.Error,
					true),
				classSymbol.Locations.FirstOrDefault(),
				classSymbol.Name);
			context.ReportDiagnostic(diagnostic);
			return null;
		}

		// Extract key info using helper
		var (keyProperty, keyTypeName, keyPropertyName) = ExtractKeyInfo(classSymbol);

		// Get cache class name from attribute or generate default
		var cacheClassName = GetCacheClassNameFromAttribute(attribute) ?? $"{documentClassName}Cache";

		// Get topic name using helper
		var topicName = ExtractTopicName(classSymbol, $"Cache.{documentClassName}");

		// Find properties with [DataCacheIndex] attribute using helper
		// An explicit index on an enum FK is CACHE052 and is not emitted: keyed by the enum, which is not
		// IEquatable<T>, a Unique or Range index would not compile and bury the diagnostic.
		var indexedPropertiesRaw = ExtractIndexedProperties(classSymbol)
			.Where(x => !IsIndexedEnumForeignKey(x.Property))
			.ToList();
		// Convert to anonymous type for compatibility with existing code
		var indexedProperties = indexedPropertiesRaw
			.Select(x => new {
				Property = x.Property,
				IndexAttribute = x.IndexAttribute,
				IndexName = x.CustomIndexName
			})
			.Where(x => x.IndexAttribute != null)
			.ToList();

		// Validate range indexes
		foreach (var indexed in indexedProperties) {
			var indexType = GetIndexType(indexed.IndexAttribute!);

			// Check if the key property is indexed as Many (which is a logical error)
			if (keyPropertyName != null && indexed.Property.Name == keyPropertyName && indexType == "Many") {
				var diagnostic = Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE021",
						"Key property cannot be indexed as Many",
						"Property '{0}' is the cache key and cannot be indexed with DataCacheIndexType.Many. Keys are unique by definition. Use DataCacheIndexType.Unique or DataCacheIndexType.Range instead.",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					indexed.Property.Locations.FirstOrDefault(),
					indexed.Property.Name);
				context.ReportDiagnostic(diagnostic);
			}

			if (indexType == "Range") {
				var propertyType = indexed.Property.Type;
				var isComparable = propertyType.AllInterfaces
					.Any(i => i.OriginalDefinition.ToDisplayString() == "System.IComparable<T>");

				if (!isComparable && !IsBuiltInComparable(propertyType)) {
					var diagnostic = Diagnostic.Create(
						new DiagnosticDescriptor(
							"CACHE002",
							"Invalid Range index type",
							"Property '{0}' marked with [DataCacheIndex(DataCacheIndexType.Range)] must implement IComparable<T> or be a comparable type.",
							"CacheGenerator",
							DiagnosticSeverity.Error,
							true),
						indexed.Property.Locations.FirstOrDefault(),
						indexed.Property.Name);
					context.ReportDiagnostic(diagnostic);
				}
			}

			// InitialCapacity sizes the per-key value collections of a Many index; on any
			// other index type it would be silently ignored — reject it instead.
			if (indexType != "Many" && GetIndexInitialCapacity(indexed.IndexAttribute!) >= 0) {
				var diagnostic = Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE051",
						"InitialCapacity is only applicable to Many indexes",
						"Property '{0}' specifies InitialCapacity on a DataCacheIndexType.{1} index. The capacity hint sizes the per-key value collections of a Many index and has no effect on other index types; remove it or use DataCacheIndexType.Many.",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					indexed.Property.Locations.FirstOrDefault(),
					indexed.Property.Name, indexType);
				context.ReportDiagnostic(diagnostic);
			}
		}

		// Find and validate properties with [DataCacheForeignKey<T>] attribute using helper.
		// Direct-form FKs (declared on the FK property itself) come from this entity directly.
		// Virtual FKs are dual-form declarations placed on OTHER entities that target this one
		// (e.g., [DataCacheForeignKey<Book>(OneToMany, nameof(Book.AuthorId))] on Author.Id) —
		// they get hoisted with inverted cardinality so the downstream pipeline sees them as
		// if they were direct-form declarations on the FK property.
		var foreignKeyPropertiesRaw = ExtractForeignKeyProperties(classSymbol, includeMismatched: true);
		var virtualForeignKeysRaw = ExtractVirtualForeignKeysOnEntity(classSymbol, allCacheInfo, context);
		foreignKeyPropertiesRaw = foreignKeyPropertiesRaw.Concat(virtualForeignKeysRaw).ToList();
		// Convert to anonymous type for compatibility with existing code — carry JoinType so
		// downstream sites that previously called GetForeignKeyJoinType(attr) (which doesn't see
		// the inverted joinType on virtual FKs) can use the precomputed value instead.
		var foreignKeyProperties = foreignKeyPropertiesRaw
			.Where(x => !IsMismatchedForeignKey(x.Property, x.ReferencedType, x.SelectorType))
			.Select(x => new { x.Property, ForeignKeyAttribute = x.ForeignKeyAttribute, ReferencedType = x.ReferencedType, JoinType = x.JoinType, SelectorType = x.SelectorType })
			.ToList();

		// Validate selector-form FK constraints (DataCacheForeignKey<T, TSelector>):
		//   CACHE045 — TSelector doesn't implement IForeignKeySelector<TFk, TPk>.
		//   CACHE046 — TSelector's TFk/TPk types don't match (FK property type, target PK type).
		//   CACHE047 — selector form supports OneToOne and ManyToOne (forward direction only).
		//   Reverse direction is unsupported (selectors aren't invertible).
		foreach (var fkRaw in foreignKeyPropertiesRaw) {
			if (fkRaw.SelectorType is null) continue; // not a selector-form FK

			// The generated join names the selector struct by its fully-qualified name; a private/protected/
			// file-local selector is unreachable from the generated file (CS0122).
			if (!IsAccessibleToGeneratedCode(fkRaw.SelectorType)) {
				context.ReportDiagnostic(Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE048",
						"Selector FK: TSelector must be accessible to generated code",
						"Selector type '{0}' used in [DataCacheForeignKey<{1}, {0}>(...)] on '{2}' is not accessible to generated code; make it (and any containing type) at least internal and not file-local.",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					fkRaw.Property.Locations.FirstOrDefault(),
					fkRaw.SelectorType.Name,
					fkRaw.ReferencedType?.Name ?? "?",
					fkRaw.Property.Name));
				continue;
			}

			var fkPropType = fkRaw.Property.Type;
			var (_, targetPkTypeName, _) = ExtractKeyInfo(fkRaw.ReferencedType!);
			var targetPkType = fkRaw.ReferencedType!.GetMembers()
				.OfType<IPropertySymbol>()
				.FirstOrDefault(p => FindAttribute(p, AttributeNames.DataCacheKey) != null)?.Type;

			if (fkRaw.JoinType != "OneToOne" && fkRaw.JoinType != "ManyToOne") {
				context.ReportDiagnostic(Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE047",
						"Selector FK only supports OneToOne / ManyToOne",
						"[DataCacheForeignKey<{0}, {1}>({2})] on '{3}': selector-form foreign keys only support DataCacheJoinType.OneToOne and DataCacheJoinType.ManyToOne (forward direction only).",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					fkRaw.Property.Locations.FirstOrDefault(),
					fkRaw.ReferencedType?.Name ?? "?",
					fkRaw.SelectorType.Name,
					fkRaw.JoinType,
					fkRaw.Property.Name));
				continue;
			}

			// Find IForeignKeySelector<TFk, TPk> implementation on TSelector.
			var fkSelectorIface = fkRaw.SelectorType.AllInterfaces
				.FirstOrDefault(i => i.OriginalDefinition.ToDisplayString() == AttributeNames.IForeignKeySelectorOriginalDefinition);

			if (fkSelectorIface is null) {
				context.ReportDiagnostic(Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE045",
						"Selector FK: TSelector must implement IForeignKeySelector<TFk, TPk>",
						"Selector type '{0}' used in [DataCacheForeignKey<{1}, {0}>(...)] on '{2}' does not implement IForeignKeySelector<TFk, TPk>.",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					fkRaw.Property.Locations.FirstOrDefault(),
					fkRaw.SelectorType.Name,
					fkRaw.ReferencedType?.Name ?? "?",
					fkRaw.Property.Name));
				continue;
			}

			var tFk = fkSelectorIface.TypeArguments[0];
			var tPk = fkSelectorIface.TypeArguments[1];

			if (!SymbolEqualityComparer.Default.Equals(tFk, fkPropType)) {
				context.ReportDiagnostic(Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE046",
						"Selector FK: TFk doesn't match FK property type",
						"Selector '{0}' implements IForeignKeySelector<{1}, ...> but FK property '{2}' has type '{3}'.",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					fkRaw.Property.Locations.FirstOrDefault(),
					fkRaw.SelectorType.Name,
					tFk.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
					fkRaw.Property.Name,
					fkPropType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
			}

			if (targetPkType != null && !SymbolEqualityComparer.Default.Equals(tPk, targetPkType)) {
				context.ReportDiagnostic(Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE046",
						"Selector FK: TPk doesn't match target PK type",
						"Selector '{0}' implements IForeignKeySelector<..., {1}> but target '{2}' has PK type '{3}'.",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					fkRaw.Property.Locations.FirstOrDefault(),
					fkRaw.SelectorType.Name,
					tPk.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
					fkRaw.ReferencedType?.Name ?? "?",
					targetPkType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
			}
		}

		// Validate ManyToOne FK constraints:
		//   - must not be on the PK property
		//   - if an explicit [DataCacheIndex(...)] is present on the same property:
		//       Unique or Range → error
		//       Many + Symmetric=false → warning (auto-upgrade happens during emission)
		foreach (var fkRaw in foreignKeyPropertiesRaw) {
			var joinTypeForVal = fkRaw.JoinType;
			if (joinTypeForVal != "ManyToOne") continue;
			if (IsIndexedEnumForeignKey(fkRaw.Property)) continue; // CACHE052 replaces CACHE041 / CACHE042

			if (keyPropertyName != null && fkRaw.Property.Name == keyPropertyName) {
				context.ReportDiagnostic(Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE040",
						"ManyToOne foreign key on primary key",
						"Property '{0}' is the cache primary key — [DataCacheForeignKey<{1}>(ManyToOne)] is not allowed on the PK property. Use a separate FK property.",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					fkRaw.Property.Locations.FirstOrDefault(),
					fkRaw.Property.Name,
					fkRaw.ReferencedType?.Name ?? "?"));
			}

			var conflictingIndex = indexedPropertiesRaw
				.FirstOrDefault(ip => ip.Property.Name == fkRaw.Property.Name);
			if (conflictingIndex.IndexAttribute != null) {
				if (conflictingIndex.IndexType != "Many") {
					context.ReportDiagnostic(Diagnostic.Create(
						new DiagnosticDescriptor(
							"CACHE041",
							"ManyToOne FK conflicts with explicit index type",
							"Property '{0}' has [DataCacheForeignKey<{1}>(ManyToOne)] but also an explicit [DataCacheIndex({2})]. Only DataCacheIndexType.Many is compatible; remove the explicit index or change it to Many (Symmetric=true).",
							"CacheGenerator",
							DiagnosticSeverity.Error,
							true),
						fkRaw.Property.Locations.FirstOrDefault(),
						fkRaw.Property.Name,
						fkRaw.ReferencedType?.Name ?? "?",
						conflictingIndex.IndexType));
				}
				else if (!GetIndexSymmetric(conflictingIndex.IndexAttribute)) {
					context.ReportDiagnostic(Diagnostic.Create(
						new DiagnosticDescriptor(
							"CACHE042",
							"ManyToOne FK auto-upgrading explicit index to Symmetric=true",
							"Property '{0}' has [DataCacheForeignKey<{1}>(ManyToOne)] and an explicit [DataCacheIndex(Many, Symmetric=false)]. Codegen will upgrade the index to Symmetric=true so JoinWith{1} sugar can use the .Reverse lookup.",
							"CacheGenerator",
							DiagnosticSeverity.Warning,
							true),
						fkRaw.Property.Locations.FirstOrDefault(),
						fkRaw.Property.Name,
						fkRaw.ReferencedType?.Name ?? "?"));
				}
			}
		}

		// Validate foreign key references
		foreach (var fkRaw in foreignKeyPropertiesRaw) {
			var referencedType = fkRaw.ReferencedType;
			if (referencedType == null) continue;
			// Selector-form FKs handle type translation via the selector; bypass the strict
			// property-type-equals-target-PK-type check (CACHE009). Their dedicated validators
			// CACHE045/CACHE046 already enforce that TFk/TPk match.
			if (fkRaw.SelectorType != null) continue;

			// Check if referenced type has [DataCache] attribute
			var hasDataCacheAttr = FindAttribute(referencedType, AttributeNames.DataCache) != null;

			if (!hasDataCacheAttr) {
				var diagnostic = Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE008",
						"Invalid foreign key reference",
						"Property '{0}' has [DataCacheForeignKey<{1}>] but type '{1}' does not have [DataCache] attribute.",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					fkRaw.Property.Locations.FirstOrDefault(),
					fkRaw.Property.Name,
					referencedType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
				context.ReportDiagnostic(diagnostic);
				continue;
			}

			// Get the key type of the referenced cache using helper
			var (_, referencedKeyTypeName, _) = ExtractKeyInfo(referencedType);
			var referencedKeyType = referencedType.GetMembers()
				.OfType<IPropertySymbol>()
				.FirstOrDefault(p => FindAttribute(p, AttributeNames.DataCacheKey) != null)?.Type;

			// Fallback to interface if no key property
			if (referencedKeyType == null) {
				var dataCacheItemInterface = referencedType.AllInterfaces
					.FirstOrDefault(i => i.OriginalDefinition.ToDisplayString() == AttributeNames.DataCacheItem);
				if (dataCacheItemInterface != null && dataCacheItemInterface.TypeArguments.Length >= 2)
					referencedKeyType = dataCacheItemInterface.TypeArguments[0];
			}

			// Validate that the property type matches the referenced cache's key type.
			// Collection FK (List<TKey> etc.): the ELEMENT type must equal the referenced PK type —
			// the property is the owner's set of references (M:N). A collection FK only supports
			// ManyToOne; OneToOne-on-collection is rejected (CACHE050).
			if (referencedKeyType != null) {
				var propertyType = fkRaw.Property.Type;
				var isCollectionFk = IsCollectionType(propertyType, out var collectionElementType);

				if (isCollectionFk) {
					if (fkRaw.JoinType == "OneToOne") {
						context.ReportDiagnostic(Diagnostic.Create(
							new DiagnosticDescriptor(
								"CACHE050",
								"OneToOne foreign key on collection property",
								"Property '{0}' has a collection type '{1}' but [DataCacheForeignKey<{2}>(OneToOne)] is declared. Collection foreign keys only support DataCacheJoinType.ManyToOne (M:N collection join). Use ManyToOne or a scalar FK property.",
								"CacheGenerator",
								DiagnosticSeverity.Error,
								true),
							fkRaw.Property.Locations.FirstOrDefault(),
							fkRaw.Property.Name,
							propertyType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
							referencedType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
					}
					else if (collectionElementType != null &&
					         !SymbolEqualityComparer.Default.Equals(collectionElementType, referencedKeyType)) {
						context.ReportDiagnostic(Diagnostic.Create(
							new DiagnosticDescriptor(
								"CACHE049",
								"Collection foreign key element type mismatch",
								"Property '{0}' is a collection with element type '{1}' but [DataCacheForeignKey<{2}>] references a cache with key type '{3}'. The collection element type must match the referenced cache's key type.",
								"CacheGenerator",
								DiagnosticSeverity.Error,
								true),
							fkRaw.Property.Locations.FirstOrDefault(),
							fkRaw.Property.Name,
							collectionElementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
							referencedType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
							referencedKeyType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
					}
				}
				else if (GetEnumForeignKeyKeyType(fkRaw.Property) != null) {
					// An enum over the key type: accepted, indexed by the key type. An explicit index on the
					// same property would replace the FK's auto index with one keyed by the enum.
					if (IsIndexedEnumForeignKey(fkRaw.Property))
						context.ReportDiagnostic(Diagnostic.Create(
							new DiagnosticDescriptor(
								"CACHE052",
								"Explicit index on an enum foreign key",
								"Property '{0}' is an enum foreign key to '{1}' and also has [DataCacheIndex]. An enum foreign key is indexed by the referenced key type '{2}', and that index already serves With{0}; remove [DataCacheIndex].",
								"CacheGenerator",
								DiagnosticSeverity.Error,
								true),
							fkRaw.Property.Locations.FirstOrDefault(),
							fkRaw.Property.Name,
							referencedType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
							referencedKeyType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
				}
				else if (!SymbolEqualityComparer.Default.Equals(propertyType, referencedKeyType)) {
					var diagnostic = Diagnostic.Create(
						new DiagnosticDescriptor(
							"CACHE009",
							"Foreign key type mismatch",
							"Property '{0}' has type '{1}' but [DataCacheForeignKey<{2}>] references a cache with key type '{3}'. The property type must match the referenced cache's key type, or be an enum whose underlying type is that key type.",
							"CacheGenerator",
							DiagnosticSeverity.Error,
							true),
						fkRaw.Property.Locations.FirstOrDefault(),
						fkRaw.Property.Name,
						propertyType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
						referencedType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
						referencedKeyType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
					context.ReportDiagnostic(diagnostic);
				}
			}
		}

		// Every FK diagnostic is reported; drop the mismatched FKs so nothing below emits an index or a
		// join over them (it would not bind, and its errors would bury the diagnostic).
		foreignKeyPropertiesRaw = foreignKeyPropertiesRaw
			.Where(x => !IsMismatchedForeignKey(x.Property, x.ReferencedType, x.SelectorType))
			.ToList();

		// Find properties with [DataCacheGlobalLastUpdateIndex<T>] attribute using helper
		var globalLastUpdateIndexPropertiesRaw = ExtractGlobalLastUpdateIndexProperties(classSymbol);
		// Convert to anonymous type for compatibility with existing code
		var globalLastUpdateIndexProperties = globalLastUpdateIndexPropertiesRaw
			.Select(x => new { x.Property, IndexType = x.IndexType, x.TimestampPropertyName, x.FilterType })
			.Where(x => x.IndexType != null)
			.ToList();

		// Validate filtered-form global index constraints (DataCacheGlobalLastUpdateIndex<TIndex, TFilter>):
		//   CACHE032 — TFilter doesn't implement IDataCacheGlobalLastUpdateFilter<TValue>.
		//   CACHE033 — TFilter's TValue doesn't match the owning [DataCache] entity type.
		foreach (var giRaw in globalLastUpdateIndexPropertiesRaw) {
			if (giRaw.FilterType is null) continue; // not a filtered-form global index

			// A filter struct may implement IDataCacheGlobalLastUpdateFilter<T> for more than one T. Collect all
			// closures and accept if ANY targets the owning entity — picking the first arbitrarily would
			// spuriously reject a valid multi-entity filter (or accept a wrong one) based on interface order.
			var filterIfaces = giRaw.FilterType.AllInterfaces
				.Where(i => i.OriginalDefinition.ToDisplayString() == AttributeNames.IDataCacheGlobalLastUpdateFilterOriginalDefinition)
				.ToList();

			if (filterIfaces.Count == 0) {
				context.ReportDiagnostic(Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE032",
						"Filtered global index: TFilter must implement IDataCacheGlobalLastUpdateFilter<TValue>",
						"Filter type '{0}' used in [DataCacheGlobalLastUpdateIndex<{1}, {0}>(...)] on '{2}' does not implement IDataCacheGlobalLastUpdateFilter<TValue>.",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					giRaw.Property.Locations.FirstOrDefault(),
					giRaw.FilterType.Name,
					giRaw.IndexType?.Name ?? "?",
					giRaw.Property.Name));
				continue;
			}

			if (!filterIfaces.Any(i => SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], classSymbol))) {
				context.ReportDiagnostic(Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE033",
						"Filtered global index: TValue doesn't match the entity type",
						"Filter '{0}' implements IDataCacheGlobalLastUpdateFilter<{1}> but the owning entity is '{2}'.",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					giRaw.Property.Locations.FirstOrDefault(),
					giRaw.FilterType.Name,
					filterIfaces[0].TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
					classSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
			}

			// The generated registration names the filter struct by its fully-qualified name; a private/
			// protected/file-local filter is unreachable from the generated file (CS0122).
			if (!IsAccessibleToGeneratedCode(giRaw.FilterType)) {
				context.ReportDiagnostic(Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE034",
						"Filtered global index: TFilter must be accessible to generated code",
						"Filter type '{0}' used in [DataCacheGlobalLastUpdateIndex<{1}, {0}>(...)] on '{2}' is not accessible to generated code; make it (and any containing type) at least internal and not file-local.",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					giRaw.Property.Locations.FirstOrDefault(),
					giRaw.FilterType.Name,
					giRaw.IndexType?.Name ?? "?",
					giRaw.Property.Name));
			}
		}

		// Find properties with [DataCacheHasValueIndex] attribute
		var hasValueIndexProperties = ExtractHasValueIndexProperties(classSymbol);

		// Validate has-value index properties (must be nullable/reference type or boolean)
		foreach (var hvIndex in hasValueIndexProperties) {
			if (!IsNullableOrBooleanType(hvIndex.Property)) {
				var diagnostic = Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE022",
						"Invalid HasValue index type",
						"Property '{0}' marked with [DataCacheHasValueIndex] must be a reference type, nullable value type, or boolean.",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					hvIndex.Property.Locations.FirstOrDefault(),
					hvIndex.Property.Name);
				context.ReportDiagnostic(diagnostic);
			}
		}

		// Find properties with [DataCacheHasNotValueIndex] attribute
		var hasNotValueIndexProperties = ExtractHasNotValueIndexProperties(classSymbol);

		// Validate has-not-value index properties (must be nullable/reference type or boolean)
		foreach (var hvnIndex in hasNotValueIndexProperties) {
			if (!IsNullableOrBooleanType(hvnIndex.Property)) {
				var diagnostic = Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE023",
						"Invalid HasNotValue index type",
						"Property '{0}' marked with [DataCacheHasNotValueIndex] must be a reference type, nullable value type, or boolean.",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					hvnIndex.Property.Locations.FirstOrDefault(),
					hvnIndex.Property.Name);
				context.ReportDiagnostic(diagnostic);
			}
		}

		// Find properties with [DataCacheValueIndex] attribute
		var valueIndexProperties = ExtractValueIndexProperties(classSymbol);

		// Find properties with [DataCacheNoValueIndex] attribute
		var noValueIndexProperties = ExtractNoValueIndexProperties(classSymbol);

		var sb = new StringBuilder();
		var queryParserClassName = $"{cacheClassName}QueryParser";

		sb.AppendLine("// <auto-generated/>");
		sb.AppendLine("// This file was generated by Prague.Codegen. DO NOT EDIT!");
		sb.AppendLine("#nullable enable");
		sb.AppendLine("#pragma warning disable CS1591, CS8601, CS8604, CS8625, CS8619");
		sb.AppendLine();
		sb.AppendLine($"namespace {namespaceName} {{");
		// Explicit, so the file does not depend on the consumer's ImplicitUsings (DateTimeOffset, MemoryExtensions).
		sb.AppendLine("    using global::System;");
		sb.AppendLine("    using Prague.Core;");
		sb.AppendLine("    using Prague.Core.TypeSystem;");
		sb.AppendLine("    using Prague.Core.Utils;");
		sb.AppendLine("    using System.Collections.Generic;");
		sb.AppendLine("    using System.Runtime.CompilerServices;");
		sb.AppendLine();
		sb.AppendLine(
			$"    public partial class {cacheClassName} : Prague.Core.IDataCache<{keyTypeName}, {documentTypeName}>, Prague.Core.IDataCache<{cacheClassName}, {keyTypeName}, {documentTypeName}>, Prague.Core.ICacheRegisterable<{cacheClassName}> {{");
		sb.AppendLine($"        public InMemoryDataCache<{keyTypeName}, {documentTypeName}> Cache {{ get; }}");
		sb.AppendLine("        private DataCacheStatistics _statistics;");
		sb.AppendLine("        public DataCacheStatistics Statistics => _statistics;");

		// Single source of truth for "which global index backs the key-type UpdatedAfter": both the field
		// declaration (here) and the AddGlobalIndexes assignment below reuse this one selection.
		// Prefer an UNFILTERED index: a filtered one would silently make the keyless UpdatedAfter(...) return
		// only filter-passing entities. The unfiltered form always wins; a filtered index backs UpdatedAfter
		// only when no unfiltered index is declared on the key property.
		var globalIndexOnKeyForField = globalLastUpdateIndexProperties
			.Where(g => g!.Property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == keyTypeName)
			.OrderBy(g => g!.FilterType == null ? 0 : 1)
			.FirstOrDefault();

		if (globalIndexOnKeyForField != null) {
			var globalIndexTypeName = globalIndexOnKeyForField.IndexType!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
			sb.AppendLine();
			sb.AppendLine($"        internal {globalIndexTypeName}? _keyGlobalIndex;");
		}

		// Generate index fields for explicitly indexed properties
		foreach (var indexed in indexedProperties) {
			var prop = indexed.Property;
			var indexType = GetIndexType(indexed.IndexAttribute!);
			var isSymmetric = GetIndexSymmetric(indexed.IndexAttribute!);
			// Auto-upgrade: if this property is a ManyToOne FK, force Symmetric=true (CACHE042 warning was already emitted during validation).
			if (indexType == "Many" && !isSymmetric &&
			    foreignKeyPropertiesRaw.Any(fk => fk.Property.Name == prop.Name && fk.JoinType == "ManyToOne")) {
				isSymmetric = true;
			}
			var indexName = $"{prop.Name}Index";
			var propertyType = prop.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

			// A Many index on a collection property indexes the entity under EACH element. Emit the
			// symmetric collection index (forward element → {owners} + reverse owner → {elements}); the
			// reverse half powers M:N collection joins.
			ITypeSymbol? manyElementType = null;
			var isCollectionMany = indexType == "Many" && IsCollectionType(prop.Type, out manyElementType);

			sb.AppendLine();
			if (indexType == "Unique" && isSymmetric)
				sb.AppendLine(
					$"        public readonly CacheSymmetricUniqueIndex<{keyTypeName}, {documentTypeName}, {propertyType}> {indexName};");
			else if (indexType == "Unique")
				sb.AppendLine(
					$"        public readonly CacheUniqueIndex<{keyTypeName}, {documentTypeName}, {propertyType}> {indexName};");
			else if (isCollectionMany)
				sb.AppendLine(
					$"        public readonly CacheCollectionSymmetricKeyValueListIndex<{keyTypeName}, {documentTypeName}, {manyElementType!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}> {indexName};");
			else if (indexType == "Many" && isSymmetric)
				sb.AppendLine(
					$"        public readonly CacheSymmetricKeyValueListIndex<{keyTypeName}, {documentTypeName}, {propertyType}> {indexName};");
			else if (indexType == "Many")
				sb.AppendLine(
					$"        public readonly CacheKeyValueListIndex<{keyTypeName}, {documentTypeName}, {propertyType}> {indexName};");
			else if (indexType == "Range")
				sb.AppendLine(
					$"        public readonly CacheRangeIndex<{keyTypeName}, {documentTypeName}, {propertyType}> {indexName};");
		}

		// Generate index fields for foreign key properties (auto-created based on JoinType)
		// Track which foreign key properties need auto-created indexes.
		// Tuple: (Property, IndexType, IndexName, IsSymmetric) — IsSymmetric=true for ManyToOne.
		var foreignKeyIndexes = new List<(IPropertySymbol Property, string IndexType, string IndexName, bool IsSymmetric, INamedTypeSymbol? SelectorType, bool FkOnPk)>();
		var foreignKeyFieldsStart = sb.Length;
		foreach (var fk in foreignKeyProperties) {
			var prop = fk.Property;
			var fkAttr = fk.ForeignKeyAttribute!;

			// Check if an explicit index already exists for this property
			var hasExplicitIndex = indexedProperties.Any(ip => ip.Property.Name == prop.Name);
			if (hasExplicitIndex)
				continue; // Skip - use the explicit index instead

			// JoinType is precomputed (already inverted for virtual / dual-form FKs).
			var joinType = fk.JoinType;
			var indexType = GetIndexTypeForForeignKey(joinType);
			var isSymmetric = IsSymmetricForeignKey(joinType);
			var indexName = $"{prop.Name}Index";
			// An enum FK over the key type is indexed by the key type (see GetEnumForeignKeyKeyType).
			var propertyType = ForeignKeyIndexKeyTypeName(prop);

			// Selector-form FK: emit a symmetric index keyed by the FK property's RAW type.
			// The selector is applied at JOIN time (via the selector-at-join JoinOne overload),
			// NOT at index-build time. Keying by the raw FK type lets With{Property}(rawType)
			// work as a plain standalone filter (independent of any join).
			// JoinType drives the index shape:
			//   OneToOne ON PK → no left-side index (right cache's KeyIndex + static method-group
			//                    PK+selector JoinOne overload covers it, zero-alloc)
			//   OneToOne on non-PK → CacheSymmetricUniqueIndex (Shape L1)
			//   ManyToOne (always non-PK) → CacheSymmetricKeyValueListIndex (Shape A1)
			if (fk.SelectorType != null) {
				var fkOnPk = keyPropertyName != null && prop.Name == keyPropertyName;

				// OneToOne + selector on PK: skip index emission entirely — forward sugar delegates
				// to the existing PK+selector JoinOne overload using the right cache's KeyIndex.
				if (joinType == "OneToOne" && fkOnPk)
					continue;

				var selectorIndexType = joinType == "ManyToOne" ? "Many" : "Unique";
				foreignKeyIndexes.Add((prop, selectorIndexType, indexName, true, fk.SelectorType, fkOnPk));

				sb.AppendLine();
				if (selectorIndexType == "Many")
					sb.AppendLine(
						$"        public readonly CacheSymmetricKeyValueListIndex<{keyTypeName}, {documentTypeName}, {propertyType}> {indexName};");
				else
					sb.AppendLine(
						$"        public readonly CacheSymmetricUniqueIndex<{keyTypeName}, {documentTypeName}, {propertyType}> {indexName};");
				continue;
			}

			// Collection FK (List<TKey> etc.) with ManyToOne → auto-create the symmetric collection
			// index (element → {owners} forward + owner → {elements} reverse). This is the M:N
			// driving index for both forward (owner→referenced) and reverse (element→owners) joins.
			ITypeSymbol? fkElementType = null;
			var isCollectionFk = indexType == "Many" && IsCollectionType(prop.Type, out fkElementType) && fkElementType != null;
			if (isCollectionFk) {
				foreignKeyIndexes.Add((prop, "Collection", indexName, true, null, false));
				sb.AppendLine();
				sb.AppendLine(
					$"        public readonly CacheCollectionSymmetricKeyValueListIndex<{keyTypeName}, {documentTypeName}, {fkElementType!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}> {indexName};");
				continue;
			}

			// A non-selector OneToOne FK on a non-PK property drives the forward JoinWith{T}
			// through JoinOneLeftUniqueIndexResolver, which reads the index's .Reverse — so the
			// auto index has to be the symmetric variant (same shape the selector form already
			// emits). A OneToOne FK ON the PK joins PK-to-PK and needs no reverse map, so it
			// keeps the plain unique index.
			var fkOnPkPlain = keyPropertyName != null && prop.Name == keyPropertyName;
			var isSymmetricUnique = indexType == "Unique" && !fkOnPkPlain;
			foreignKeyIndexes.Add((prop, indexType, indexName, isSymmetric || isSymmetricUnique, null, fkOnPkPlain));

			sb.AppendLine();
			if (isSymmetricUnique) // Unique + Symmetric (OneToOne on a non-PK property)
				sb.AppendLine(
					$"        public readonly CacheSymmetricUniqueIndex<{keyTypeName}, {documentTypeName}, {propertyType}> {indexName};");
			else if (indexType == "Unique")
				sb.AppendLine(
					$"        public readonly CacheUniqueIndex<{keyTypeName}, {documentTypeName}, {propertyType}> {indexName};");
			else if (isSymmetric) // Many + Symmetric (ManyToOne)
				sb.AppendLine(
					$"        public readonly CacheSymmetricKeyValueListIndex<{keyTypeName}, {documentTypeName}, {propertyType}> {indexName};");
			else // Many non-symmetric (legacy OneToMany)
				sb.AppendLine(
					$"        public readonly CacheKeyValueListIndex<{keyTypeName}, {documentTypeName}, {propertyType}> {indexName};");
		}

		// Derived indexes: a foreign key's index, direct- or dual-form, is built only when some join or filter uses it.
		var derivedForeignKeys = DerivedForeignKeyIndexes(classSymbol, foreignKeyIndexes);
		if (derivedForeignKeys.Count > 0)
			RewriteDerivedForeignKeyFields(sb, foreignKeyFieldsStart, derivedForeignKeys, cacheClassName);

		// Generate index fields for has-value indexes
		foreach (var hvIndex in hasValueIndexProperties) {
			sb.AppendLine();
			sb.AppendLine(
				$"        public readonly CacheKeySetIndex<{keyTypeName}, {documentTypeName}> {hvIndex.IndexName};");
		}

		// Generate index fields for has-not-value indexes
		foreach (var hvnIndex in hasNotValueIndexProperties) {
			sb.AppendLine();
			sb.AppendLine(
				$"        public readonly CacheKeySetIndex<{keyTypeName}, {documentTypeName}> {hvnIndex.IndexName};");
		}

		// Generate index fields for value indexes
		foreach (var vIndex in valueIndexProperties) {
			sb.AppendLine();
			sb.AppendLine(
				$"        public readonly CacheKeySetIndex<{keyTypeName}, {documentTypeName}> {vIndex.IndexName};");
		}

		// Generate index fields for no-value indexes
		foreach (var nvIndex in noValueIndexProperties) {
			sb.AppendLine();
			sb.AppendLine(
				$"        public readonly CacheKeySetIndex<{keyTypeName}, {documentTypeName}> {nvIndex.IndexName};");
		}

		// Collect all cache references we need (both forward and reverse)
		var allRequiredCaches = new HashSet<string>();

		// Generate fields for foreign key cache references (forward joins)
		foreach (var fkRaw in foreignKeyPropertiesRaw) {
			var referencedType = fkRaw.ReferencedType;
			if (referencedType == null) continue;

			var cacheInfo = GetReferencedCacheInfo(referencedType);
			if (cacheInfo == null) continue;

			var fullReferencedCacheClassName = $"{cacheInfo.Value.Namespace}.{cacheInfo.Value.CacheClassName}";
			var fieldName = $"_{referencedType.Name.ToLower()}Cache";

			if (allRequiredCaches.Add(fieldName)) {
				sb.AppendLine();
				sb.AppendLine($"        internal {fullReferencedCacheClassName}? {fieldName};");
			}
		}

		// Generate fields for reverse references (caches that reference this entity)
		foreach (var (otherNs, otherCacheName, otherFullName, otherClassSymbol) in allCacheInfo) {
			if (SymbolEqualityComparer.Default.Equals(otherClassSymbol, classSymbol))
				continue;

			// Reverse direction: skip selector-form FKs (selectors aren't invertible).
			var otherForeignKeys = ExtractForeignKeyProperties(otherClassSymbol);

			foreach (var fk in otherForeignKeys) {
				if (fk.SelectorType != null) continue;
				var referencedType = fk.ReferencedType;
				if (referencedType != null && SymbolEqualityComparer.Default.Equals(referencedType, classSymbol)) {
					var fieldName = $"_{otherClassSymbol.Name.ToLower()}Cache";
					if (allRequiredCaches.Add(fieldName)) {
						sb.AppendLine();
						sb.AppendLine($"        internal {otherFullName}? {fieldName};");
					}
				}
			}
		}

		// Dual-form FKs on classSymbol's OWN properties also create joinable relationships to other
		// entities (X.rightProperty → classSymbol). The joinable sugar needs an _xcache field here.
		foreach (var anchorProp in classSymbol.GetMembers().OfType<IPropertySymbol>()) {
			foreach (var attr in anchorProp.GetAttributes()) {
				if (attr.AttributeClass is null) continue;
				if (attr.AttributeClass.OriginalDefinition.ToDisplayString() != AttributeNames.DataCacheForeignKey)
					continue;
				if (attr.ConstructorArguments.Length != 2) continue;
				var xType = attr.AttributeClass.TypeArguments.FirstOrDefault() as INamedTypeSymbol;
				if (xType is null || SymbolEqualityComparer.Default.Equals(xType, classSymbol)) continue;
				var xInfo = allCacheInfo.FirstOrDefault(i => SymbolEqualityComparer.Default.Equals(i.ClassSymbol, xType));
				if (xInfo.ClassSymbol is null) continue;
				var fieldName = $"_{xType.Name.ToLower()}Cache";
				if (allRequiredCaches.Add(fieldName)) {
					var xFullName = $"global::{xInfo.Namespace}.{xInfo.CacheClassName}";
					sb.AppendLine();
					sb.AppendLine($"        internal {xFullName}? {fieldName};");
				}
			}
		}

		// Generate constructor
		sb.AppendLine();
		sb.AppendLine($"        public {cacheClassName}(DataCacheStatisticsCollector? statisticsCollector = null)");
		sb.AppendLine("        {");
		sb.AppendLine(
			$"            Cache = statisticsCollector != null ? new InMemoryDataCache<{keyTypeName}, {documentTypeName}>(statisticsCollector) : new InMemoryDataCache<{keyTypeName}, {documentTypeName}>();");
		sb.AppendLine("            _statistics = DataCacheStatistics.Create(Cache);");

		// Initialize explicit indexes
		foreach (var indexed in indexedProperties) {
			var prop = indexed.Property;
			var indexType = GetIndexType(indexed.IndexAttribute!);
			var isSymmetric = GetIndexSymmetric(indexed.IndexAttribute!);
			// Auto-upgrade: ManyToOne FK requires symmetric.
			if (indexType == "Many" && !isSymmetric &&
			    foreignKeyPropertiesRaw.Any(fk => fk.Property.Name == prop.Name && fk.JoinType == "ManyToOne")) {
				isSymmetric = true;
			}
			var indexName = $"{prop.Name}Index";
			var isCollectionMany = indexType == "Many" && IsCollectionType(prop.Type, out _);

			if (indexType == "Unique" && isSymmetric) {
				sb.AppendLine($"            {indexName} = Cache.AddSymmetricKeyValueIndex(static (key, doc) => doc.{prop.Name});");
				sb.AppendLine(
					$"            DataCacheStatisticsMarshall.AddIndex(_statistics, \"{indexName}\", DataCacheIndexType.Unique, {indexName});");
			}
			else if (indexType == "Unique") {
				sb.AppendLine($"            {indexName} = Cache.AddKeyValueIndex(static (key, doc) => doc.{prop.Name});");
				sb.AppendLine(
					$"            DataCacheStatisticsMarshall.AddIndex(_statistics, \"{indexName}\", DataCacheIndexType.Unique, {indexName});");
			}
			else if (isCollectionMany) {
				var capacityArg = RenderInitialCapacityArgument(GetIndexInitialCapacity(indexed.IndexAttribute!));
				sb.AppendLine(
					$"            {indexName} = Cache.CacheCollectionSymmetricKeyValueListIndex(static (key, doc) => doc.{prop.Name}{capacityArg});");
				sb.AppendLine(
					$"            DataCacheStatisticsMarshall.AddIndex(_statistics, \"{indexName}\", DataCacheIndexType.Many, {indexName});");
			}
			else if (indexType == "Many" && isSymmetric) {
				var capacityArg = RenderInitialCapacityArgument(GetIndexInitialCapacity(indexed.IndexAttribute!));
				sb.AppendLine(
					$"            {indexName} = Cache.CacheSymmetricKeyValueListIndex(static (key, doc) => doc.{prop.Name}{capacityArg});");
				sb.AppendLine(
					$"            DataCacheStatisticsMarshall.AddIndex(_statistics, \"{indexName}\", DataCacheIndexType.Many, {indexName});");
			}
			else if (indexType == "Many") {
				var capacityArg = RenderInitialCapacityArgument(GetIndexInitialCapacity(indexed.IndexAttribute!));
				sb.AppendLine(
					$"            {indexName} = Cache.CacheKeyValueListIndex(static (key, doc) => doc.{prop.Name}{capacityArg});");
				sb.AppendLine(
					$"            DataCacheStatisticsMarshall.AddIndex(_statistics, \"{indexName}\", DataCacheIndexType.Many, {indexName});");
			}
			else if (indexType == "Range") {
				sb.AppendLine($"            {indexName} = Cache.CacheRangeIndex(static (key, doc) => doc.{prop.Name});");
				sb.AppendLine(
					$"            DataCacheStatisticsMarshall.AddIndex(_statistics, \"{indexName}\", DataCacheIndexType.Range, {indexName});");
			}
		}

		// Initialize auto-created foreign key indexes
		var foreignKeyInitStart = sb.Length;
		foreach (var (prop, indexType, indexName, isSymmetricFk, selectorType, fkOnPk) in foreignKeyIndexes)
			if (selectorType != null) {
				// Selector form: emit symmetric index keyed by the FK property's RAW type.
				// The selector is applied at JOIN time, not here — so the index lambda stores the
				// raw FK value. This is what makes With{Property}(rawType) a usable plain filter.
				// indexType="Unique" → CacheSymmetricUniqueIndex; indexType="Many" → CacheSymmetricKeyValueListIndex.
				var lambdaArg = fkOnPk ? "key" : $"doc.{prop.Name}";
				if (indexType == "Many") {
					sb.AppendLine($"            {indexName} = Cache.CacheSymmetricKeyValueListIndex(static (key, doc) => {lambdaArg});");
					sb.AppendLine(
						$"            DataCacheStatisticsMarshall.AddIndex(_statistics, \"{indexName}\", DataCacheIndexType.Many, {indexName});");
				}
				else {
					sb.AppendLine($"            {indexName} = Cache.AddSymmetricKeyValueIndex(static (key, doc) => {lambdaArg});");
					sb.AppendLine(
						$"            DataCacheStatisticsMarshall.AddIndex(_statistics, \"{indexName}\", DataCacheIndexType.Unique, {indexName});");
				}
			}
			else if (indexType == "Collection") {
				// Collection FK (ManyToOne on List<TKey>): symmetric collection index keyed per element.
				sb.AppendLine(
					$"            {indexName} = Cache.CacheCollectionSymmetricKeyValueListIndex(static (key, doc) => doc.{prop.Name});");
				sb.AppendLine(
					$"            DataCacheStatisticsMarshall.AddIndex(_statistics, \"{indexName}\", DataCacheIndexType.Many, {indexName});");
			}
			else if (indexType == "Unique" && isSymmetricFk) {
				// OneToOne on a non-PK property: the forward JoinWith{T} reads .Reverse.
				sb.AppendLine($"            {indexName} = Cache.AddSymmetricKeyValueIndex(static (key, doc) => {ForeignKeyValue(prop)});");
				sb.AppendLine(
					$"            DataCacheStatisticsMarshall.AddIndex(_statistics, \"{indexName}\", DataCacheIndexType.Unique, {indexName});");
			}
			else if (indexType == "Unique") {
				sb.AppendLine($"            {indexName} = Cache.AddKeyValueIndex(static (key, doc) => {ForeignKeyValue(prop)});");
				sb.AppendLine(
					$"            DataCacheStatisticsMarshall.AddIndex(_statistics, \"{indexName}\", DataCacheIndexType.Unique, {indexName});");
			}
			else if (isSymmetricFk) {
				// Many + Symmetric (ManyToOne)
				sb.AppendLine(
					$"            {indexName} = Cache.CacheSymmetricKeyValueListIndex(static (key, doc) => {ForeignKeyValue(prop)});");
				sb.AppendLine(
					$"            DataCacheStatisticsMarshall.AddIndex(_statistics, \"{indexName}\", DataCacheIndexType.Many, {indexName});");
			}
			else {
				// Many non-symmetric (legacy OneToMany)
				sb.AppendLine(
					$"            {indexName} = Cache.CacheKeyValueListIndex(static (key, doc) => {ForeignKeyValue(prop)});");
				sb.AppendLine(
					$"            DataCacheStatisticsMarshall.AddIndex(_statistics, \"{indexName}\", DataCacheIndexType.Many, {indexName});");
			}

		var derivedForeignKeyFactories = derivedForeignKeys.Count > 0
			? TakeDerivedForeignKeyInitializers(sb, foreignKeyInitStart, derivedForeignKeys)
			: new List<(string Member, string Create)>();

		// Initialize has-value indexes
		foreach (var hvIndex in hasValueIndexProperties) {
			var prop = hvIndex.Property;
			// For boolean types, "has value" means true; for nullable types, "has value" means != null
			var predicate = prop.Type.SpecialType == SpecialType.System_Boolean
				? $"doc.{prop.Name}"
				: $"doc.{prop.Name} != null";
			sb.AppendLine($"            {hvIndex.IndexName} = Cache.AddKeySetIndex(static (key, doc) => {predicate});");
		}

		// Initialize has-not-value indexes
		foreach (var hvnIndex in hasNotValueIndexProperties) {
			var prop = hvnIndex.Property;
			// For boolean types, "has not value" means false; for nullable types, "has not value" means == null
			var predicate = prop.Type.SpecialType == SpecialType.System_Boolean
				? $"!doc.{prop.Name}"
				: $"doc.{prop.Name} == null";
			sb.AppendLine($"            {hvnIndex.IndexName} = Cache.AddKeySetIndex(static (key, doc) => {predicate});");
		}

		// Initialize value indexes
		foreach (var vIndex in valueIndexProperties) {
			var prop = vIndex.Property;
			var comparison = GenerateComparisonExpression($"doc.{prop.Name}", vIndex.Operation, vIndex.ValueLiteral);
			sb.AppendLine($"            {vIndex.IndexName} = Cache.AddKeySetIndex(static (key, doc) => {comparison});");
		}

		// Initialize no-value indexes (inverted comparison)
		foreach (var nvIndex in noValueIndexProperties) {
			var prop = nvIndex.Property;
			var invertedComparison = GenerateInvertedComparisonExpression($"doc.{prop.Name}", nvIndex.Operation, nvIndex.ValueLiteral);
			sb.AppendLine($"            {nvIndex.IndexName} = Cache.AddKeySetIndex(static (key, doc) => {invertedComparison});");
		}

		// Initialize QueryParser at end of constructor
		sb.AppendLine($"            QueryParser = new {queryParserClassName}(this);");
		// Derived indexes: add the sets the hosting executable registered (CacheGenerator.DerivedIndexes.cs).
		var deriveIndexes = IsDeriveIndexes(classSymbol);
		var derivedMembers = GetDerivedMembers(classSymbol, keyPropertyName, ExplicitlyIndexed(classSymbol, allCacheInfo.Select(i => i.ClassSymbol)));
		if (deriveIndexes) {
			sb.AppendLine($"            global::Prague.Core.DerivedIndexes<{cacheClassName}>.Apply(this);");
			sb.AppendLine("            Cache.AddDerivedIndexStatistics(_statistics);");
		}
		sb.AppendLine("        }");

		// Generate overload with boolean parameter
		sb.AppendLine();
		sb.AppendLine($"        public {cacheClassName}(bool collectStatistics)");
		sb.AppendLine("            : this(collectStatistics ? new DataCacheCountersStatisticsCollector() : null) { }");

		EmitDerivedIndexProperties(sb, derivedMembers, cacheClassName, keyTypeName, documentTypeName);
		EmitDerivedForeignKeyFactories(sb, derivedForeignKeyFactories, keyTypeName, documentTypeName);


		// Generate AddGlobalIndexes method if there are any global last update index properties
		if (globalLastUpdateIndexProperties.Any()) {
			sb.AppendLine();
			sb.AppendLine("        /// <summary>");
			sb.AppendLine("        /// Registers global last update indexes for this cache.");
			sb.AppendLine("        /// Called by DataCacheRegistry after construction.");
			sb.AppendLine("        /// </summary>");

			// Build method parameters
			var globalIndexParams =
				new List<(string ParamDeclaration, string IndexTypeName, string GroupKeyPropertyName, string?
					TimestampPropertyName, IPropertySymbol? TimestampProperty)>();

			foreach (var globalIndex in globalLastUpdateIndexProperties) {
				var indexType = globalIndex!.IndexType!;
				var indexTypeName = indexType.Name;
				var indexTypeFullName = indexType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
				var groupKeyPropertyName = globalIndex.Property.Name;
				var timestampPropertyName = globalIndex.TimestampPropertyName;

				IPropertySymbol? timestampProperty = null;
				if (timestampPropertyName != null)
					timestampProperty = classSymbol.GetMembers()
						.OfType<IPropertySymbol>()
						.FirstOrDefault(p => p.Name == timestampPropertyName);

				var paramName = indexTypeName.Substring(0, 1).ToLower() + indexTypeName.Substring(1);
				globalIndexParams.Add(($"{indexTypeName} {paramName}", indexTypeName, groupKeyPropertyName,
					timestampPropertyName, timestampProperty));
			}

			// Deduplicate parameters (same index type may be used multiple times)
			var uniqueParams = globalIndexParams
				.GroupBy(p => p.IndexTypeName)
				.Select(g => g.First())
				.ToList();

			var paramDeclarations = string.Join(", ", uniqueParams.Select(p => p.ParamDeclaration));
			sb.AppendLine($"        public void AddGlobalIndexes({paramDeclarations})");
			sb.AppendLine("        {");

			// Reuse the single selection computed for the field declaration above, so the assigned index can
			// never drift from the field's declared type.
			if (globalIndexOnKeyForField != null) {
				var indexTypeName = globalIndexOnKeyForField.IndexType!.Name;
				var paramName = indexTypeName.Substring(0, 1).ToLower() + indexTypeName.Substring(1);
				sb.AppendLine($"            _keyGlobalIndex = {paramName};");
			}

			// Register each global index
			foreach (var globalIndex in globalLastUpdateIndexProperties) {
				var indexType = globalIndex!.IndexType!;
				var indexTypeName = indexType.Name;
				var paramName = indexTypeName.Substring(0, 1).ToLower() + indexTypeName.Substring(1);
				var groupKeyPropertyName = globalIndex.Property.Name;
				var timestampPropertyName = globalIndex.TimestampPropertyName;

				// Filtered form supplies the filter struct as an explicit second type argument; the group-key
				// type must then also be explicit, since TFilter cannot be inferred from the lambda arguments.
				var typeArgs = "";
				if (globalIndex.FilterType != null) {
					var groupKeyTypeName = globalIndex.Property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
					var filterTypeName = globalIndex.FilterType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
					typeArgs = $"<{groupKeyTypeName}, {filterTypeName}>";
				}

				if (timestampPropertyName != null) {
					var timestampProperty = classSymbol.GetMembers()
						.OfType<IPropertySymbol>()
						.FirstOrDefault(p => p.Name == timestampPropertyName);

					if (timestampProperty != null) {
						var timestampTypeName = timestampProperty.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
						string timestampSelector;

						if (timestampTypeName == "long" || timestampTypeName == "System.Int64" || timestampTypeName == "global::System.Int64")
							timestampSelector = $"static (key, doc) => doc.{timestampPropertyName}";
						else if (timestampTypeName == "System.DateTimeOffset" || timestampTypeName == "DateTimeOffset" || timestampTypeName == "global::System.DateTimeOffset")
							timestampSelector = $"static (key, doc) => doc.{timestampPropertyName}.ToUnixTimeMilliseconds()";
						else if (timestampTypeName == "System.DateTime" || timestampTypeName == "DateTime" || timestampTypeName == "global::System.DateTime")
							timestampSelector =
								$"static (key, doc) => new global::System.DateTimeOffset(doc.{timestampPropertyName}).ToUnixTimeMilliseconds()";
						else
							timestampSelector = $"static (key, doc) => (long)doc.{timestampPropertyName}";

						sb.AppendLine(
							$"            Cache.CacheLastUpdatedIndex{typeArgs}({paramName}.Index, static (key, doc) => doc.{groupKeyPropertyName}, {timestampSelector});");
					}
				}
				else {
					sb.AppendLine(
						$"            Cache.CacheLastUpdatedIndex{typeArgs}({paramName}.Index, static (key, doc) => doc.{groupKeyPropertyName});");
				}
			}

			sb.AppendLine("        }");
		}

		// Generate AddJoinedCaches method if there are any cache dependencies
		if (allRequiredCaches.Any()) {
			sb.AppendLine();
			sb.AppendLine("        /// <summary>");
			sb.AppendLine("        /// Adds the joined cache references needed for join operations.");
			sb.AppendLine("        /// </summary>");

			// Build method parameters for all required caches (forward and reverse)
			var methodParams = new List<(string ParamDeclaration, string FieldName, string ParamName)>();

			// Add forward references (foreign keys). Use the precomputed ReferencedType so virtual
			// FKs (hoisted from dual-form declarations on other entities) resolve to the anchor
			// entity, not the dual attribute's T (which points at the FK owner).
			foreach (var fk in foreignKeyProperties) {
				var referencedNamedType = fk.ReferencedType;
				if (referencedNamedType is null) continue;

				var referencedCacheAttr = referencedNamedType.GetAttributes()
					.FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Prague.Core.DataCacheAttribute");
				if (referencedCacheAttr is null) continue;

				var referencedCacheClassName = GetCacheClassNameFromAttribute(referencedCacheAttr) ??
				                               $"{referencedNamedType.Name}Cache";
				var referencedNamespaceName = referencedNamedType.ContainingNamespace.ToDisplayString();
				var fullReferencedCacheClassName = $"{referencedNamespaceName}.{referencedCacheClassName}";
				var paramName = $"{referencedNamedType.Name.ToLower()}Cache";
				var fieldName = $"_{referencedNamedType.Name.ToLower()}Cache";

				if (!methodParams.Any(p => p.FieldName == fieldName))
					methodParams.Add(($"{fullReferencedCacheClassName} {paramName}", fieldName, paramName));
			}

			// Add reverse references (caches that reference this entity) — DIRECT-form FKs.
			foreach (var (otherNs, otherCacheName, otherFullName, otherClassSymbol) in allCacheInfo) {
				if (SymbolEqualityComparer.Default.Equals(otherClassSymbol, classSymbol))
					continue;

				var otherForeignKeys = otherClassSymbol.GetMembers()
					.OfType<IPropertySymbol>()
					.Select(p => new {
						Property = p,
						// Reverse direction: only direct-form 1-T FKs participate. Selector-form
						// FKs (DataCacheForeignKey<T, TSelector>) have no reverse selector and are
						// skipped on the target side.
						ForeignKeyAttribute = p.GetAttributes()
							.FirstOrDefault(a => a.AttributeClass is not null
								&& a.AttributeClass.OriginalDefinition.ToDisplayString() == AttributeNames.DataCacheForeignKey
								&& a.ConstructorArguments.Length == 1)
					})
					.Where(x => x.ForeignKeyAttribute != null &&
					            !IsMismatchedForeignKey(x.Property, x.ForeignKeyAttribute.AttributeClass!.TypeArguments.FirstOrDefault() as INamedTypeSymbol, null))
					.ToList();

				foreach (var fk in otherForeignKeys) {
					var fkAttr = fk.ForeignKeyAttribute!;
					if (fkAttr.AttributeClass is INamedTypeSymbol namedAttr && namedAttr.TypeArguments.Length > 0) {
						var referencedType = namedAttr.TypeArguments[0];
						if (referencedType is INamedTypeSymbol referencedNamedType &&
						    SymbolEqualityComparer.Default.Equals(referencedNamedType, classSymbol)) {
							var paramName = $"{otherClassSymbol.Name.ToLower()}Cache";
							var fieldName = $"_{otherClassSymbol.Name.ToLower()}Cache";

							if (!methodParams.Any(p => p.FieldName == fieldName))
								methodParams.Add(($"{otherFullName} {paramName}", fieldName, paramName));
						}
					}
				}
			}

			// Add dual-form-derived joinable references — for each dual-form attr on classSymbol
			// pointing to X, AddJoinedCaches needs an xCache parameter.
			foreach (var anchorProp in classSymbol.GetMembers().OfType<IPropertySymbol>()) {
				foreach (var attr in anchorProp.GetAttributes()) {
					if (attr.AttributeClass is null) continue;
					if (attr.AttributeClass.OriginalDefinition.ToDisplayString() != AttributeNames.DataCacheForeignKey)
						continue;
					if (attr.ConstructorArguments.Length != 2) continue;
					var xType = attr.AttributeClass.TypeArguments.FirstOrDefault() as INamedTypeSymbol;
					if (xType is null || SymbolEqualityComparer.Default.Equals(xType, classSymbol)) continue;
					var xInfo = allCacheInfo.FirstOrDefault(i => SymbolEqualityComparer.Default.Equals(i.ClassSymbol, xType));
					if (xInfo.ClassSymbol is null) continue;
					var paramName = $"{xType.Name.ToLower()}Cache";
					var fieldName = $"_{xType.Name.ToLower()}Cache";
					if (!methodParams.Any(p => p.FieldName == fieldName)) {
						var xFullName = $"global::{xInfo.Namespace}.{xInfo.CacheClassName}";
						methodParams.Add(($"{xFullName} {paramName}", fieldName, paramName));
					}
				}
			}

			sb.AppendLine(
				$"        public void AddJoinedCaches({string.Join(", ", methodParams.Select(p => p.ParamDeclaration))})");
			sb.AppendLine("        {");

			// Assign each parameter to the corresponding field
			foreach (var (_, fieldName, paramName) in methodParams) sb.AppendLine($"            {fieldName} = {paramName};");

			sb.AppendLine("        }");
		}

		// Add TopicNameTemplate constant and TopicTemplate property
		sb.AppendLine();
		sb.AppendLine($"        public const string TopicNameTemplate = \"{topicName}\";");
		sb.AppendLine("        public string TopicTemplate => TopicNameTemplate;");

		// Add IsKeyParsable property - check if TKey implements IParsable<TKey>
		ITypeSymbol? keyType = null;
		if (keyProperty != null) {
			keyType = keyProperty.Type;
		}
		else {
			var dataCacheItemInterface = classSymbol.AllInterfaces
				.FirstOrDefault(i =>
					i.OriginalDefinition.ToDisplayString() == "Prague.Core.IDataCacheItem<TKey, TValue>");
			if (dataCacheItemInterface != null && dataCacheItemInterface.TypeArguments.Length >= 2)
				keyType = dataCacheItemInterface.TypeArguments[0];
		}

		var isParsable = keyType?.AllInterfaces.Any(i =>
			i.IsGenericType &&
			i.ConstructedFrom.ToDisplayString() == "System.IParsable<T>" &&
			i.TypeArguments.Length > 0 &&
			SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], keyType)) ?? false;
		sb.AppendLine($"        public static bool IsKeyParsable => {isParsable.ToString().ToLowerInvariant()};");

		// Add QueryParser property - instance property that gets initialized in constructor
		sb.AppendLine();
		sb.AppendLine($"        public Prague.Core.IQueryParser<{documentTypeName}> QueryParser {{ get; }}");

		// Add interface implementation methods using shared helper
		var interfaceCtx = new CacheGenerationContext {
			DocumentTypeName = documentTypeName,
			KeyTypeName = keyTypeName,
			KeyPropertyName = keyPropertyName,
			IsReadOnly = FindAttribute(classSymbol, AttributeNames.PragueReadOnly) != null
		};
		GenerateCacheInterfaceMethods(sb, interfaceCtx);

		// Define the new builder type for this cache
		var newBuilderType = $"CacheQueryBuilderNew<Prague.Core.TypeSystem.ExecutableQuery<{cacheClassName}>, NoResolver<{keyTypeName}, {documentTypeName}>, {keyTypeName}, {documentTypeName}>";

		// Generate Query() method using shared helper
		GenerateQueryMethods(sb, keyTypeName, documentTypeName, cacheClassName, newBuilderType);

		// Compute variables needed by CoreQueryBuilder and extension class generation
		var hasKeyProperty = indexedProperties.Any(ip => ip.Property.Name == "Key")
		                     || GetDerivedMembers(classSymbol, keyPropertyName, Array.Empty<string>()).Any(static m => m.Property.Name == "Key"); // whose WithKey is its own
		var keyPropertyAlreadyIndexed =
			keyPropertyName != null && (indexedProperties.Any(ip => ip.Property.Name == keyPropertyName) ||
			                            foreignKeyIndexes.Any(fk => fk.Property.Name == keyPropertyName));
		var sortAttributes = classSymbol.GetAttributes()
			.Where(a => a.AttributeClass?.ToDisplayString() == "Prague.Core.DataCacheSortAttribute")
			.ToList();

		var joinableEntities =
			new List<(string OtherCacheName, string OtherClassName, string OtherKeyTypeName, string OtherTypeFullName, string
				OtherFieldName, string MethodName, string ForeignKeyPropertyName, string ForeignKeyIndexName, string IndexType
				)>();

		foreach (var (otherNs, otherCacheName, otherFullName, otherClassSymbol) in allCacheInfo) {
			// Skip self
			if (SymbolEqualityComparer.Default.Equals(otherClassSymbol, classSymbol))
				continue;

			// Find DIRECT-form foreign keys in other entity that reference THIS entity.
			// Dual-form declarations are surfaced separately below (they're placed on the anchor
			// entity's properties, not on the FK property — so they require a different scan).
			// Selector-form FKs (DataCacheForeignKey<T, TSelector>) have no reverse direction and
			// are skipped on the target side.
			var otherForeignKeys = otherClassSymbol.GetMembers()
				.OfType<IPropertySymbol>()
				.Select(p => new {
					Property = p,
					ForeignKeyAttribute = p.GetAttributes()
						.FirstOrDefault(a => a.AttributeClass is not null
							&& a.AttributeClass.OriginalDefinition.ToDisplayString() == AttributeNames.DataCacheForeignKey
							&& a.ConstructorArguments.Length == 1)
				})
				.Where(x => x.ForeignKeyAttribute != null &&
				            !IsMismatchedForeignKey(x.Property, x.ForeignKeyAttribute.AttributeClass!.TypeArguments.FirstOrDefault() as INamedTypeSymbol, null))
				.ToList();

			foreach (var fk in otherForeignKeys) {
				var fkAttr = fk.ForeignKeyAttribute!;
				if (fkAttr.AttributeClass is INamedTypeSymbol namedAttr && namedAttr.TypeArguments.Length > 0) {
					var referencedType = namedAttr.TypeArguments[0];

					// Check if this foreign key references the current entity (classSymbol)
					if (referencedType is INamedTypeSymbol referencedNamedType &&
					    SymbolEqualityComparer.Default.Equals(referencedNamedType, classSymbol)) {
						// Get the JoinType from the foreign key attribute
						var joinType = GetForeignKeyJoinType(fkAttr);
						var indexType = GetIndexTypeForForeignKey(joinType);

						// Collection FK (List<TKey> ManyToOne) on the OTHER entity → reverse M:N collection
						// join on THIS entity (element → owners). Tag the joinable entry "Collection" so the
						// reverse-emit loop routes to JoinManyCollection over the other cache's collection index.
						if (joinType == "ManyToOne" && IsCollectionType(fk.Property.Type, out _))
							indexType = "Collection";

						// Get the key type of the other entity (the one with the foreign key)
						var otherKeyProperty = otherClassSymbol.GetMembers()
							.OfType<IPropertySymbol>()
							.FirstOrDefault(p => p.GetAttributes()
								.Any(a => a.AttributeClass?.ToDisplayString() == "Prague.Core.DataCacheKeyAttribute"));

						string? otherKeyTypeName = null;
						if (otherKeyProperty != null) {
							otherKeyTypeName = otherKeyProperty.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
						}
						else {
							var dataCacheItemInterface = otherClassSymbol.AllInterfaces
								.FirstOrDefault(i =>
									i.OriginalDefinition.ToDisplayString() == "Prague.Core.IDataCacheItem<TKey, TValue>");

							if (dataCacheItemInterface != null && dataCacheItemInterface.TypeArguments.Length >= 2)
								otherKeyTypeName = dataCacheItemInterface.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
						}

						if (otherKeyTypeName != null) {
							var otherTypeFullName = otherClassSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
							var otherFieldName = $"_{otherClassSymbol.Name.ToLower()}Cache";
							var methodName = $"JoinWith{otherClassSymbol.Name}{ForeignKeyJoinSuffix(otherClassSymbol, fk.Property, classSymbol)}";
							var foreignKeyPropertyName = fk.Property.Name;
							var foreignKeyIndexName = $"{foreignKeyPropertyName}Index";

							joinableEntities.Add((otherCacheName, otherClassSymbol.Name, otherKeyTypeName, otherTypeFullName,
								otherFieldName, methodName, foreignKeyPropertyName, foreignKeyIndexName, indexType));
						}
					}
				}
			}
		}

		// Dual-form FK declarations on classSymbol's OWN properties surface other entities as
		// joinable (the FK lives on X.rightProperty; classSymbol is the anchor). Validation runs
		// when X is processed via ExtractVirtualForeignKeysOnEntity — here we just discover.
		foreach (var anchorProp in classSymbol.GetMembers().OfType<IPropertySymbol>()) {
			foreach (var attr in anchorProp.GetAttributes()) {
				if (attr.AttributeClass is null) continue;
				if (attr.AttributeClass.OriginalDefinition.ToDisplayString() != AttributeNames.DataCacheForeignKey)
					continue;
				if (attr.ConstructorArguments.Length != 2) continue; // direct form handled above

				var xType = attr.AttributeClass.TypeArguments.FirstOrDefault() as INamedTypeSymbol;
				if (xType is null) continue;
				if (SymbolEqualityComparer.Default.Equals(xType, classSymbol)) continue;

				var xInfo = allCacheInfo.FirstOrDefault(i => SymbolEqualityComparer.Default.Equals(i.ClassSymbol, xType));
				if (xInfo.ClassSymbol is null) continue;

				var rightPropName = attr.ConstructorArguments[1].Value as string;
				if (string.IsNullOrEmpty(rightPropName)) continue;
				var rightProp = xType.GetMembers(rightPropName!).OfType<IPropertySymbol>().FirstOrDefault();
				if (rightProp is null) continue; // CACHE043 emitted by ExtractVirtualForeignKeysOnEntity(xType)

				var directJoinType = InvertJoinType(GetForeignKeyJoinType(attr));
				var indexType = GetIndexTypeForForeignKey(directJoinType);

				var xKeyProp = xType.GetMembers()
					.OfType<IPropertySymbol>()
					.FirstOrDefault(p => p.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == AttributeNames.DataCacheKey));
				if (xKeyProp is null) continue;
				var xKeyTypeName = xKeyProp.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

				var xTypeFullName = xType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
				var xFieldName = $"_{xType.Name.ToLower()}Cache";
				var xMethodName = $"JoinWith{xType.Name}";
				var xForeignKeyIndexName = $"{rightPropName}Index";

				joinableEntities.Add((xInfo.CacheClassName, xType.Name, xKeyTypeName, xTypeFullName,
					xFieldName, xMethodName, rightPropName!, xForeignKeyIndexName, indexType));
			}
		}


		foreach (var sortAttr in sortAttributes) {
			var sortName = sortAttr.ConstructorArguments.FirstOrDefault().Value?.ToString();
			if (string.IsNullOrEmpty(sortName))
				continue;

			var sortProperties = ExtractSortProperties(sortAttr, classSymbol);
			if (sortProperties.Count == 0)
				continue;

			var comparerClassName = $"{sortName}ComparerImpl";

			sb.AppendLine();
			sb.AppendLine($"        // Comparer for {sortName}");
			sb.AppendLine(
				$"        public static readonly IComparer<{documentTypeName}> {sortName}Comparer = new {comparerClassName}();");
			sb.AppendLine();
			sb.AppendLine($"        private sealed class {comparerClassName} : IComparer<{documentTypeName}>");
			sb.AppendLine("        {");
			sb.AppendLine($"            public int Compare({documentTypeName}? x, {documentTypeName}? y)");
			sb.AppendLine("            {");
			sb.AppendLine("                if (x == null && y == null) return 0;");
			sb.AppendLine("                if (x == null) return -1;");
			sb.AppendLine("                if (y == null) return 1;");
			sb.AppendLine();

			for (var i = 0; i < sortProperties.Count; i++) {
				var (propName, direction) = sortProperties[i];
				var directionMultiplier = direction > 0 ? "1" : "-1";

				sb.AppendLine($"                // Compare by {propName} ({(direction > 0 ? "ascending" : "descending")})");
				// Strings compare ordinally: Comparer<string>.Default is culture-sensitive, so the order would vary
				// with the machine's culture and could call distinct strings equal, breaking a "total" sort.
				var compareExpression = IsStringProperty(classSymbol, propName)
					? $"string.CompareOrdinal(x.{propName}, y.{propName})"
					: $"Comparer<{GetPropertyType(classSymbol, propName)}>.Default.Compare(x.{propName}, y.{propName})";
				sb.AppendLine($"                var cmp{i} = {compareExpression};");
				sb.AppendLine($"                if (cmp{i} != 0) return cmp{i} * {directionMultiplier};");
				sb.AppendLine();
			}

			sb.AppendLine("                return 0;");
			sb.AppendLine("            }");
			sb.AppendLine("        }");
		}

		// Generate static Register method for ICacheRegisterable
		sb.AppendLine();
		sb.AppendLine("        /// <summary>");
		sb.AppendLine("        /// Creates and registers this cache with the build context.");
		sb.AppendLine("        /// Also registers and wires up any dependent caches.");
		sb.AppendLine("        /// </summary>");
		sb.AppendLine("        static void Prague.Core.ICacheRegisterable<" + cacheClassName + ">.Register(Prague.Core.DataCacheRegistryBuildContext context)");
		sb.AppendLine("        {");

		// Check if already registered first
		sb.AppendLine($"            if (context.IsRegistered<{cacheClassName}>()) return;");
		sb.AppendLine();

		// Register all forward dependency caches (caches this one references via foreign keys). A
		// self-referencing FK is not a dependency: registering it would re-enter this Register before
		// AddCache below, forever. The wiring after AddCache finds this cache like any other.
		foreach (var fkRaw in foreignKeyPropertiesRaw) {
			var referencedType = fkRaw.ReferencedType;
			if (referencedType == null) continue;
			if (SymbolEqualityComparer.Default.Equals(referencedType, classSymbol)) continue;

			var cacheInfo = GetReferencedCacheInfo(referencedType);
			if (cacheInfo != null) {
				sb.AppendLine($"            context.RegisterDependency<{cacheInfo.Value.FullCacheClassName}>();");
			}
		}

		// Create and add this cache first (before reverse dependencies to prevent circular registration)
		sb.AppendLine($"            var cache = new {cacheClassName}(context.CollectStatistics);");
		sb.AppendLine($"            var cacheInfo = new Prague.Core.CacheInfo(");
		sb.AppendLine($"                \"{cacheClassName}\",");
		sb.AppendLine($"                typeof({cacheClassName}),");
		sb.AppendLine("                cache.QueryParser.QueryableFields,");
		sb.AppendLine("                q => cache.QueryParser.StringQueryPooled(q),");
		if (keyPropertyName != null)
			sb.AppendLine($"                item => (({documentTypeName})item).{keyPropertyName});");
		else
			sb.AppendLine($"                item => (({documentTypeName})item).GetKey());");
		sb.AppendLine($"            context.AddCache<{cacheClassName}, {keyTypeName}, {documentTypeName}>(cache, cacheInfo);");

		// Register all reverse dependency caches (caches that reference this entity via foreign keys)
		foreach (var (otherNs, otherCacheName, otherFullName, otherClassSymbol) in allCacheInfo) {
			if (SymbolEqualityComparer.Default.Equals(otherClassSymbol, classSymbol))
				continue;

			// Reverse direction: skip selector-form FKs.
			var otherForeignKeys = ExtractForeignKeyProperties(otherClassSymbol);

			foreach (var fk in otherForeignKeys) {
				if (fk.SelectorType != null) continue;
				if (fk.ReferencedType != null && SymbolEqualityComparer.Default.Equals(fk.ReferencedType, classSymbol)) {
					sb.AppendLine($"            context.RegisterDependency<global::{otherNs}.{otherCacheName}>();");
				}
			}
		}

		// Register dual-form-derived dependencies (entities X joinable via classSymbol's own dual-form attrs).
		foreach (var anchorProp in classSymbol.GetMembers().OfType<IPropertySymbol>()) {
			foreach (var attr in anchorProp.GetAttributes()) {
				if (attr.AttributeClass is null) continue;
				if (attr.AttributeClass.OriginalDefinition.ToDisplayString() != AttributeNames.DataCacheForeignKey)
					continue;
				if (attr.ConstructorArguments.Length != 2) continue;
				var xType = attr.AttributeClass.TypeArguments.FirstOrDefault() as INamedTypeSymbol;
				if (xType is null || SymbolEqualityComparer.Default.Equals(xType, classSymbol)) continue;
				var xInfo = allCacheInfo.FirstOrDefault(i => SymbolEqualityComparer.Default.Equals(i.ClassSymbol, xType));
				if (xInfo.ClassSymbol is null) continue;
				sb.AppendLine($"            context.RegisterDependency<global::{xInfo.Namespace}.{xInfo.CacheClassName}>();");
			}
		}

		// Wire up joined caches if this cache has AddJoinedCaches method
		if (allRequiredCaches.Any()) {
			sb.AppendLine();
			sb.AppendLine("            // Wire up joined caches");

			// Collect all cache parameters needed for AddJoinedCaches
			var joinParams = new List<(string FullCacheClassName, string VarName)>();

			// Forward references (foreign keys)
			foreach (var fkRaw in foreignKeyPropertiesRaw) {
				var referencedType = fkRaw.ReferencedType;
				if (referencedType == null) continue;

				var cacheInfo = GetReferencedCacheInfo(referencedType);
				if (cacheInfo != null) {
					var varName = $"{referencedType.Name.ToLower()}Cache";
					if (!joinParams.Any(p => p.VarName == varName))
						joinParams.Add((cacheInfo.Value.FullCacheClassName!, varName));
				}
			}

			// Reverse references (caches that reference this entity) — direct form.
			foreach (var (otherNs, otherCacheName, otherFullName, otherClassSymbol) in allCacheInfo) {
				if (SymbolEqualityComparer.Default.Equals(otherClassSymbol, classSymbol))
					continue;

				// Skip selector-form FKs (no reverse direction).
				var otherForeignKeys = ExtractForeignKeyProperties(otherClassSymbol);

				foreach (var fk in otherForeignKeys) {
					if (fk.SelectorType != null) continue;
					if (fk.ReferencedType != null && SymbolEqualityComparer.Default.Equals(fk.ReferencedType, classSymbol)) {
						var varName = $"{otherClassSymbol.Name.ToLower()}Cache";
						var fullName = $"global::{otherNs}.{otherCacheName}";
						if (!joinParams.Any(p => p.VarName == varName))
							joinParams.Add((fullName, varName));
					}
				}
			}

			// Dual-form-derived joinable references — entities X reachable via dual-form attrs on classSymbol.
			foreach (var anchorProp in classSymbol.GetMembers().OfType<IPropertySymbol>()) {
				foreach (var attr in anchorProp.GetAttributes()) {
					if (attr.AttributeClass is null) continue;
					if (attr.AttributeClass.OriginalDefinition.ToDisplayString() != AttributeNames.DataCacheForeignKey)
						continue;
					if (attr.ConstructorArguments.Length != 2) continue;
					var xType = attr.AttributeClass.TypeArguments.FirstOrDefault() as INamedTypeSymbol;
					if (xType is null || SymbolEqualityComparer.Default.Equals(xType, classSymbol)) continue;
					var xInfo = allCacheInfo.FirstOrDefault(i => SymbolEqualityComparer.Default.Equals(i.ClassSymbol, xType));
					if (xInfo.ClassSymbol is null) continue;
					var varName = $"{xType.Name.ToLower()}Cache";
					if (!joinParams.Any(p => p.VarName == varName)) {
						var fullName = $"global::{xInfo.Namespace}.{xInfo.CacheClassName}";
						joinParams.Add((fullName, varName));
					}
				}
			}

			// Get each joined cache and call AddJoinedCaches
			foreach (var (fullCacheClassName, varName) in joinParams) {
				sb.AppendLine($"            context.TryGetCache<{fullCacheClassName}>(out var {varName});");
			}
			var paramNames = string.Join(", ", joinParams.Select(p => p.VarName + "!"));
			sb.AppendLine($"            cache.AddJoinedCaches({paramNames});");
		}

		// Wire up global indexes if this cache has AddGlobalIndexes method
		if (globalLastUpdateIndexProperties.Any()) {
			sb.AppendLine();
			sb.AppendLine("            // Wire up global indexes");

			var uniqueIndexTypes = globalLastUpdateIndexProperties
				.Select(g => g!.IndexType!)
				.GroupBy(t => t.ToDisplayString())
				.Select(g => g.First())
				.ToList();

			foreach (var indexType in uniqueIndexTypes) {
				var indexTypeName = indexType.Name;
				var indexFullName = indexType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
				var varName = indexTypeName.Substring(0, 1).ToLower() + indexTypeName.Substring(1);
				sb.AppendLine($"            if (!context.TryGetGlobalIndex<{indexFullName}>(out var {varName}))");
				sb.AppendLine("            {");
				sb.AppendLine($"                {varName} = new {indexFullName}();");
				sb.AppendLine($"                context.AddGlobalIndex({varName});");
				sb.AppendLine("            }");
			}

			var indexParams = string.Join(", ", uniqueIndexTypes.Select(t => {
				var name = t.Name;
				return name.Substring(0, 1).ToLower() + name.Substring(1);
			}));
			sb.AppendLine($"            cache.AddGlobalIndexes({indexParams}!);");
		}

		sb.AppendLine("        }");

		sb.AppendLine("    }");

		// Generate With{Prop}/Where/WithKey/UpdatedAfter/JoinWith extension methods on CacheQueryBuilderCombined
		GenerateCombinedBuilderExtensions(sb, cacheClassName,
			indexedPropertiesRaw, foreignKeyIndexes, hasValueIndexProperties, hasNotValueIndexProperties, valueIndexProperties, noValueIndexProperties,
			joinableEntities, foreignKeyPropertiesRaw, allCacheInfo,
			hasKeyProperty, keyPropertyName, keyPropertyAlreadyIndexed,
			globalIndexOnKeyForField != null,
			keyProperty?.Type.IsValueType ?? true,
			keyTypeName, documentTypeName, SupportsOverloadResolutionPriority(compilation), maxJoinLevels: maxJoinLevels);

		EmitDerivedPreparedExtensions(sb, derivedMembers, cacheClassName, keyTypeName, documentTypeName,
			SupportsOverloadResolutionPriority(compilation));

		// Generate QueryParser class
		GenerateQueryParserClass(sb, cacheClassName, classSymbol, documentTypeName, keyTypeName);

		sb.AppendLine("}");

		return sb.ToString();
	}

	/// <summary>
	///   Generates a cache class for an external type using [DataCache&lt;T&gt;] attribute.
	///   The cache class is a partial class extension of the user-defined class.
	/// </summary>
	private static string? GenerateExternalCacheClass(
		INamedTypeSymbol cacheClassSymbol,
		INamedTypeSymbol itemTypeSymbol,
		AttributeData dataCacheAttribute,
		Compilation compilation,
		SourceProductionContext context,
		List<(string Namespace, string CacheClassName, string FullCacheClassName, INamedTypeSymbol ClassSymbol)>
			allCacheInfo) {
		var cacheClassName = cacheClassSymbol.Name;
		var cacheNamespaceName = cacheClassSymbol.ContainingNamespace.ToDisplayString();
		var documentTypeName = itemTypeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
		var documentClassName = itemTypeSymbol.Name;

		// Check if cache class is nested inside another class
		if (cacheClassSymbol.ContainingType != null) {
			context.ReportDiagnostic(Diagnostic.Create(
				new DiagnosticDescriptor(
					"CACHE010",
					"Nested external cache class not supported",
					"Class '{0}' with [DataCache<{1}>] is nested inside another class. Cache classes must be declared at the namespace level.",
					"CacheGenerator",
					DiagnosticSeverity.Error,
					true),
				cacheClassSymbol.Locations.FirstOrDefault(),
				cacheClassName, documentClassName));
			return null;
		}

		// Check if cache class is partial
		var isPartial = cacheClassSymbol.DeclaringSyntaxReferences
			.Select(r => r.GetSyntax())
			.OfType<ClassDeclarationSyntax>()
			.Any(c => c.Modifiers.Any(m => m.Text == "partial"));

		if (!isPartial) {
			context.ReportDiagnostic(Diagnostic.Create(
				new DiagnosticDescriptor(
					"CACHE011",
					"External cache class must be partial",
					"Class '{0}' with [DataCache<{1}>] must be declared as partial.",
					"CacheGenerator",
					DiagnosticSeverity.Error,
					true),
				cacheClassSymbol.Locations.FirstOrDefault(),
				cacheClassName, documentClassName));
			return null;
		}

		// Check if the item type already has [DataCache] attribute
		var itemDataCacheAttribute = FindAttribute(itemTypeSymbol, AttributeNames.DataCache);

		// Get key property from item type using helper
		var (itemKeyProperty, _, itemKeyPropertyName) = ExtractKeyInfo(itemTypeSymbol);

		// Get topic from item type using helper
		var itemTopicName = FindAttribute(itemTypeSymbol, AttributeNames.DataCacheTopic) != null
			? ExtractTopicName(itemTypeSymbol, $"Cache.{documentClassName}")
			: null;

		// Get the key property name from the DataCache<T> attribute
		string? keyPropertyName = null;

		// Check constructor argument first
		if (dataCacheAttribute.ConstructorArguments.Length > 0) {
			var arg = dataCacheAttribute.ConstructorArguments[0];
			if (arg.Value is string keyProp && !string.IsNullOrEmpty(keyProp))
				keyPropertyName = keyProp;
		}

		// Check named argument
		if (string.IsNullOrEmpty(keyPropertyName)) {
			var keyPropArg = dataCacheAttribute.NamedArguments
				.FirstOrDefault(kvp => kvp.Key == "KeyProperty");
			if (keyPropArg.Value.Value is string keyProp && !string.IsNullOrEmpty(keyProp))
				keyPropertyName = keyProp;
		}

		// Validate key property conflicts: if both are specified and different, it's an error
		if (!string.IsNullOrEmpty(keyPropertyName) && !string.IsNullOrEmpty(itemKeyPropertyName) &&
		    keyPropertyName != itemKeyPropertyName) {
			context.ReportDiagnostic(Diagnostic.Create(
				new DiagnosticDescriptor(
					"CACHE019",
					"Key property conflict",
					"[DataCache<{0}>] specifies KeyProperty='{1}' but type '{0}' has [DataCacheKey] on property '{2}'. Remove the KeyProperty from [DataCache<{0}>] to use the item type's key.",
					"CacheGenerator",
					DiagnosticSeverity.Error,
					true),
				cacheClassSymbol.Locations.FirstOrDefault(),
				documentClassName, keyPropertyName, itemKeyPropertyName));
			return null;
		}

		// Use item's key property if not specified on DataCache<T>
		if (string.IsNullOrEmpty(keyPropertyName) && !string.IsNullOrEmpty(itemKeyPropertyName))
			keyPropertyName = itemKeyPropertyName;

		// Validate key property exists on the item type
		IPropertySymbol? keyProperty = null;
		if (!string.IsNullOrEmpty(keyPropertyName)) {
			keyProperty = itemTypeSymbol.GetMembers(keyPropertyName!)
				.OfType<IPropertySymbol>()
				.FirstOrDefault(p => p.DeclaredAccessibility == Accessibility.Public && p.GetMethod != null);

			if (keyProperty == null) {
				context.ReportDiagnostic(Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE012",
						"Key property not found",
						"Property '{0}' specified as KeyProperty in [DataCache<{1}>] does not exist or is not a public readable property on type '{1}'.",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					cacheClassSymbol.Locations.FirstOrDefault(),
					keyPropertyName, documentClassName));
				return null;
			}
		}

		// If no key property specified, try to find one from IDataCacheItem interface
		string keyTypeName;
		if (keyProperty != null) {
			keyTypeName = keyProperty.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
		}
		else {
			var dataCacheItemInterface = itemTypeSymbol.AllInterfaces
				.FirstOrDefault(i => i.OriginalDefinition.ToDisplayString() == AttributeNames.DataCacheItem);

			if (dataCacheItemInterface != null && dataCacheItemInterface.TypeArguments.Length >= 2) {
				keyTypeName = dataCacheItemInterface.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
			}
			else {
				context.ReportDiagnostic(Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE013",
						"Key property required",
						"[DataCache<{0}>] requires a KeyProperty to be specified, or the type '{0}' must have [DataCacheKey] on a property, or implement IDataCacheItem<TKey, TValue>.",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					cacheClassSymbol.Locations.FirstOrDefault(),
					documentClassName));
				return null;
			}
		}

		// Get class-level DataCacheIndex attributes
		var classIndexAttributes = FindAttributes(cacheClassSymbol, AttributeNames.DataCacheIndex).ToList();

		// Validate and collect index information
		var indexedProperties = new List<(IPropertySymbol Property, string IndexType, string? IndexName, bool IsSymmetric, int InitialCapacity)>();

		foreach (var indexAttr in classIndexAttributes) {
			string? propName = null;
			string? indexName = null;
			var indexType = "Many";
			var isSymmetric = false;

			// Parse constructor arguments type-keyed rather than by position, so every
			// overload is covered — the class-level (propertyName[, indexName], indexType
			// [, initialCapacity]) spellings as well as the property-level
			// (indexType[, initialCapacity]) / (initialCapacity) ones combined with a
			// PropertyName named argument. The first string is the property name, a second
			// string is the index name, the enum-typed argument is the index type; the
			// trailing plain-Int32 capacity hint is read type-based via
			// GetIndexInitialCapacity.
			foreach (var ctorArg in indexAttr.ConstructorArguments) {
				if (ctorArg.Value is string s) {
					if (propName is null)
						propName = s;
					else
						indexName = s;
				}
				else if (ctorArg.Type?.TypeKind == TypeKind.Enum && ctorArg.Value is int indexTypeValue) {
					indexType = indexTypeValue switch {
						0 => "Many",
						1 => "Unique",
						2 => "Range",
						_ => "Many"
					};
				}
			}

			// Also check named arguments
			foreach (var namedArg in indexAttr.NamedArguments)
				if (namedArg.Key == "PropertyName" && namedArg.Value.Value is string pn)
					propName = pn;
				else if (namedArg.Key == "IndexName" && namedArg.Value.Value is string iname)
					indexName = iname;
				else if (namedArg.Key == "IndexType" && namedArg.Value.Value is int it)
					indexType = it switch { 0 => "Many", 1 => "Unique", 2 => "Range", _ => "Many" };
				else if (namedArg.Key == "Symmetric" && namedArg.Value.Value is bool sym)
					isSymmetric = sym;

			var initialBucketCapacity = GetIndexInitialCapacity(indexAttr);

			// InitialCapacity sizes the per-key value collections of a Many index; on any
			// other index type it would be silently ignored — reject it instead.
			if (indexType != "Many" && initialBucketCapacity >= 0)
				context.ReportDiagnostic(Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE051",
						"InitialCapacity is only applicable to Many indexes",
						"Property '{0}' specifies InitialCapacity on a DataCacheIndexType.{1} index. The capacity hint sizes the per-key value collections of a Many index and has no effect on other index types; remove it or use DataCacheIndexType.Many.",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					cacheClassSymbol.Locations.FirstOrDefault(),
					propName ?? "?", indexType));

			if (string.IsNullOrEmpty(propName)) {
				context.ReportDiagnostic(Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE014",
						"Index property name required",
						"[DataCacheIndex] on class '{0}' requires a property name. Use [DataCacheIndex(nameof(Property), indexType)].",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					cacheClassSymbol.Locations.FirstOrDefault(),
					cacheClassName));
				continue;
			}

			// Validate property exists on item type
			var indexProp = itemTypeSymbol.GetMembers(propName!)
				.OfType<IPropertySymbol>()
				.FirstOrDefault(p => p.DeclaredAccessibility == Accessibility.Public && p.GetMethod != null);

			if (indexProp == null) {
				context.ReportDiagnostic(Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE015",
						"Index property not found",
						"Property '{0}' specified in [DataCacheIndex] on class '{1}' does not exist or is not a public readable property on type '{2}'.",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					cacheClassSymbol.Locations.FirstOrDefault(),
					propName, cacheClassName, documentClassName));
				continue;
			}

			// Check if the key property is indexed as Many (which is a logical error)
			if (keyPropertyName != null && propName == keyPropertyName && indexType == "Many")
				context.ReportDiagnostic(Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE022",
						"Key property cannot be indexed as Many",
						"Property '{0}' is the cache key and cannot be indexed with DataCacheIndexType.Many. Keys are unique by definition. Use DataCacheIndexType.Unique or DataCacheIndexType.Range instead.",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					cacheClassSymbol.Locations.FirstOrDefault(),
					propName));

			// Validate range index types
			if (indexType == "Range") {
				var propertyType = indexProp.Type;
				var isComparable = propertyType.AllInterfaces
					.Any(i => i.OriginalDefinition.ToDisplayString() == "System.IComparable<T>");

				if (!isComparable && !IsBuiltInComparable(propertyType))
					context.ReportDiagnostic(Diagnostic.Create(
						new DiagnosticDescriptor(
							"CACHE016",
							"Invalid Range index type",
							"Property '{0}' specified in [DataCacheIndex] with Range type must implement IComparable<T> or be a comparable type.",
							"CacheGenerator",
							DiagnosticSeverity.Error,
							true),
						cacheClassSymbol.Locations.FirstOrDefault(),
						propName));
			}

			indexedProperties.Add((indexProp, indexType, indexName, isSymmetric, initialBucketCapacity));
		}

		// Get class-level DataCacheIgnoreEquality attributes
		var ignoreEqualityProps = new HashSet<string>();
		var ignoreEqualityAttributes = cacheClassSymbol.GetAttributes()
			.Where(a => a.AttributeClass?.ToDisplayString() == "Prague.Core.DataCacheIgnoreEqualityAttribute")
			.ToList();

		foreach (var ignoreAttr in ignoreEqualityAttributes) {
			string? propName = null;

			// Check constructor argument
			if (ignoreAttr.ConstructorArguments.Length > 0) propName = ignoreAttr.ConstructorArguments[0].Value as string;

			// Check named argument
			if (string.IsNullOrEmpty(propName)) {
				var propNameArg = ignoreAttr.NamedArguments.FirstOrDefault(kvp => kvp.Key == "PropertyName");
				if (propNameArg.Value.Value is string pn)
					propName = pn;
			}

			if (string.IsNullOrEmpty(propName)) {
				context.ReportDiagnostic(Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE017",
						"Property name required for DataCacheIgnoreEquality",
						"[DataCacheIgnoreEquality] on class '{0}' requires a property name. Use [DataCacheIgnoreEquality(nameof(Property))].",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					cacheClassSymbol.Locations.FirstOrDefault(),
					cacheClassName));
				continue;
			}

			// Validate property exists on item type
			var prop = itemTypeSymbol.GetMembers(propName!)
				.OfType<IPropertySymbol>()
				.FirstOrDefault(p => p.DeclaredAccessibility == Accessibility.Public && p.GetMethod != null);

			if (prop == null) {
				context.ReportDiagnostic(Diagnostic.Create(
					new DiagnosticDescriptor(
						"CACHE018",
						"Property not found for DataCacheIgnoreEquality",
						"Property '{0}' specified in [DataCacheIgnoreEquality] on class '{1}' does not exist or is not a public readable property on type '{2}'.",
						"CacheGenerator",
						DiagnosticSeverity.Error,
						true),
					cacheClassSymbol.Locations.FirstOrDefault(),
					propName, cacheClassName, documentClassName));
				continue;
			}

			ignoreEqualityProps.Add(propName!);
		}

		// Get topic name from DataCacheTopic attribute on the cache class
		var topicAttribute = cacheClassSymbol.GetAttributes()
			.FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Prague.Core.DataCacheTopicAttribute");
		string? cacheClassTopicName = null;
		if (topicAttribute != null) {
			var constructorArg = topicAttribute.ConstructorArguments.FirstOrDefault().Value as string;
			cacheClassTopicName = constructorArg;
		}

		// Validate topic conflicts: if both cache class and item type specify topic and they differ, it's an error
		if (!string.IsNullOrEmpty(cacheClassTopicName) && !string.IsNullOrEmpty(itemTopicName) &&
		    cacheClassTopicName != itemTopicName) {
			context.ReportDiagnostic(Diagnostic.Create(
				new DiagnosticDescriptor(
					"CACHE020",
					"Topic conflict",
					"[DataCacheTopic(\"{0}\")] on cache class '{1}' conflicts with [DataCacheTopic(\"{2}\")] on type '{3}'. Remove [DataCacheTopic] from the cache class to use the item type's topic.",
					"CacheGenerator",
					DiagnosticSeverity.Error,
					true),
				cacheClassSymbol.Locations.FirstOrDefault(),
				cacheClassTopicName, cacheClassName, itemTopicName, documentClassName));
			return null;
		}

		// Determine final topic name: prefer item type's topic if item has [DataCache], otherwise use cache class's or default
		string topicName;
		if (itemDataCacheAttribute != null && !string.IsNullOrEmpty(itemTopicName))
			// Item type has [DataCache] - use its topic
			topicName = itemTopicName!;
		else if (!string.IsNullOrEmpty(cacheClassTopicName))
			// Use cache class's topic
			topicName = cacheClassTopicName!;
		else if (!string.IsNullOrEmpty(itemTopicName))
			// Item has topic even without [DataCache] - use it
			topicName = itemTopicName!;
		else
			// Default topic
			topicName = $"Cache.{documentClassName}";

		// Generate the partial class
		var sb = new StringBuilder();
		var queryParserClassNameExternal = $"{cacheClassName}QueryParser";

		sb.AppendLine("// <auto-generated/>");
		sb.AppendLine("// This file was generated by Prague.Codegen. DO NOT EDIT!");
		sb.AppendLine("#nullable enable");
		sb.AppendLine("#pragma warning disable CS1591, CS8601, CS8604, CS8625, CS8619");
		sb.AppendLine();
		sb.AppendLine($"namespace {cacheNamespaceName} {{");
		sb.AppendLine("    using Prague.Core;");
		sb.AppendLine("    using Prague.Core.Utils;");
		sb.AppendLine("    using System.Collections.Generic;");
		sb.AppendLine("    using System.Runtime.CompilerServices;");
		sb.AppendLine();
		sb.AppendLine(
			$"    public partial class {cacheClassName} : Prague.Core.IDataCache<{keyTypeName}, {documentTypeName}>, Prague.Core.IDataCache<{cacheClassName}, {keyTypeName}, {documentTypeName}>, Prague.Core.ICacheRegisterable<{cacheClassName}> {{");
		sb.AppendLine($"        public InMemoryDataCache<{keyTypeName}, {documentTypeName}> Cache {{ get; }}");
		sb.AppendLine("        private DataCacheStatistics _statistics;");
		sb.AppendLine("        public DataCacheStatistics Statistics => _statistics;");

		// Generate index fields
		foreach (var (prop, indexType, indexName, isSymmetric, _) in indexedProperties) {
			var fieldName = (indexName ?? prop.Name) + "Index";
			var propertyType = prop.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

			sb.AppendLine();
			if (indexType == "Unique" && isSymmetric)
				sb.AppendLine(
					$"        public readonly CacheSymmetricUniqueIndex<{keyTypeName}, {documentTypeName}, {propertyType}> {fieldName};");
			else if (indexType == "Unique")
				sb.AppendLine(
					$"        public readonly CacheUniqueIndex<{keyTypeName}, {documentTypeName}, {propertyType}> {fieldName};");
			else if (indexType == "Many" && isSymmetric)
				sb.AppendLine(
					$"        public readonly CacheSymmetricKeyValueListIndex<{keyTypeName}, {documentTypeName}, {propertyType}> {fieldName};");
			else if (indexType == "Many")
				sb.AppendLine(
					$"        public readonly CacheKeyValueListIndex<{keyTypeName}, {documentTypeName}, {propertyType}> {fieldName};");
			else if (indexType == "Range")
				sb.AppendLine(
					$"        public readonly CacheRangeIndex<{keyTypeName}, {documentTypeName}, {propertyType}> {fieldName};");
		}

		// Generate constructor
		sb.AppendLine();
		sb.AppendLine($"        public {cacheClassName}(DataCacheStatisticsCollector? statisticsCollector = null)");
		sb.AppendLine("        {");
		sb.AppendLine(
			$"            Cache = statisticsCollector != null ? new InMemoryDataCache<{keyTypeName}, {documentTypeName}>(statisticsCollector) : new InMemoryDataCache<{keyTypeName}, {documentTypeName}>();");
		sb.AppendLine("            _statistics = DataCacheStatistics.Create(Cache);");

		foreach (var (prop, indexType, indexName, isSymmetric, initialBucketCapacity) in indexedProperties) {
			var fieldName = (indexName ?? prop.Name) + "Index";

			if (indexType == "Unique" && isSymmetric) {
				sb.AppendLine($"            {fieldName} = Cache.AddSymmetricKeyValueIndex(static (key, doc) => doc.{prop.Name});");
				sb.AppendLine(
					$"            DataCacheStatisticsMarshall.AddIndex(_statistics, \"{fieldName}\", DataCacheIndexType.Unique, {fieldName});");
			}
			else if (indexType == "Unique") {
				sb.AppendLine($"            {fieldName} = Cache.AddKeyValueIndex(static (key, doc) => doc.{prop.Name});");
				sb.AppendLine(
					$"            DataCacheStatisticsMarshall.AddIndex(_statistics, \"{fieldName}\", DataCacheIndexType.Unique, {fieldName});");
			}
			else if (indexType == "Many" && isSymmetric) {
				var capacityArg = RenderInitialCapacityArgument(initialBucketCapacity);
				sb.AppendLine(
					$"            {fieldName} = Cache.CacheSymmetricKeyValueListIndex(static (key, doc) => doc.{prop.Name}{capacityArg});");
				sb.AppendLine(
					$"            DataCacheStatisticsMarshall.AddIndex(_statistics, \"{fieldName}\", DataCacheIndexType.Many, {fieldName});");
			}
			else if (indexType == "Many") {
				var capacityArg = RenderInitialCapacityArgument(initialBucketCapacity);
				sb.AppendLine(
					$"            {fieldName} = Cache.CacheKeyValueListIndex(static (key, doc) => doc.{prop.Name}{capacityArg});");
				sb.AppendLine(
					$"            DataCacheStatisticsMarshall.AddIndex(_statistics, \"{fieldName}\", DataCacheIndexType.Many, {fieldName});");
			}
			else if (indexType == "Range") {
				sb.AppendLine($"            {fieldName} = Cache.CacheRangeIndex(static (key, doc) => doc.{prop.Name});");
				sb.AppendLine(
					$"            DataCacheStatisticsMarshall.AddIndex(_statistics, \"{fieldName}\", DataCacheIndexType.Range, {fieldName});");
			}
		}

		// Initialize QueryParser at end of constructor for external cache
		sb.AppendLine($"            QueryParser = new {queryParserClassNameExternal}(this);");
		sb.AppendLine("        }");

		// Generate overload with boolean parameter
		sb.AppendLine();
		sb.AppendLine($"        public {cacheClassName}(bool collectStatistics)");
		sb.AppendLine("            : this(collectStatistics ? new DataCacheCountersStatisticsCollector() : null) { }");

		// Add TopicNameTemplate constant and TopicTemplate property
		sb.AppendLine();
		sb.AppendLine($"        public const string TopicNameTemplate = \"{topicName}\";");
		sb.AppendLine("        public string TopicTemplate => TopicNameTemplate;");

		// Add IsKeyParsable property - check if TKey implements IParsable<TKey>
		ITypeSymbol? keyTypeForExternal = null;
		if (keyProperty != null) {
			keyTypeForExternal = keyProperty.Type;
		}
		else {
			var dataCacheItemInterface = itemTypeSymbol.AllInterfaces
				.FirstOrDefault(i =>
					i.OriginalDefinition.ToDisplayString() == "Prague.Core.IDataCacheItem<TKey, TValue>");
			if (dataCacheItemInterface != null && dataCacheItemInterface.TypeArguments.Length >= 2)
				keyTypeForExternal = dataCacheItemInterface.TypeArguments[0];
		}

		var isParsableExternal = keyTypeForExternal?.AllInterfaces.Any(i =>
			i.IsGenericType &&
			i.ConstructedFrom.ToDisplayString() == "System.IParsable<T>" &&
			i.TypeArguments.Length > 0 &&
			SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], keyTypeForExternal)) ?? false;
		sb.AppendLine($"        public static bool IsKeyParsable => {isParsableExternal.ToString().ToLowerInvariant()};");

		// Add QueryParser property for external cache - instance property that gets initialized in constructor
		sb.AppendLine();
		sb.AppendLine($"        public Prague.Core.IQueryParser<{documentTypeName}> QueryParser {{ get; }}");

		// Add interface implementation methods using shared helper
		var interfaceCtx = new CacheGenerationContext {
			DocumentTypeName = documentTypeName,
			KeyTypeName = keyTypeName,
			KeyPropertyName = keyPropertyName,
			IsReadOnly = FindAttribute(cacheClassSymbol, AttributeNames.PragueReadOnly) != null
		};
		GenerateCacheInterfaceMethods(sb, interfaceCtx);

		// Define the new builder type for this external cache
		var newBuilderType = $"CacheQueryBuilderNew<Prague.Core.TypeSystem.ExecutableQuery<{cacheClassName}>, NoResolver<{keyTypeName}, {documentTypeName}>, {keyTypeName}, {documentTypeName}>";

		// Generate Query() and RawQuery() methods using shared helper
		GenerateQueryMethods(sb, keyTypeName, documentTypeName, cacheClassName, newBuilderType);

		// Compute variables needed for extension class generation
		var hasKeyPropertyExternal = indexedProperties.Any(ip => ip.Property.Name == "Key");
		var keyPropertyAlreadyIndexedExternal =
			keyPropertyName != null && indexedProperties.Any(ip => ip.Property.Name == keyPropertyName);

		// Generate static Register method for ICacheRegisterable using shared helper
		var externalCtx = new CacheGenerationContext {
			CacheClassName = cacheClassName,
			CacheNamespaceName = cacheNamespaceName,
			DocumentTypeName = documentTypeName,
			KeyTypeName = keyTypeName,
			KeyPropertyName = keyPropertyName,
			TopicName = topicName,
			IsKeyParsable = isParsableExternal,
			QueryParserClassName = queryParserClassNameExternal,
			IndexedProperties = indexedProperties.Select(ip => new IndexedPropertyInfo {
				Property = ip.Property,
				IndexType = ip.IndexType,
				IndexName = (ip.IndexName ?? ip.Property.Name) + "Index",
				CustomIndexName = ip.IndexName
			}).ToList(),
			ForeignKeyIndexes = new List<ForeignKeyIndexInfo>(),
			KeyPropertyAlreadyIndexed = keyPropertyAlreadyIndexedExternal,
			HasKeyProperty = hasKeyPropertyExternal
		};
		GenerateRegisterMethod(sb, externalCtx);

		sb.AppendLine("    }");

		// Generate query extension class (same as regular caches)
		var indexedPropertiesForExt = indexedProperties
			.Select(ip => (ip.Property, (AttributeData)null!, ip.IndexType, (ip.IndexName ?? ip.Property.Name) + "Index", ip.IndexName))
			.ToList();

		GenerateCombinedBuilderExtensions(sb, cacheClassName,
			indexedPropertiesForExt,
			new List<(IPropertySymbol, string, string, bool, INamedTypeSymbol?, bool)>(),
			new List<(IPropertySymbol, AttributeData, string)>(),
			new List<(IPropertySymbol, AttributeData, string)>(),
			new List<(IPropertySymbol, AttributeData, string, int, object?, string)>(),
			new List<(IPropertySymbol, AttributeData, string, int, object?, string)>(),
			new List<(string, string, string, string, string, string, string, string, string)>(),
			new List<(IPropertySymbol, AttributeData, INamedTypeSymbol?, string, INamedTypeSymbol?)>(),
			allCacheInfo,
			hasKeyPropertyExternal, keyPropertyName, keyPropertyAlreadyIndexedExternal,
			false,
			keyProperty?.Type.IsValueType ?? true,
			keyTypeName, documentTypeName, SupportsOverloadResolutionPriority(compilation));

		// Generate QueryParser class for external cache
		GenerateQueryParserClass(sb, cacheClassName, itemTypeSymbol, documentTypeName, keyTypeName);

		sb.AppendLine("}");

		return sb.ToString();
	}
}
