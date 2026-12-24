namespace Prague.Codegen;

using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

public partial class CacheGenerator {
	/// <summary>
	/// Whether the consumer's compilation can carry <c>[OverloadResolutionPriority]</c>: applying it in
	/// generated source needs C# 13 (CS9202 below that), and the attribute type ships with .NET 9. The
	/// collection With… overloads are only emitted when it can, because without the priority they would make
	/// every argument that also converts to a span ambiguous. The language version is compared by number:
	/// the Roslyn this generator compiles against predates the <c>CSharp13</c> member.
	/// </summary>
	private static bool SupportsOverloadResolutionPriority(Compilation compilation)
		=> compilation is Microsoft.CodeAnalysis.CSharp.CSharpCompilation csharp
		   && (int)csharp.LanguageVersion >= 1300
		   && compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.OverloadResolutionPriorityAttribute") is not null;

	/// <summary>
	/// Generates extension methods for CacheQueryBuilderCombined
	/// </summary>
	private static void GenerateCombinedBuilderExtensions(
		StringBuilder sb,
		string cacheClassName,
		List<(IPropertySymbol Property, AttributeData IndexAttribute, string IndexType, string IndexName, string? CustomIndexName)> indexedProperties,
		List<(IPropertySymbol Property, string IndexType, string IndexName, bool IsSymmetric, INamedTypeSymbol? SelectorType, bool FkOnPk)> foreignKeyIndexes,
		List<(IPropertySymbol Property, AttributeData Attribute, string IndexName)> hasValueIndexProperties,
		List<(IPropertySymbol Property, AttributeData Attribute, string IndexName)> hasNotValueIndexProperties,
		List<(IPropertySymbol Property, AttributeData Attribute, string IndexName, int Operation, object? Value, string ValueLiteral)> valueIndexProperties,
		List<(IPropertySymbol Property, AttributeData Attribute, string IndexName, int Operation, object? Value, string ValueLiteral)> noValueIndexProperties,
		List<(string OtherCacheName, string OtherClassName, string OtherKeyTypeName, string OtherTypeFullName, string OtherFieldName, string MethodName, string ForeignKeyPropertyName, string ForeignKeyIndexName, string IndexType)> joinableEntities,
		List<(IPropertySymbol Property, AttributeData ForeignKeyAttribute, INamedTypeSymbol? ReferencedType, string JoinType, INamedTypeSymbol? SelectorType)> foreignKeyPropertiesRaw,
		List<(string Namespace, string CacheClassName, string FullName, INamedTypeSymbol ClassSymbol)> allCacheInfo,
		bool hasKeyProperty,
		string? keyPropertyName,
		bool keyPropertyAlreadyIndexed,
		bool hasGlobalKeyIndex,
		bool isKeyValueType,
		string keyTypeName,
		string documentTypeName,
		bool collectionOverloads,
		string? extensionClassName = null,
		bool unwrapNullable = false,
		string? preparedExtensionClassName = null,
		bool derivedWindows = false,
		List<(IPropertySymbol Property, string IndexName)>? notEqualProperties = null,
		int maxJoinLevels = MaxJoinLevels)
	{
		var builderType = $"CacheQueryBuilderCombined<TDiscriminator, TExecutor, {keyTypeName}, {documentTypeName}, TResolverChain, TResult>";
		var builderReturn = builderType;
		var builderParam = $"this in {builderType} builder";
		var genericParams = "TDiscriminator, TExecutor, TResolverChain, TResult";
		var filterConstraints = $"where TDiscriminator : struct, Prague.Core.TypeSystem.IIndexNarrower, Prague.Core.TypeSystem.ICacheCarrier<{cacheClassName}>\n        where TExecutor : struct, ICandidatesExecutor<{keyTypeName}, {documentTypeName}>, ICandidatesFilterer<{keyTypeName}, {documentTypeName}>\n        where TResolverChain : struct, IResolvers";
		var getDisc = $"CacheQueryBuilderCombined<TDiscriminator, TExecutor, {keyTypeName}, {documentTypeName}, TResolverChain, TResult>.GetDiscriminator(ref Unsafe.AsRef(in builder))";

		sb.AppendLine();
		sb.AppendLine($"    /// <summary>Query extension methods for {cacheClassName}.</summary>");
		sb.AppendLine($"    public static class {extensionClassName ?? cacheClassName + "QueryExtensions"}");
		sb.AppendLine("    {");

		// Helper: emit a standard With method (single value, span, list)
		void EmitWithMethods(string methodName, string indexAccess, string propertyType, bool isValueType) {
			// Single value
			sb.AppendLine();
			sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
			sb.AppendLine($"        public static {builderReturn} {methodName}<{genericParams}>({builderParam}, {propertyType}? value)");
			sb.AppendLine($"        {filterConstraints}");
			sb.AppendLine("        {");
			if (isValueType) {
				sb.AppendLine($"            if (value.HasValue) return Unsafe.AsRef(in builder).UseIndex({getDisc}.Cache.{indexAccess}, value.Value);");
			} else {
				sb.AppendLine($"            if (value != null) return Unsafe.AsRef(in builder).UseIndex({getDisc}.Cache.{indexAccess}, value);");
			}
			sb.AppendLine("            return builder;");
			sb.AppendLine("        }");

			// ReadOnlySpan
			sb.AppendLine();
			sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
			sb.AppendLine($"        public static {builderReturn} {methodName}<{genericParams}>({builderParam}, System.ReadOnlySpan<{propertyType}> values)");
			sb.AppendLine($"        {filterConstraints}");
			sb.AppendLine("        {");
			sb.AppendLine($"            if (values.Length > 0) return Unsafe.AsRef(in builder).UseIndex({getDisc}.Cache.{indexAccess}, values);");
			sb.AppendLine("            return builder;");
			sb.AppendLine("        }");

			// List
			sb.AppendLine();
			sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
			sb.AppendLine($"        public static {builderReturn} {methodName}<{genericParams}>({builderParam}, System.Collections.Generic.List<{propertyType}>? values)");
			sb.AppendLine($"        {filterConstraints}");
			sb.AppendLine("        {");
			sb.AppendLine($"            if (values?.Count > 0) return {methodName}<{genericParams}>(in builder, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(values));");
			sb.AppendLine("            return builder;");
			sb.AppendLine("        }");

			// Any collection that knows its count. Not IEnumerable<T>: a lazy sequence or an IQueryable would
			// be run here, inside the cache query. The negative priority makes it the overload of last resort,
			// so an argument that already binds another overload (an array, an ArraySegment, a QueryResults
			// all convert to ReadOnlySpan<T> and to IReadOnlyCollection<T>) keeps that binding instead of
			// becoming ambiguous (CS0121).
			if (collectionOverloads) {
				sb.AppendLine();
				sb.AppendLine($"        /// <summary>{methodName}: membership in any collection that knows its count (a HashSet, a frozen or immutable set, a dictionary's keys). The collection is read once, during this call. A null or empty collection adds no narrowing, as an empty span.</summary>");
				sb.AppendLine("        [System.Runtime.CompilerServices.OverloadResolutionPriority(-1)]");
				sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
				sb.AppendLine($"        public static {builderReturn} {methodName}<{genericParams}>({builderParam}, System.Collections.Generic.IReadOnlyCollection<{propertyType}>? values)");
				sb.AppendLine($"        {filterConstraints}");
				sb.AppendLine("        {");
				sb.AppendLine($"            if (values?.Count > 0) return Unsafe.AsRef(in builder).UseIndex({getDisc}.Cache.{indexAccess}, values);");
				sb.AppendLine("            return builder;");
				sb.AppendLine("        }");
			}
		}

		// Indexed properties
		foreach (var indexed in indexedProperties) {
			var prop = indexed.Property;
			var indexType = indexed.IndexType;
			var indexName = indexed.IndexName;
			// A derived index over a nullable member is keyed by the underlying type: null rows are not in it.
			var propertyType = (unwrapNullable ? UnwrapNullable(prop.Type) : prop.Type).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
			var methodName = $"With{indexed.CustomIndexName ?? prop.Name}";
			var isValueType = prop.Type.IsValueType;

			if (indexType == "Many" && IsCollectionType(prop.Type, out var withElementType)) {
				// Collection Many: query by a single ELEMENT against the symmetric index's forward half.
				EmitWithMethods(methodName, $"{indexName}.Forward",
					withElementType!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), withElementType.IsValueType);
			} else if (indexType == "Unique" || indexType == "Many") {
				EmitWithMethods(methodName, indexName, propertyType, isValueType);
			} else if (indexType == "Range") {
				sb.AppendLine();
				sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
				sb.AppendLine($"        public static {builderReturn} {methodName}<{genericParams}, TQueryBuilder>({builderParam}, System.Func<RangeQueryBuilder<{propertyType}>, TQueryBuilder> rangeBuilder)");
				sb.AppendLine($"        {filterConstraints}");
				sb.AppendLine($"        where TQueryBuilder : struct, IRangeQueryBuilder<{propertyType}>");
				sb.AppendLine("        {");
				if (derivedWindows) {
					// A derived range with fixed bounds runs on the key set derived for exactly those bounds, if there is one.
					sb.AppendLine($"            var index = {getDisc}.Cache.{indexName}For(rangeBuilder);");
					sb.AppendLine("            return index.Window is { } window ? Unsafe.AsRef(in builder).UseIndex(window) : Unsafe.AsRef(in builder).UseIndex(index.Range!, rangeBuilder);");
				} else {
					sb.AppendLine($"            return Unsafe.AsRef(in builder).UseIndex({getDisc}.Cache.{indexName}, rangeBuilder);");
				}
				sb.AppendLine("        }");

				sb.AppendLine();
				sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
				sb.AppendLine($"        public static {builderReturn} {methodName}<{genericParams}, TQueryBuilder, TArgs>({builderParam}, System.Func<RangeQueryBuilder<{propertyType}>, TArgs, TQueryBuilder> rangeBuilder, TArgs args)");
				sb.AppendLine($"        {filterConstraints}");
				sb.AppendLine($"        where TQueryBuilder : struct, IRangeQueryBuilder<{propertyType}>");
				sb.AppendLine("        {");
				sb.AppendLine($"            return Unsafe.AsRef(in builder).UseIndex({getDisc}.Cache.{indexName}, rangeBuilder, args);");
				sb.AppendLine("        }");
			}
		}

		// Foreign key indexes
		foreach (var fkIndex in foreignKeyIndexes) {
			// Selector-form FK indexes are now keyed by the FK property's RAW type (selector is
			// applied at join time), so the standard With{Property}(propertyType value) filter is
			// correct and emitted just like a non-selector FK index — usable without any join.

			var propertyType = ForeignKeyIndexKeyTypeName(fkIndex.Property);
			var methodName = $"With{fkIndex.Property.Name}";
			var isValueType = fkIndex.Property.Type.IsValueType;

			if (fkIndex.IndexType == "Unique" || fkIndex.IndexType == "Many") {
				EmitWithMethods(methodName, fkIndex.IndexName, propertyType, isValueType);
			}
		}

		// Has-value indexes
		foreach (var hvIndex in hasValueIndexProperties) {
			var methodName = $"With{hvIndex.Property.Name}";
			sb.AppendLine();
			sb.AppendLine($"        /// <summary>Filters to only include items where {hvIndex.Property.Name} has a value.</summary>");
			sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
			sb.AppendLine($"        public static {builderReturn} {methodName}<{genericParams}>({builderParam})");
			sb.AppendLine($"        {filterConstraints}");
			sb.AppendLine("        {");
			sb.AppendLine($"            return Unsafe.AsRef(in builder).UseIndex({getDisc}.Cache.{hvIndex.IndexName});");
			sb.AppendLine("        }");
		}

		// Has-not-value indexes
		foreach (var hvnIndex in hasNotValueIndexProperties) {
			var methodName = $"Without{hvnIndex.Property.Name}";
			sb.AppendLine();
			sb.AppendLine($"        /// <summary>Filters to only include items where {hvnIndex.Property.Name} is null.</summary>");
			sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
			sb.AppendLine($"        public static {builderReturn} {methodName}<{genericParams}>({builderParam})");
			sb.AppendLine($"        {filterConstraints}");
			sb.AppendLine("        {");
			sb.AppendLine($"            return Unsafe.AsRef(in builder).UseIndex({getDisc}.Cache.{hvnIndex.IndexName});");
			sb.AppendLine("        }");
		}

		// Derived not-equal key sets: Without{X}(constant)
		foreach (var notEqual in notEqualProperties ?? new()) {
			var valueType = UnwrapNullable(notEqual.Property.Type).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
			sb.AppendLine();
			sb.AppendLine($"        /// <summary>Filters to the items whose {notEqual.Property.Name} is not <paramref name=\"value\" /> (null included); pass a constant.</summary>");
			sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
			sb.AppendLine($"        public static {builderReturn} Without{notEqual.Property.Name}<{genericParams}>({builderParam}, {valueType} value)");
			sb.AppendLine($"        {filterConstraints}");
			sb.AppendLine("        {");
			sb.AppendLine($"            return Unsafe.AsRef(in builder).UseIndex({getDisc}.Cache.{notEqual.IndexName}(value));");
			sb.AppendLine("        }");
		}

		// Value indexes
		foreach (var vIndex in valueIndexProperties) {
			var vMethodName = vIndex.IndexName.EndsWith("Index")
				? $"With{vIndex.IndexName.Substring(0, vIndex.IndexName.Length - 5)}"
				: $"With{vIndex.IndexName}";
			sb.AppendLine();
			sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
			sb.AppendLine($"        public static {builderReturn} {vMethodName}<{genericParams}>({builderParam})");
			sb.AppendLine($"        {filterConstraints}");
			sb.AppendLine("        {");
			sb.AppendLine($"            return Unsafe.AsRef(in builder).UseIndex({getDisc}.Cache.{vIndex.IndexName});");
			sb.AppendLine("        }");
		}

		// No-value indexes
		foreach (var nvIndex in noValueIndexProperties) {
			var nvMethodName = nvIndex.IndexName.EndsWith("Index")
				? $"With{nvIndex.IndexName.Substring(0, nvIndex.IndexName.Length - 5)}"
				: $"With{nvIndex.IndexName}";
			sb.AppendLine();
			sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
			sb.AppendLine($"        public static {builderReturn} {nvMethodName}<{genericParams}>({builderParam})");
			sb.AppendLine($"        {filterConstraints}");
			sb.AppendLine("        {");
			sb.AppendLine($"            return Unsafe.AsRef(in builder).UseIndex({getDisc}.Cache.{nvIndex.IndexName});");
			sb.AppendLine("        }");
		}

		// WithKey methods
		if (!hasKeyProperty) {
			EmitWithMethods("WithKey", "Cache.KeyIndex", keyTypeName, isKeyValueType);
		}
		if (keyPropertyName != null && keyPropertyName != "Key" && !keyPropertyAlreadyIndexed) {
			EmitWithMethods($"With{keyPropertyName}", "Cache.KeyIndex", keyTypeName, isKeyValueType);
		}

		// UpdatedAfter methods
		if (hasGlobalKeyIndex) {
			sb.AppendLine();
			sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
			sb.AppendLine($"        public static {builderReturn} UpdatedAfter<{genericParams}>({builderParam}, long updatedAfter)");
			sb.AppendLine($"        {filterConstraints}");
			sb.AppendLine("        {");
			sb.AppendLine($"            return Unsafe.AsRef(in builder).UseIndex({getDisc}.Cache._keyGlobalIndex!, updatedAfter);");
			sb.AppendLine("        }");

			sb.AppendLine();
			sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
			sb.AppendLine($"        public static {builderReturn} UpdatedAfter<{genericParams}>({builderParam}, long updatedAfter, out long max)");
			sb.AppendLine($"        {filterConstraints}");
			sb.AppendLine("        {");
			sb.AppendLine($"            return Unsafe.AsRef(in builder).UseIndex({getDisc}.Cache._keyGlobalIndex!, updatedAfter, out max);");
			sb.AppendLine("        }");

			sb.AppendLine();
			sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
			sb.AppendLine($"        public static {builderReturn} UpdatedAfter<{genericParams}>({builderParam}, System.DateTimeOffset updatedAfter)");
			sb.AppendLine($"        {filterConstraints}");
			sb.AppendLine($"            => UpdatedAfter<{genericParams}>(in builder, updatedAfter.ToUnixTimeMilliseconds());");

			sb.AppendLine();
			sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
			sb.AppendLine($"        public static {builderReturn} UpdatedAfter<{genericParams}>({builderParam}, System.DateTimeOffset updatedAfter, out long max)");
			sb.AppendLine($"        {filterConstraints}");
			sb.AppendLine($"            => UpdatedAfter<{genericParams}>(in builder, updatedAfter.ToUnixTimeMilliseconds(), out max);");
		}

		// JoinWith methods for Combined builder - generate for multiple join levels
		for (var level = 0; level < maxJoinLevels; level++) {
			// Level 0: result type is {documentTypeName}
			// Level 1+: result type is JoinResult<{documentTypeName}, T1, ...>
			string currentResultType;
			string joinGenericParams;
			string joinBuilderParam;
			string getCacheCode;

			// Parallel string-set: same shape but with TDiscriminator → SortedQuery<TInner>.
			// Used to emit Sort→JoinWith overloads after each regular reverse-JoinWith.
			// (Cache is fetched via disc.Inner.Cache; only the outer JoinWith family
			// gets a Sorted variant — InnerJoinWith is intentionally skipped.)
			string joinGenericParamsSorted;
			string joinBuilderParamSorted;
			string getCacheCodeSorted;

			if (level == 0) {
				currentResultType = documentTypeName;
				joinGenericParams = "TDiscriminator, TExecutor, TResolverChain";
				joinBuilderParam = $"this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, {keyTypeName}, {documentTypeName}, TResolverChain, {documentTypeName}> builder";
				getCacheCode = $"CacheQueryBuilderCombined<TDiscriminator, TExecutor, {keyTypeName}, {documentTypeName}, TResolverChain, {documentTypeName}>.GetDiscriminator(ref Unsafe.AsRef(in builder)).Cache";
				joinGenericParamsSorted = "TInner, TExecutor, TResolverChain";
				joinBuilderParamSorted = $"this in CacheQueryBuilderCombined<Prague.Core.TypeSystem.SortedQuery<TInner>, TExecutor, {keyTypeName}, {documentTypeName}, TResolverChain, {documentTypeName}> builder";
				getCacheCodeSorted = $"CacheQueryBuilderCombined<Prague.Core.TypeSystem.SortedQuery<TInner>, TExecutor, {keyTypeName}, {documentTypeName}, TResolverChain, {documentTypeName}>.GetDiscriminator(ref Unsafe.AsRef(in builder)).Inner.Cache";
			} else {
				var resultTypeParams = string.Join(", ", Enumerable.Range(1, level).Select(i => $"T{i}"));
				currentResultType = $"JoinResult<{documentTypeName}, {resultTypeParams}>";
				joinGenericParams = $"TDiscriminator, TExecutor, TResolverChain, {resultTypeParams}";
				joinBuilderParam = $"this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, {keyTypeName}, {documentTypeName}, TResolverChain, {currentResultType}> builder";
				getCacheCode = $"CacheQueryBuilderCombined<TDiscriminator, TExecutor, {keyTypeName}, {documentTypeName}, TResolverChain, {currentResultType}>.GetDiscriminator(ref Unsafe.AsRef(in builder)).Cache";
				joinGenericParamsSorted = $"TInner, TExecutor, TResolverChain, {resultTypeParams}";
				joinBuilderParamSorted = $"this in CacheQueryBuilderCombined<Prague.Core.TypeSystem.SortedQuery<TInner>, TExecutor, {keyTypeName}, {documentTypeName}, TResolverChain, {currentResultType}> builder";
				getCacheCodeSorted = $"CacheQueryBuilderCombined<Prague.Core.TypeSystem.SortedQuery<TInner>, TExecutor, {keyTypeName}, {documentTypeName}, TResolverChain, {currentResultType}>.GetDiscriminator(ref Unsafe.AsRef(in builder)).Inner.Cache";
			}

			var joinConstraints = $"where TDiscriminator : struct, Prague.Core.TypeSystem.IBaseJoinable, Prague.Core.TypeSystem.ICacheCarrier<{cacheClassName}>\n        where TExecutor : struct, ICandidatesExecutor<{keyTypeName}, {documentTypeName}>\n        where TResolverChain : struct, IResolvers";
			var joinConstraintsSorted = $"where TInner : struct, Prague.Core.TypeSystem.IBaseJoinable, Prague.Core.TypeSystem.ICacheCarrier<{cacheClassName}>\n        where TExecutor : struct, ICandidatesExecutor<{keyTypeName}, {documentTypeName}>\n        where TResolverChain : struct, IResolvers";

			sb.AppendLine();
			sb.AppendLine($"        #region Level {level} join extensions");

			// Reverse JoinWith{TOther} — uses JoinManyRightListIndexResolver (identity, no filter).
			// Triggered for "Many" or "ManyToOne" reverse-direction joinableEntities (the other
			// entity has a list FK pointing at this entity → fan-out from this PK to many others).
			// Method name uses unified `JoinWith{Entity}` (return type encodes Many cardinality
			// via QueryResults<TOther>); `InnerJoinWith{Entity}` drops empty results.
			foreach (var (otherCacheName, otherClassName, otherKeyTypeName, otherTypeFullName, otherFieldName, methodName,
				         foreignKeyPropertyName, foreignKeyIndexName, indexType) in joinableEntities) {
				if (indexType == "Unique")
					continue; // OneToOne reverse emitted by the next loop (RightUniqueIndex JoinOne).

				// Collection FK (M:N) reverse: the other entity owns a List<thisPK> collection FK.
				// This entity (an element) joins back to all owners via JoinManyCollection over the
				// other cache's symmetric collection index (element -> {owners}). TOwnerValue = the
				// other (owner) value type.
				if (indexType == "Collection") {
					var collCacheFqn = $"global::{allCacheInfo.First(c => c.CacheClassName == otherCacheName).Namespace}.{otherCacheName}";

					var nonExecBuilderColl = $"CacheQueryBuilderCombined<Prague.Core.TypeSystem.NonExecutableQuery<{collCacheFqn}>, " +
					                         $"PairedCacheQueryBuilderCoreCombined<{keyTypeName}, {otherKeyTypeName}, {otherTypeFullName}>, " +
					                         $"{otherKeyTypeName}, {otherTypeFullName}, " +
					                         $"Resolvers<BaseResolver<{otherKeyTypeName}, {otherTypeFullName}>>, {otherTypeFullName}>";

					Func<string, string> resolverColl = f => $"JoinManyCollectionResolver<{keyTypeName}, {documentTypeName}, {collCacheFqn}, {otherKeyTypeName}, {otherTypeFullName}, {otherTypeFullName}, {f}>";

					string newResultTypeColl;
					if (level == 0) {
						newResultTypeColl = $"JoinResult<{documentTypeName}, QueryResults<{otherTypeFullName}>>";
					} else {
						var resultTypeParams = string.Join(", ", Enumerable.Range(1, level).Select(i => $"T{i}"));
						newResultTypeColl = $"JoinResult<{documentTypeName}, {resultTypeParams}, QueryResults<{otherTypeFullName}>>";
					}

					var fkJoinArgsColl = $"cache.{otherFieldName}!, cache.{otherFieldName}!.{foreignKeyIndexName}";

					EmitFkJoinWithOverloads(sb,
						$"Join with {DocText(otherTypeFullName)} via reverse collection FK (many-to-many) - owners referencing this element.",
						methodName, joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
						keyTypeName, documentTypeName, newResultTypeColl, nonExecBuilderColl, resolverColl,
						"JoinManyCollection", fkJoinArgsColl);

					// Sort->JoinWith parallel - outer, no-filter only.
					EmitFkSortedJoinWithOverload(sb,
						$"Join with {DocText(otherTypeFullName)} via reverse collection FK (many-to-many) after a Sort.",
						methodName, joinGenericParamsSorted, joinBuilderParamSorted, joinConstraintsSorted, getCacheCodeSorted,
						keyTypeName, documentTypeName, newResultTypeColl, nonExecBuilderColl, resolverColl,
						"JoinManyCollection", fkJoinArgsColl);

					EmitFkJoinWithOverloads(sb,
						$"Inner join with {DocText(otherTypeFullName)} via reverse collection FK (many-to-many) - drops lefts with no matching owners.",
						$"InnerJoin{methodName.Substring(4)}", joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
						keyTypeName, documentTypeName, newResultTypeColl, nonExecBuilderColl, resolverColl,
						"InnerJoinManyCollection", fkJoinArgsColl);

					// CountJoinWith{TOther} / InnerCountJoinWith{TOther}: the number of owners per element as an int,
					// without materialising them (JoinCountResolver over the same index half).
					var countResultTypeColl = CountJoinResultType(level, documentTypeName, otherTypeFullName);
					Func<string, string> countResolverColl = f => $"JoinCountResolver<{keyTypeName}, {documentTypeName}, {collCacheFqn}, {otherKeyTypeName}, {otherTypeFullName}, JoinManyCollectionBuckets<{keyTypeName}, {otherKeyTypeName}, {otherTypeFullName}>, {f}>";
					EmitFkJoinWithOverloads(sb,
						$"Count of {DocText(otherTypeFullName)} owners per element via reverse collection FK (many-to-many), without materialising them.",
						$"CountJoin{methodName.Substring(4)}", joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
						keyTypeName, documentTypeName, countResultTypeColl, nonExecBuilderColl, countResolverColl,
						"CountJoinCollection", fkJoinArgsColl);
					EmitFkSortedJoinWithOverload(sb,
						$"Count of {DocText(otherTypeFullName)} owners per element via reverse collection FK (many-to-many) after a Sort.",
						$"CountJoin{methodName.Substring(4)}", joinGenericParamsSorted, joinBuilderParamSorted, joinConstraintsSorted, getCacheCodeSorted,
						keyTypeName, documentTypeName, countResultTypeColl, nonExecBuilderColl, countResolverColl,
						"CountJoinCollection", fkJoinArgsColl);
					EmitFkJoinWithOverloads(sb,
						$"Count of {DocText(otherTypeFullName)} owners per element via reverse collection FK (many-to-many) - drops elements with a zero count.",
						$"InnerCountJoin{methodName.Substring(4)}", joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
						keyTypeName, documentTypeName, countResultTypeColl, nonExecBuilderColl, countResolverColl,
						"InnerCountJoinCollection", fkJoinArgsColl);
					continue;
				}

				var otherCacheClassFqn = $"global::{allCacheInfo.First(c => c.CacheClassName == otherCacheName).Namespace}.{otherCacheName}";

				// NonExec builder type for the resolver's TFilter param (NoFilter wraps this).
				var nonExecBuilderRev = $"CacheQueryBuilderCombined<Prague.Core.TypeSystem.NonExecutableQuery<{otherCacheClassFqn}>, " +
				                        $"PairedCacheQueryBuilderCoreCombined<{keyTypeName}, {otherKeyTypeName}, {otherTypeFullName}>, " +
				                        $"{otherKeyTypeName}, {otherTypeFullName}, " +
				                        $"Resolvers<BaseResolver<{otherKeyTypeName}, {otherTypeFullName}>>, {otherTypeFullName}>";

				Func<string, string> resolverRev = f => $"JoinManyRightListIndexResolver<{keyTypeName}, {documentTypeName}, {otherCacheClassFqn}, {otherKeyTypeName}, {keyTypeName}, {otherTypeFullName}, {f}, IdentitySelector<{keyTypeName}>>";

				string newResultTypeRev;
				if (level == 0) {
					newResultTypeRev = $"JoinResult<{documentTypeName}, QueryResults<{otherTypeFullName}>>";
				} else {
					var resultTypeParams = string.Join(", ", Enumerable.Range(1, level).Select(i => $"T{i}"));
					newResultTypeRev = $"JoinResult<{documentTypeName}, {resultTypeParams}, QueryResults<{otherTypeFullName}>>";
				}

				var fkJoinArgsRev = $"cache.{otherFieldName}!, cache.{otherFieldName}!.{foreignKeyIndexName}";

				// JoinWith{TOther} — no-filter / filter / filter+arg flavors.
				EmitFkJoinWithOverloads(sb,
					$"Join with {DocText(otherTypeFullName)} via reverse FK (one-to-many).",
					methodName, joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
					keyTypeName, documentTypeName, newResultTypeRev, nonExecBuilderRev, resolverRev,
					"JoinMany", fkJoinArgsRev);

				// Sort→JoinWith parallel — accepts SortedQuery<TInner>-wrapped discriminator. Outer, no-filter only.
				EmitFkSortedJoinWithOverload(sb,
					$"Join with {DocText(otherTypeFullName)} via reverse FK (one-to-many) after a Sort.",
					methodName, joinGenericParamsSorted, joinBuilderParamSorted, joinConstraintsSorted, getCacheCodeSorted,
					keyTypeName, documentTypeName, newResultTypeRev, nonExecBuilderRev, resolverRev,
					"JoinMany", fkJoinArgsRev);

				// InnerJoinWith{TOther} — drops lefts whose per-left QueryResults is empty. No-filter / filter / filter+arg flavors.
				EmitFkJoinWithOverloads(sb,
					$"Inner join with {DocText(otherTypeFullName)} via reverse FK (one-to-many) — drops lefts with no matching rights.",
					$"InnerJoin{methodName.Substring(4)}", joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
					keyTypeName, documentTypeName, newResultTypeRev, nonExecBuilderRev, resolverRev,
					"InnerJoinMany", fkJoinArgsRev);

				// CountJoinWith{TOther} / InnerCountJoinWith{TOther}: the number of rights per left as an int, without
				// materialising them (JoinCountResolver over the same right list index). No nested form.
				var countResultTypeRev = CountJoinResultType(level, documentTypeName, otherTypeFullName);
				Func<string, string> countResolverRev = f => $"JoinCountResolver<{keyTypeName}, {documentTypeName}, {otherCacheClassFqn}, {otherKeyTypeName}, {otherTypeFullName}, JoinManyRightListBuckets<{keyTypeName}, {otherKeyTypeName}, {otherTypeFullName}, {keyTypeName}, IdentitySelector<{keyTypeName}>>, {f}>";
				EmitFkJoinWithOverloads(sb,
					$"Count of {DocText(otherTypeFullName)} per left via reverse FK (one-to-many), without materialising the rights.",
					$"CountJoin{methodName.Substring(4)}", joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
					keyTypeName, documentTypeName, countResultTypeRev, nonExecBuilderRev, countResolverRev,
					"CountJoin", fkJoinArgsRev);
				EmitFkSortedJoinWithOverload(sb,
					$"Count of {DocText(otherTypeFullName)} per left via reverse FK (one-to-many) after a Sort.",
					$"CountJoin{methodName.Substring(4)}", joinGenericParamsSorted, joinBuilderParamSorted, joinConstraintsSorted, getCacheCodeSorted,
					keyTypeName, documentTypeName, countResultTypeRev, nonExecBuilderRev, countResolverRev,
					"CountJoin", fkJoinArgsRev);
				EmitFkJoinWithOverloads(sb,
					$"Count of {DocText(otherTypeFullName)} per left via reverse FK (one-to-many) — drops lefts with a zero count.",
					$"InnerCountJoin{methodName.Substring(4)}", joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
					keyTypeName, documentTypeName, countResultTypeRev, nonExecBuilderRev, countResolverRev,
					"InnerCountJoin", fkJoinArgsRev);

				// Nested continuation overloads (all chain levels — the per-level runtime nested
				// JoinMany/InnerJoinMany overloads are T4-generated). JoinWith{TOther}(b => b.JoinXxx(...))
				// nests a sub-join scoped to each TOther, producing QueryResults<JoinResult<TOther, ...>>.
				// The continuation receives a fresh query builder over the TOther cache (so TOther's own
				// JoinWith sugar composes). Output result appends the nested Many slot at this level.
				var nestedResultType = level == 0
					? $"JoinResult<{documentTypeName}, QueryResults<TInnerResult>>"
					: $"JoinResult<{documentTypeName}, {string.Join(", ", Enumerable.Range(1, level).Select(i => $"T{i}"))}, QueryResults<TInnerResult>>";
				EmitFkNestedJoinWithOverload(sb,
					$"Nested join with {DocText(otherTypeFullName)} via reverse FK (one-to-many) — each {DocText(otherTypeFullName)} is itself joined via the continuation.",
					methodName, joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
					keyTypeName, documentTypeName, otherCacheClassFqn, otherKeyTypeName, otherTypeFullName,
					nestedResultType, "JoinMany", fkJoinArgsRev);
				EmitFkNestedJoinWithOverload(sb,
					$"Nested inner join with {DocText(otherTypeFullName)} via reverse FK (one-to-many) — drops parents whose nested collection is empty.",
					$"InnerJoin{methodName.Substring(4)}", joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
					keyTypeName, documentTypeName, otherCacheClassFqn, otherKeyTypeName, otherTypeFullName,
					nestedResultType, "InnerJoinMany", fkJoinArgsRev);
			}

			// Reverse JoinWith{TOther} for OneToOne — uses JoinOneRightUniqueIndexResolver.
			// Triggered when the other entity carries a Unique-indexed FK back to this one
			// (e.g. AuthorProfile.AuthorId with [DataCacheForeignKey<Author>(OneToOne)]).
			// Result is nullable TOther? (no fan-out; at most one match per left).
			foreach (var (otherCacheName, otherClassName, otherKeyTypeName, otherTypeFullName, otherFieldName, methodName,
				         foreignKeyPropertyName, foreignKeyIndexName, indexType) in joinableEntities) {
				if (indexType != "Unique")
					continue;

				var otherCacheClassFqn = $"global::{allCacheInfo.First(c => c.CacheClassName == otherCacheName).Namespace}.{otherCacheName}";

				var nonExecBuilderRev1 = $"CacheQueryBuilderCombined<Prague.Core.TypeSystem.NonExecutableQuery<{otherCacheClassFqn}>, " +
				                         $"PairedCacheQueryBuilderCoreCombined<{keyTypeName}, {otherKeyTypeName}, {otherTypeFullName}>, " +
				                         $"{otherKeyTypeName}, {otherTypeFullName}, " +
				                         $"Resolvers<BaseResolver<{otherKeyTypeName}, {otherTypeFullName}>>, {otherTypeFullName}>";

				Func<string, string> resolverRev1 = f => $"JoinOneRightUniqueIndexResolver<{keyTypeName}, {documentTypeName}, {otherCacheClassFqn}, {otherKeyTypeName}, {keyTypeName}, {otherTypeFullName}, {f}, IdentitySelector<{keyTypeName}>>";

				string newResultTypeRev1;
				if (level == 0) {
					newResultTypeRev1 = $"JoinResult<{documentTypeName}, {otherTypeFullName}?>";
				} else {
					var resultTypeParams = string.Join(", ", Enumerable.Range(1, level).Select(i => $"T{i}"));
					newResultTypeRev1 = $"JoinResult<{documentTypeName}, {resultTypeParams}, {otherTypeFullName}?>";
				}

				var fkJoinArgsRev1 = $"cache.{otherFieldName}!, cache.{otherFieldName}!.{foreignKeyIndexName}";

				// JoinWith{TOther} — no-filter / filter / filter+arg flavors.
				EmitFkJoinWithOverloads(sb,
					$"Join with {DocText(otherTypeFullName)} via reverse FK (one-to-one).",
					methodName, joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
					keyTypeName, documentTypeName, newResultTypeRev1, nonExecBuilderRev1, resolverRev1,
					"JoinOne", fkJoinArgsRev1);

				// Sort→JoinWith parallel — outer, no-filter only.
				EmitFkSortedJoinWithOverload(sb,
					$"Join with {DocText(otherTypeFullName)} via reverse FK (one-to-one) after a Sort.",
					methodName, joinGenericParamsSorted, joinBuilderParamSorted, joinConstraintsSorted, getCacheCodeSorted,
					keyTypeName, documentTypeName, newResultTypeRev1, nonExecBuilderRev1, resolverRev1,
					"JoinOne", fkJoinArgsRev1);

				// InnerJoinWith{TOther} — drops lefts whose right slot is null. No-filter / filter / filter+arg flavors.
				EmitFkJoinWithOverloads(sb,
					$"Inner join with {DocText(otherTypeFullName)} via reverse FK (one-to-one) — drops lefts with no matching right.",
					$"InnerJoin{methodName.Substring(4)}", joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
					keyTypeName, documentTypeName, newResultTypeRev1, nonExecBuilderRev1, resolverRev1,
					"InnerJoinOne", fkJoinArgsRev1);
			}

			// Forward JoinWith{TOther} for non-selector [DataCacheForeignKey<TOther>] FKs. Whatever the
			// declared cardinality, a scalar FK property holds at most one right key, so the forward
			// direction is always a one-row lookup — only the driving index differs:
			//   ManyToOne          → JoinOneLeftSymResolver Shape A1 over CacheSymmetricKeyValueListIndex
			//   OneToOne on non-PK → JoinOneLeftUniqueIndexResolver Shape L1 over CacheSymmetricUniqueIndex
			//   OneToOne on the PK → JoinOneResolver (PK-to-PK, no left-side index at all)
			// OneToMany is deliberately NOT emitted forward: its auto index is the non-symmetric
			// CacheKeyValueListIndex, and upgrading it would put a reverse map on every OneToMany FK
			// for a join the declared cardinality says points the other way (see InvertJoinType — a
			// user who wants the forward scalar lookup declares ManyToOne, or the dual form which
			// inverts into it). The reverse JoinWith on the target cache already covers OneToMany.
			// Selector-form FKs are emitted by the separate selector loop below.
			foreach (var fkRaw in foreignKeyPropertiesRaw) {
				if (fkRaw.JoinType != "ManyToOne" && fkRaw.JoinType != "OneToOne") continue;
				if (fkRaw.SelectorType != null) continue;

				// Collection FK (List<TKey> ManyToOne): the driving cache OWNS the collection. Forward
				// join fans each owner out to its referenced elements via JoinManyCollectionForward over
				// this cache's own symmetric collection index. Result is per-owner QueryResults<TOther>.
				// (A collection OneToOne is rejected upstream by CACHE050, so this stays ManyToOne-only.)
				if (fkRaw.JoinType == "ManyToOne" && IsCollectionType(fkRaw.Property.Type, out _)) {
					var fwdReferencedType = fkRaw.ReferencedType;
					if (fwdReferencedType == null) continue;
					var fwdReferencedCacheInfo = GetReferencedCacheInfo(fwdReferencedType);
					if (fwdReferencedCacheInfo == null) continue;
					var fwdReferencedClassName = fwdReferencedType.Name;
					var fwdReferencedTypeFullName = fwdReferencedType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
					var fwdReferencedFieldName = $"_{fwdReferencedClassName.ToLower()}Cache";
					var fwdForeignKeyPropertyName = fkRaw.Property.Name;
					var (_, fwdReferencedKeyTypeName, _) = ExtractKeyInfo(fwdReferencedType);
					if (fwdReferencedKeyTypeName == null) continue;
					var fwdReferencedCacheClassFqn = fwdReferencedCacheInfo.Value.FullCacheClassName ?? $"global::{fwdReferencedCacheInfo.Value.Namespace}.{fwdReferencedCacheInfo.Value.CacheClassName}";
					var fwdMethodName = $"JoinWith{fwdReferencedClassName}{ForeignKeyJoinSuffix(fkRaw.Property.ContainingType, fkRaw.Property, fwdReferencedType)}";
					var fwdIndexFieldName = $"{fwdForeignKeyPropertyName}Index";

					var nonExecBuilderFwdColl = $"CacheQueryBuilderCombined<Prague.Core.TypeSystem.NonExecutableQuery<{fwdReferencedCacheClassFqn}>, " +
					                            $"PairedCacheQueryBuilderCoreCombined<{keyTypeName}, {fwdReferencedKeyTypeName}, {fwdReferencedTypeFullName}>, " +
					                            $"{fwdReferencedKeyTypeName}, {fwdReferencedTypeFullName}, " +
					                            $"Resolvers<BaseResolver<{fwdReferencedKeyTypeName}, {fwdReferencedTypeFullName}>>, {fwdReferencedTypeFullName}>";

					Func<string, string> resolverFwdColl = f => $"JoinManyCollectionResolver<{keyTypeName}, {documentTypeName}, {fwdReferencedCacheClassFqn}, {fwdReferencedKeyTypeName}, {fwdReferencedTypeFullName}, {documentTypeName}, {f}>";

					string newResultTypeFwdColl;
					if (level == 0) {
						newResultTypeFwdColl = $"JoinResult<{documentTypeName}, QueryResults<{fwdReferencedTypeFullName}>>";
					} else {
						var resultTypeParams = string.Join(", ", Enumerable.Range(1, level).Select(i => $"T{i}"));
						newResultTypeFwdColl = $"JoinResult<{documentTypeName}, {resultTypeParams}, QueryResults<{fwdReferencedTypeFullName}>>";
					}

					var fkJoinArgsFwdColl = $"cache.{fwdReferencedFieldName}!, cache.{fwdIndexFieldName}";

					EmitFkJoinWithOverloads(sb,
						$"Join with {DocText(fwdReferencedTypeFullName)} via {fwdForeignKeyPropertyName} (collection many-to-one) - each referenced element per owner.",
						fwdMethodName, joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
						keyTypeName, documentTypeName, newResultTypeFwdColl, nonExecBuilderFwdColl, resolverFwdColl,
						"JoinManyCollectionForward", fkJoinArgsFwdColl);

					// Sort->JoinWith parallel - outer, no-filter only.
					EmitFkSortedJoinWithOverload(sb,
						$"Join with {DocText(fwdReferencedTypeFullName)} via {fwdForeignKeyPropertyName} (collection many-to-one) after a Sort.",
						fwdMethodName, joinGenericParamsSorted, joinBuilderParamSorted, joinConstraintsSorted, getCacheCodeSorted,
						keyTypeName, documentTypeName, newResultTypeFwdColl, nonExecBuilderFwdColl, resolverFwdColl,
						"JoinManyCollectionForward", fkJoinArgsFwdColl);

					EmitFkJoinWithOverloads(sb,
						$"Inner join with {DocText(fwdReferencedTypeFullName)} via {fwdForeignKeyPropertyName} (collection many-to-one) - drops owners with no referenced elements.",
						$"InnerJoin{fwdMethodName.Substring(4)}", joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
						keyTypeName, documentTypeName, newResultTypeFwdColl, nonExecBuilderFwdColl, resolverFwdColl,
						"InnerJoinManyCollectionForward", fkJoinArgsFwdColl);

					// CountJoinWith{TOther} / InnerCountJoinWith{TOther}: the number of referenced elements per owner as an
					// int, without materialising them (JoinCountResolver over this cache's own index half).
					var countResultTypeFwdColl = CountJoinResultType(level, documentTypeName, fwdReferencedTypeFullName);
					Func<string, string> countResolverFwdColl = f => $"JoinCountResolver<{keyTypeName}, {documentTypeName}, {fwdReferencedCacheClassFqn}, {fwdReferencedKeyTypeName}, {fwdReferencedTypeFullName}, JoinManyCollectionForwardBuckets<{keyTypeName}, {fwdReferencedKeyTypeName}, {documentTypeName}>, {f}>";
					EmitFkJoinWithOverloads(sb,
						$"Count of {DocText(fwdReferencedTypeFullName)} referenced via {fwdForeignKeyPropertyName} (collection many-to-one) per owner, without materialising them.",
						$"CountJoin{fwdMethodName.Substring(4)}", joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
						keyTypeName, documentTypeName, countResultTypeFwdColl, nonExecBuilderFwdColl, countResolverFwdColl,
						"CountJoinCollectionForward", fkJoinArgsFwdColl);
					EmitFkSortedJoinWithOverload(sb,
						$"Count of {DocText(fwdReferencedTypeFullName)} referenced via {fwdForeignKeyPropertyName} (collection many-to-one) per owner after a Sort.",
						$"CountJoin{fwdMethodName.Substring(4)}", joinGenericParamsSorted, joinBuilderParamSorted, joinConstraintsSorted, getCacheCodeSorted,
						keyTypeName, documentTypeName, countResultTypeFwdColl, nonExecBuilderFwdColl, countResolverFwdColl,
						"CountJoinCollectionForward", fkJoinArgsFwdColl);
					EmitFkJoinWithOverloads(sb,
						$"Count of {DocText(fwdReferencedTypeFullName)} referenced via {fwdForeignKeyPropertyName} (collection many-to-one) per owner - drops owners with a zero count.",
						$"InnerCountJoin{fwdMethodName.Substring(4)}", joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
						keyTypeName, documentTypeName, countResultTypeFwdColl, nonExecBuilderFwdColl, countResolverFwdColl,
						"InnerCountJoinCollectionForward", fkJoinArgsFwdColl);
					continue;
				}

				var referencedType = fkRaw.ReferencedType;
				if (referencedType == null) continue;

				var referencedCacheInfo = GetReferencedCacheInfo(referencedType);
				if (referencedCacheInfo == null) continue;

				var referencedClassName = referencedType.Name;
				var referencedTypeFullName = referencedType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
				var referencedFieldName = $"_{referencedClassName.ToLower()}Cache";
				var foreignKeyPropertyName = fkRaw.Property.Name;

				var (_, referencedKeyTypeName, _) = ExtractKeyInfo(referencedType);
				if (referencedKeyTypeName == null) continue;

				var referencedCacheClassFqn = referencedCacheInfo.Value.FullCacheClassName ?? $"global::{referencedCacheInfo.Value.Namespace}.{referencedCacheInfo.Value.CacheClassName}";

				var methodName = $"JoinWith{referencedClassName}{ForeignKeyJoinSuffix(fkRaw.Property.ContainingType, fkRaw.Property, referencedType)}";
				var indexFieldName = $"{foreignKeyPropertyName}Index";

				var fkPropertyTypeFwd = ForeignKeyIndexKeyTypeName(fkRaw.Property);
				var fkOnPkFwd = keyPropertyName != null && foreignKeyPropertyName == keyPropertyName;

				// Resolver family + driving index, by cardinality and placement. The PK-to-PK form has
				// no index argument at all; the two indexed forms differ only in the index they read.
				string nonExecBuilder;
				Func<string, string> resolverFwd;
				string fkJoinArgsFwd;
				string joinKindLabelFwd;
				if (fkRaw.JoinType == "ManyToOne") {
					// Shape A1: LeftSym over the symmetric key-value-list index. TLeft is the borrowed
					// key-set view, so the paired core's TLeft differs from the other two families.
					nonExecBuilder = $"CacheQueryBuilderCombined<Prague.Core.TypeSystem.NonExecutableQuery<{referencedCacheClassFqn}>, " +
					                 $"PairedCacheQueryBuilderCoreCombined<LeftKeySetView<{keyTypeName}>, {referencedKeyTypeName}, {referencedTypeFullName}>, " +
					                 $"{referencedKeyTypeName}, {referencedTypeFullName}, " +
					                 $"Resolvers<BaseResolver<{referencedKeyTypeName}, {referencedTypeFullName}>>, {referencedTypeFullName}>";
					resolverFwd = f => $"JoinOneLeftSymResolver<{keyTypeName}, {documentTypeName}, {referencedCacheClassFqn}, {referencedKeyTypeName}, {referencedKeyTypeName}, {referencedKeyTypeName}, {referencedTypeFullName}, {f}, IdentitySelector<{referencedKeyTypeName}>>";
					fkJoinArgsFwd = $"cache.{indexFieldName}, cache.{referencedFieldName}!";
					joinKindLabelFwd = "many-to-one";
				}
				else {
					// OneToOne. Both forms run the unpaired-left paired core over TKey.
					nonExecBuilder = $"CacheQueryBuilderCombined<Prague.Core.TypeSystem.NonExecutableQuery<{referencedCacheClassFqn}>, " +
					                 $"PairedCacheQueryBuilderCoreCombined<{keyTypeName}, {referencedKeyTypeName}, {referencedTypeFullName}>, " +
					                 $"{referencedKeyTypeName}, {referencedTypeFullName}, " +
					                 $"Resolvers<BaseResolver<{referencedKeyTypeName}, {referencedTypeFullName}>>, {referencedTypeFullName}>";
					if (fkOnPkFwd) {
						// The FK IS the primary key: the left candidate key already is the right PK.
						// PK-to-PK JoinOneResolver, no index step. Cross-key PKs have no identity
						// overload, so skip rather than emit an uncompilable call.
						if (keyTypeName != referencedKeyTypeName) continue;
						resolverFwd = f => $"JoinOneResolver<{keyTypeName}, {documentTypeName}, {referencedCacheClassFqn}, {referencedKeyTypeName}, {referencedTypeFullName}, {f}, IdentitySelector<{keyTypeName}>>";
						fkJoinArgsFwd = $"cache.{referencedFieldName}!";
						joinKindLabelFwd = "one-to-one, primary key";
					}
					else {
						// Shape L1: LeftUnique over the symmetric unique index emitted for this FK.
						// The index is keyed by the FK property's type, which must be the right PK for
						// the identity overload to bind.
						if (fkPropertyTypeFwd != referencedKeyTypeName) continue;
						resolverFwd = f => $"JoinOneLeftUniqueIndexResolver<{keyTypeName}, {documentTypeName}, {referencedCacheClassFqn}, {referencedKeyTypeName}, {referencedKeyTypeName}, {referencedTypeFullName}, {f}, IdentitySelector<{referencedKeyTypeName}>>";
						fkJoinArgsFwd = $"cache.{indexFieldName}, cache.{referencedFieldName}!";
						joinKindLabelFwd = "one-to-one";
					}
				}

				string newResultTypeFwd;
				if (level == 0) {
					newResultTypeFwd = $"JoinResult<{documentTypeName}, {referencedTypeFullName}?>";
				} else {
					var resultTypeParams = string.Join(", ", Enumerable.Range(1, level).Select(i => $"T{i}"));
					newResultTypeFwd = $"JoinResult<{documentTypeName}, {resultTypeParams}, {referencedTypeFullName}?>";
				}

				// JoinWith{TOther} — no-filter / filter / filter+arg flavors.
				EmitFkJoinWithOverloads(sb,
					$"Join with {DocText(referencedTypeFullName)} via {foreignKeyPropertyName} ({joinKindLabelFwd}).",
					methodName, joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
					keyTypeName, documentTypeName, newResultTypeFwd, nonExecBuilder, resolverFwd,
					"JoinOne", fkJoinArgsFwd);

				// Sort→JoinWith parallel — outer, no-filter only.
				EmitFkSortedJoinWithOverload(sb,
					$"Join with {DocText(referencedTypeFullName)} via {foreignKeyPropertyName} ({joinKindLabelFwd}) after a Sort.",
					methodName, joinGenericParamsSorted, joinBuilderParamSorted, joinConstraintsSorted, getCacheCodeSorted,
					keyTypeName, documentTypeName, newResultTypeFwd, nonExecBuilder, resolverFwd,
					"JoinOne", fkJoinArgsFwd);

				// InnerJoinWith{TOther} — reuses the IBaseJoinable constraint (Inner semantics are carried by the resolver, not the discriminator). No-filter / filter / filter+arg flavors.
				EmitFkJoinWithOverloads(sb,
					$"Inner join with {DocText(referencedTypeFullName)} via {foreignKeyPropertyName} ({joinKindLabelFwd}), filtering out null results.",
					$"InnerJoin{methodName.Substring(4)}", joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
					keyTypeName, documentTypeName, newResultTypeFwd, nonExecBuilder, resolverFwd,
					"InnerJoinOne", fkJoinArgsFwd);
			}

			// Forward JoinWith{TOther} for selector-form FKs (DataCacheForeignKey<T, TSelector>).
			// Branches on JoinType + placement:
			//   OneToOne on PK → PK+selector JoinOne (no left-side index; static method group → right's KeyIndex)
			//   OneToOne on non-PK → JoinOneLeftUniqueIndexResolver Shape L1 (over CacheSymmetricUniqueIndex)
			//   ManyToOne (always non-PK) → JoinOneLeftSymResolver Shape A1 (over CacheSymmetricKeyValueListIndex)
			// For the indexed paths, the user's selector was already applied in the index's init lambda,
			// so the resolver uses IdentitySelector at the JoinOne extension level.
			foreach (var fkRaw in foreignKeyPropertiesRaw) {
				if (fkRaw.SelectorType is null) continue;
				if (fkRaw.JoinType != "OneToOne" && fkRaw.JoinType != "ManyToOne") continue;

				var referencedType = fkRaw.ReferencedType;
				if (referencedType == null) continue;

				var referencedCacheInfo = GetReferencedCacheInfo(referencedType);
				if (referencedCacheInfo == null) continue;

				var referencedClassName = referencedType.Name;
				var referencedTypeFullName = referencedType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
				var referencedFieldName = $"_{referencedClassName.ToLower()}Cache";
				var foreignKeyPropertyName = fkRaw.Property.Name;

				var (_, referencedKeyTypeName, _) = ExtractKeyInfo(referencedType);
				if (referencedKeyTypeName == null) continue;

				var referencedCacheClassFqn = referencedCacheInfo.Value.FullCacheClassName ?? $"global::{referencedCacheInfo.Value.Namespace}.{referencedCacheInfo.Value.CacheClassName}";
				var methodName = $"JoinWith{referencedClassName}{ForeignKeyJoinSuffix(fkRaw.Property.ContainingType, fkRaw.Property, referencedType)}";
				var indexFieldName = $"{foreignKeyPropertyName}Index";

				// FK property's RAW type — the selector FK index is keyed by this (selector applied
				// at join time), so it is the resolver's TLookupKey/TIndexKey and the selector's input.
				var fkPropertyType = fkRaw.Property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

				var selectorIsOnPk = keyPropertyName != null && foreignKeyPropertyName == keyPropertyName;
				var selectorFqn = fkRaw.SelectorType!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

				// OneToOne + selector ON PK: bypass the index, use the PK+selector JoinOne overload
				// with a static method-group conversion (compiler-cached, zero-alloc).
				if (fkRaw.JoinType == "OneToOne" && selectorIsOnPk) {
					var nonExecBuilderPk = $"CacheQueryBuilderCombined<Prague.Core.TypeSystem.NonExecutableQuery<{referencedCacheClassFqn}>, " +
					                       $"PairedCacheQueryBuilderCoreCombined<{keyTypeName}, {referencedKeyTypeName}, {referencedTypeFullName}>, " +
					                       $"{referencedKeyTypeName}, {referencedTypeFullName}, " +
					                       $"Resolvers<BaseResolver<{referencedKeyTypeName}, {referencedTypeFullName}>>, {referencedTypeFullName}>";

					Func<string, string> resolverPk = f => $"JoinOneResolver<{keyTypeName}, {documentTypeName}, {referencedCacheClassFqn}, {referencedKeyTypeName}, {referencedTypeFullName}, {f}, KeySelector<{keyTypeName}, {referencedKeyTypeName}>>";

					string newResultTypePk;
					if (level == 0) {
						newResultTypePk = $"JoinResult<{documentTypeName}, {referencedTypeFullName}?>";
					}
					else {
						var resultTypeParams = string.Join(", ", Enumerable.Range(1, level).Select(i => $"T{i}"));
						newResultTypePk = $"JoinResult<{documentTypeName}, {resultTypeParams}, {referencedTypeFullName}?>";
					}

					var fkJoinArgsPk = $"{selectorFqn}.Select, cache.{referencedFieldName}!";

					// JoinWith{TOther} — no-filter / filter / filter+arg flavors.
					EmitFkJoinWithOverloads(sb,
						$"Join with {DocText(referencedTypeFullName)} via {foreignKeyPropertyName} (selector form, PK).",
						methodName, joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
						keyTypeName, documentTypeName, newResultTypePk, nonExecBuilderPk, resolverPk,
						"JoinOne", fkJoinArgsPk);

					// InnerJoinWith{TOther} — no-filter / filter / filter+arg flavors.
					EmitFkJoinWithOverloads(sb,
						$"Inner join with {DocText(referencedTypeFullName)} via {foreignKeyPropertyName} (selector form, PK), filtering out null results.",
						$"InnerJoin{methodName.Substring(4)}", joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
						keyTypeName, documentTypeName, newResultTypePk, nonExecBuilderPk, resolverPk,
						"InnerJoinOne", fkJoinArgsPk);
					continue;
				}

				string nonExecSel;
				Func<string, string> resolverSel;
				if (fkRaw.JoinType == "ManyToOne") {
					// Shape A1: LeftSym, no rightIndex. Index is keyed by the raw FK type (TLookupKey),
					// the selector maps TLookupKey → right PK at join time.
					nonExecSel = $"CacheQueryBuilderCombined<Prague.Core.TypeSystem.NonExecutableQuery<{referencedCacheClassFqn}>, " +
					             $"PairedCacheQueryBuilderCoreCombined<LeftKeySetView<{keyTypeName}>, {referencedKeyTypeName}, {referencedTypeFullName}>, " +
					             $"{referencedKeyTypeName}, {referencedTypeFullName}, " +
					             $"Resolvers<BaseResolver<{referencedKeyTypeName}, {referencedTypeFullName}>>, {referencedTypeFullName}>";

					resolverSel = f => $"JoinOneLeftSymResolver<{keyTypeName}, {documentTypeName}, {referencedCacheClassFqn}, {fkPropertyType}, {referencedKeyTypeName}, {referencedKeyTypeName}, {referencedTypeFullName}, {f}, KeySelector<{fkPropertyType}, {referencedKeyTypeName}>>";
				}
				else {
					// Shape L1: LeftUniqueIndex. Index is keyed by the raw FK type (TIndexKey),
					// the selector maps TIndexKey → right PK at join time.
					nonExecSel = $"CacheQueryBuilderCombined<Prague.Core.TypeSystem.NonExecutableQuery<{referencedCacheClassFqn}>, " +
					             $"PairedCacheQueryBuilderCoreCombined<{keyTypeName}, {referencedKeyTypeName}, {referencedTypeFullName}>, " +
					             $"{referencedKeyTypeName}, {referencedTypeFullName}, " +
					             $"Resolvers<BaseResolver<{referencedKeyTypeName}, {referencedTypeFullName}>>, {referencedTypeFullName}>";

					resolverSel = f => $"JoinOneLeftUniqueIndexResolver<{keyTypeName}, {documentTypeName}, {referencedCacheClassFqn}, {fkPropertyType}, {referencedKeyTypeName}, {referencedTypeFullName}, {f}, KeySelector<{fkPropertyType}, {referencedKeyTypeName}>>";
				}

				string newResultTypeSel;
				if (level == 0) {
					newResultTypeSel = $"JoinResult<{documentTypeName}, {referencedTypeFullName}?>";
				} else {
					var resultTypeParams = string.Join(", ", Enumerable.Range(1, level).Select(i => $"T{i}"));
					newResultTypeSel = $"JoinResult<{documentTypeName}, {resultTypeParams}, {referencedTypeFullName}?>";
				}

				var fkJoinArgsSel = $"cache.{indexFieldName}, {selectorFqn}.Select, cache.{referencedFieldName}!";
				var joinKindLabel = fkRaw.JoinType == "ManyToOne" ? "selector form, many-to-one" : "selector form, one-to-one";

				// JoinWith{TOther} — no-filter / filter / filter+arg flavors.
				EmitFkJoinWithOverloads(sb,
					$"Join with {DocText(referencedTypeFullName)} via {foreignKeyPropertyName} ({joinKindLabel}).",
					methodName, joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
					keyTypeName, documentTypeName, newResultTypeSel, nonExecSel, resolverSel,
					"JoinOne", fkJoinArgsSel);

				// InnerJoinWith{TOther} — no-filter / filter / filter+arg flavors.
				EmitFkJoinWithOverloads(sb,
					$"Inner join with {DocText(referencedTypeFullName)} via {foreignKeyPropertyName} ({joinKindLabel}), filtering out null results.",
					$"InnerJoin{methodName.Substring(4)}", joinGenericParams, joinBuilderParam, joinConstraints, getCacheCode,
					keyTypeName, documentTypeName, newResultTypeSel, nonExecSel, resolverSel,
					"InnerJoinOne", fkJoinArgsSel);
			}

			sb.AppendLine($"        #endregion");
		}

		sb.AppendLine("    }");

		GeneratePreparedBuilderExtensions(sb, cacheClassName, indexedProperties, foreignKeyIndexes,
			hasValueIndexProperties, hasNotValueIndexProperties, valueIndexProperties, noValueIndexProperties,
			hasKeyProperty, keyPropertyName, keyPropertyAlreadyIndexed, hasGlobalKeyIndex, keyTypeName, documentTypeName, collectionOverloads,
			preparedExtensionClassName, unwrapNullable, derivedWindows, notEqualProperties);
	}

	/// <summary>
	/// Emits the prepared-query twins of the eager With{Prop} / WithKey / UpdatedAfter extensions as a
	/// sibling static class {CacheClassName}PreparedQueryExtensions. Each overload binds on a
	/// CacheQueryBuilderCombined whose left query is the prepared recorder
	/// (PreparedNarrowers&lt;TKey, TValue, TArgs, TChain&gt;) and forwards to the hand-written prepared
	/// UseIndex overload for the wrapper's index field, so the return type grows the recorded chain by
	/// one NarrowerLink. Scoping is the eager rule: TDiscriminator : IIndexNarrower, ICacheCarrier&lt;XxxCache&gt;,
	/// which admits the top-level PreparedQueryDiscriminator&lt;XxxCache&gt; and the Or / If branch
	/// discriminators (PreparedNarrowOnly / PreparedConditionalBranch over the same carrier) and rejects
	/// every other cache's builder. Per index: bound value, Func&lt;TArgs, T&gt; selector, and — for
	/// unique / many — ReadOnlyMemory&lt;T&gt;, T[] and Func&lt;TArgs, ReadOnlyMemory&lt;T&gt;&gt; multi-value
	/// forms (the eager ReadOnlySpan / List forms have no recordable twin: a span cannot be stored and a
	/// list would have to be copied); range: bound and (rb, args) builders; key-set: parameterless;
	/// last-updated: long / DateTime / DateTimeOffset after and after-until plus Func&lt;TArgs, long&gt;
	/// forms (the eager `out long max` forms are execution-time outputs with no home on a recorder).
	/// FK JoinWith{T} / InnerJoinWith{T} need no twin: the eager emission binds on ICandidatesExecutor
	/// only, which the recorder implements, and on IBaseJoinable + ICacheCarrier, which the top-level
	/// prepared discriminator implements.
	/// </summary>
	private static void GeneratePreparedBuilderExtensions(
		StringBuilder sb,
		string cacheClassName,
		List<(IPropertySymbol Property, AttributeData IndexAttribute, string IndexType, string IndexName, string? CustomIndexName)> indexedProperties,
		List<(IPropertySymbol Property, string IndexType, string IndexName, bool IsSymmetric, INamedTypeSymbol? SelectorType, bool FkOnPk)> foreignKeyIndexes,
		List<(IPropertySymbol Property, AttributeData Attribute, string IndexName)> hasValueIndexProperties,
		List<(IPropertySymbol Property, AttributeData Attribute, string IndexName)> hasNotValueIndexProperties,
		List<(IPropertySymbol Property, AttributeData Attribute, string IndexName, int Operation, object? Value, string ValueLiteral)> valueIndexProperties,
		List<(IPropertySymbol Property, AttributeData Attribute, string IndexName, int Operation, object? Value, string ValueLiteral)> noValueIndexProperties,
		bool hasKeyProperty,
		string? keyPropertyName,
		bool keyPropertyAlreadyIndexed,
		bool hasGlobalKeyIndex,
		string keyTypeName,
		string documentTypeName,
		bool collectionOverloads,
		string? extensionClassName = null,
		bool unwrapNullable = false,
		bool derivedWindows = false,
		List<(IPropertySymbol Property, string IndexName)>? notEqualProperties = null)
	{
		var recorder = $"PreparedNarrowers<{keyTypeName}, {documentTypeName}, TArgs, TChain>";
		var builderType = $"CacheQueryBuilderCombined<TDiscriminator, {recorder}, {keyTypeName}, {documentTypeName}, TResolverChain, TResult>";
		var builderParam = $"this in {builderType} builder";
		var genericParams = "TDiscriminator, TArgs, TChain, TResolverChain, TResult";
		var constraints = $"where TDiscriminator : struct, Prague.Core.TypeSystem.IIndexNarrower, Prague.Core.TypeSystem.ICacheCarrier<{cacheClassName}>\n        where TChain : struct, INarrowerChain<{keyTypeName}, {documentTypeName}, TArgs>\n        where TResolverChain : struct, IResolvers\n        where TArgs : struct";
		var getDisc = $"{builderType}.GetDiscriminator(ref Unsafe.AsRef(in builder))";

		string ReturnType(string narrower)
			=> $"CacheQueryBuilderCombined<TDiscriminator, PreparedNarrowers<{keyTypeName}, {documentTypeName}, TArgs, NarrowerLink<TChain, {narrower}, {keyTypeName}, {documentTypeName}, TArgs>>, {keyTypeName}, {documentTypeName}, TResolverChain, TResult>";

		string Narrower(string name, string indexKeyType)
			=> $"{name}<{keyTypeName}, {documentTypeName}, {indexKeyType}, TArgs>";

		void EmitForward(string summary, string returnType, string methodName, string extraGenericParams, string parameters, string extraConstraints, string useIndexArgs, bool lastResort = false) {
			sb.AppendLine();
			sb.AppendLine($"        /// <summary>{summary}</summary>");
			if (lastResort)
				sb.AppendLine("        [System.Runtime.CompilerServices.OverloadResolutionPriority(-1)]");
			sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
			sb.AppendLine($"        public static {returnType}");
			sb.AppendLine($"            {methodName}<{genericParams}{extraGenericParams}>({builderParam}{parameters})");
			sb.AppendLine($"        {constraints}{extraConstraints}");
			sb.AppendLine($"            => builder.UseIndex({useIndexArgs});");
		}

		sb.AppendLine();
		sb.AppendLine($"    /// <summary>Prepared-query extension methods for {cacheClassName}: the build-once / execute-on-demand twins of the eager With… methods. Bind on <c>Prepare()</c> / <c>Prepare&lt;TArgs&gt;()</c> builders and inside their <c>Or</c> / <c>If</c> branches.</summary>");
		sb.AppendLine($"    public static class {extensionClassName ?? cacheClassName + "PreparedQueryExtensions"}");
		sb.AppendLine("    {");

		// Helper: emit the prepared With family for one unique / many index (bound, selector, multi-value ×3).
		void EmitWithMethods(string methodName, string indexAccess, string propertyType, bool isUnique) {
			var eq = Narrower(isUnique ? "UniqueIndexEq" : "ListIndexEq", propertyType);
			var eqArg = Narrower(isUnique ? "UniqueIndexEqArg" : "ListIndexEqArg", propertyType);
			var @in = Narrower(isUnique ? "UniqueIndexIn" : "ListIndexIn", propertyType);
			var inArg = Narrower(isUnique ? "UniqueIndexInArg" : "ListIndexInArg", propertyType);
			var index = $"{getDisc}.Cache.{indexAccess}";

			EmitForward($"{methodName}: value bound at build time.", ReturnType(eq), methodName, "",
				$", {propertyType} value", "", $"{index}, value");
			EmitForward($"{methodName}: value selected from the execution arguments (use a static lambda).", ReturnType(eqArg), methodName, "",
				$", System.Func<TArgs, {propertyType}> selector", "", $"{index}, selector");
			EmitForward($"{methodName}: membership in a value set bound at build time. An empty set yields no rows.", ReturnType(@in), methodName, "",
				$", System.ReadOnlyMemory<{propertyType}> values", "", $"{index}, values");
			EmitForward($"{methodName}: membership in an array of values bound at build time. An empty array yields no rows.", ReturnType(@in), methodName, "",
				$", {propertyType}[] values", "", $"{index}, values");
			EmitForward($"{methodName}: membership in a value set selected from the execution arguments (use a static lambda).", ReturnType(inArg), methodName, "",
				$", System.Func<TArgs, System.ReadOnlyMemory<{propertyType}>> selector", "", $"{index}, selector");
			// The collection overload is the overload of last resort (negative priority), so an argument that
			// already binds the array or memory overload keeps that binding.
			if (collectionOverloads) {
				var emptyCollection = isUnique ? "An empty collection yields no rows." : "An empty collection adds no narrowing.";
				EmitForward($"{methodName}: membership in a collection of values bound at build time (a List, a HashSet, any collection that knows its count). The values are copied at this call, so later changes to the collection do not reach the query. {emptyCollection}", ReturnType(@in), methodName, "",
					$", System.Collections.Generic.IReadOnlyCollection<{propertyType}> values", "", $"{index}, values", lastResort: true);
			}
		}

		void EmitKeySetMethod(string methodName, string indexName, string summary)
			=> EmitForward(summary, ReturnType($"KeySetNarrower<{keyTypeName}, {documentTypeName}, TArgs>"), methodName, "", "", "", $"{getDisc}.Cache.{indexName}");

		// Indexed properties
		foreach (var indexed in indexedProperties) {
			var prop = indexed.Property;
			var indexType = indexed.IndexType;
			var indexName = indexed.IndexName;
			// A derived index over a nullable member is keyed by the underlying type: null rows are not in it.
			var propertyType = (unwrapNullable ? UnwrapNullable(prop.Type) : prop.Type).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
			var methodName = $"With{indexed.CustomIndexName ?? prop.Name}";

			if (indexType == "Many" && IsCollectionType(prop.Type, out var withElementType)) {
				// Collection Many: query by a single ELEMENT against the symmetric index's forward half.
				EmitWithMethods(methodName, $"{indexName}.Forward",
					withElementType!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), isUnique: false);
			} else if (indexType == "Unique" || indexType == "Many") {
				EmitWithMethods(methodName, indexName, propertyType, indexType == "Unique");
			} else if (indexType == "Range") {
				var rangeConstraint = $"\n        where TQueryBuilder : struct, IRangeQueryBuilder<{propertyType}>";
				EmitForward($"{methodName}: range bounds fixed at build time, e.g. <c>rb =&gt; rb.Gte(10).Lt(20)</c>.",
					ReturnType($"{(derivedWindows ? "DerivedRangeNarrower" : "RangeNarrower")}<{keyTypeName}, {documentTypeName}, {propertyType}, TQueryBuilder, TArgs>"), methodName, ", TQueryBuilder",
					$", System.Func<RangeQueryBuilder<{propertyType}>, TQueryBuilder> rangeBuilder", rangeConstraint,
					$"{getDisc}.Cache.{(derivedWindows ? indexName + "For(rangeBuilder)" : indexName)}, rangeBuilder");
				EmitForward($"{methodName}: range bounds taken from the execution arguments, <c>(rb, args) =&gt; rb.Gte(args.Min)</c> (use a static lambda).",
					ReturnType($"RangeArgNarrower<{keyTypeName}, {documentTypeName}, {propertyType}, TQueryBuilder, TArgs>"), methodName, ", TQueryBuilder",
					$", System.Func<RangeQueryBuilder<{propertyType}>, TArgs, TQueryBuilder> rangeBuilder", rangeConstraint,
					$"{getDisc}.Cache.{indexName}, rangeBuilder");
				// Optional bounds: "from and/or to" in one step, a null bound is the open side, both null is no
				// narrowing. The hand-written UseIndex picks the value-type / reference-type narrower by constraint;
				// the emitted return type has to name it, so the property type decides here.
				var optionalArg = prop.Type.IsValueType ? "RangeOptionalArgNarrower" : "RangeOptionalRefArgNarrower";
				EmitForward($"{methodName}: optional range bounds taken from the execution arguments (use static lambdas); a <c>null</c> bound is the open side, both <c>null</c> is no narrowing.",
					ReturnType(Narrower(optionalArg, propertyType)), methodName, "",
					$", System.Func<TArgs, {propertyType}?> from, System.Func<TArgs, {propertyType}?> to, bool fromInclusive = true, bool toInclusive = true", "",
					$"{getDisc}.Cache.{indexName}, from, to, fromInclusive, toInclusive");
				EmitForward($"{methodName}: optional range bounds fixed at build time; a <c>null</c> bound is the open side, both <c>null</c> is no narrowing.",
					ReturnType(Narrower("RangeOptionalNarrower", propertyType)), methodName, "",
					$", {propertyType}? from, {propertyType}? to, bool fromInclusive = true, bool toInclusive = true", "",
					$"{getDisc}.Cache.{indexName}, from, to, fromInclusive, toInclusive");
			}
		}

		// Foreign key indexes (keyed by the FK property's raw type, usable as a plain filter — as eager).
		foreach (var fkIndex in foreignKeyIndexes) {
			if (fkIndex.IndexType != "Unique" && fkIndex.IndexType != "Many")
				continue;
			var propertyType = ForeignKeyIndexKeyTypeName(fkIndex.Property);
			EmitWithMethods($"With{fkIndex.Property.Name}", fkIndex.IndexName, propertyType, fkIndex.IndexType == "Unique");
		}

		// Key-set indexes: has-value / has-not-value / value / no-value
		foreach (var hvIndex in hasValueIndexProperties)
			EmitKeySetMethod($"With{hvIndex.Property.Name}", hvIndex.IndexName, $"Filters to only include items where {hvIndex.Property.Name} has a value.");
		foreach (var notEqual in notEqualProperties ?? new())
			EmitForward($"Filters to the items whose {notEqual.Property.Name} is not <paramref name=\"value\" /> (null included); pass a constant.",
				ReturnType($"KeySetNarrower<{keyTypeName}, {documentTypeName}, TArgs>"), $"Without{notEqual.Property.Name}", "",
				$", {UnwrapNullable(notEqual.Property.Type).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)} value", "",
				$"{getDisc}.Cache.{notEqual.IndexName}(value)");
		foreach (var hvnIndex in hasNotValueIndexProperties)
			EmitKeySetMethod($"Without{hvnIndex.Property.Name}", hvnIndex.IndexName, $"Filters to only include items where {hvnIndex.Property.Name} is null.");
		foreach (var vIndex in valueIndexProperties) {
			var vMethodName = vIndex.IndexName.EndsWith("Index")
				? $"With{vIndex.IndexName.Substring(0, vIndex.IndexName.Length - 5)}"
				: $"With{vIndex.IndexName}";
			EmitKeySetMethod(vMethodName, vIndex.IndexName, $"Filters to the items in the {vIndex.IndexName} key set.");
		}
		foreach (var nvIndex in noValueIndexProperties) {
			var nvMethodName = nvIndex.IndexName.EndsWith("Index")
				? $"With{nvIndex.IndexName.Substring(0, nvIndex.IndexName.Length - 5)}"
				: $"With{nvIndex.IndexName}";
			EmitKeySetMethod(nvMethodName, nvIndex.IndexName, $"Filters to the items in the {nvIndex.IndexName} key set.");
		}

		// WithKey methods (primary key index is a CacheKeyValueIndex → unique narrowers)
		if (!hasKeyProperty)
			EmitWithMethods("WithKey", "Cache.KeyIndex", keyTypeName, isUnique: true);
		if (keyPropertyName != null && keyPropertyName != "Key" && !keyPropertyAlreadyIndexed)
			EmitWithMethods($"With{keyPropertyName}", "Cache.KeyIndex", keyTypeName, isUnique: true);

		// UpdatedAfter methods over the key's unfiltered global last-update index
		if (hasGlobalKeyIndex) {
			var index = $"{getDisc}.Cache._keyGlobalIndex!";
			foreach (var (timeType, label) in new[] { ("long", "unix ms"), ("System.DateTime", "DateTime"), ("System.DateTimeOffset", "DateTimeOffset") }) {
				EmitForward($"Rows updated strictly after <paramref name=\"updatedAfter\" /> ({label}), bound at build time.",
					ReturnType($"GlobalLastUpdatedAfter<{keyTypeName}, {documentTypeName}, {timeType}, TArgs>"), "UpdatedAfter", "",
					$", {timeType} updatedAfter", "", $"{index}, updatedAfter");
				EmitForward($"Rows updated after <paramref name=\"updatedAfter\" /> up to and including <paramref name=\"updatedUntilInclusive\" /> ({label}), bound at build time.",
					ReturnType($"GlobalLastUpdatedBetween<{keyTypeName}, {documentTypeName}, {timeType}, TArgs>"), "UpdatedAfter", "",
					$", {timeType} updatedAfter, {timeType} updatedUntilInclusive", "", $"{index}, updatedAfter, updatedUntilInclusive");
			}
			EmitForward("Rows updated strictly after a unix-ms instant selected from the execution arguments (use a static lambda).",
				ReturnType($"GlobalLastUpdatedAfterArg<{keyTypeName}, {documentTypeName}, TArgs>"), "UpdatedAfter", "",
				", System.Func<TArgs, long> updatedAfter", "", $"{index}, updatedAfter");
			EmitForward("Rows updated within a unix-ms window (exclusive start, inclusive end) selected from the execution arguments (use static lambdas).",
				ReturnType($"GlobalLastUpdatedBetweenArg<{keyTypeName}, {documentTypeName}, TArgs>"), "UpdatedAfter", "",
				", System.Func<TArgs, long> updatedAfter, System.Func<TArgs, long> updatedUntilInclusive", "", $"{index}, updatedAfter, updatedUntilInclusive");
		}

		sb.AppendLine("    }");
	}

	/// <summary>
	///   The result row of a <c>CountJoinWith{T}</c> at <paramref name="level" />: the current row plus a
	///   <c>JoinCount&lt;T&gt;</c> slot over the counted type.
	/// </summary>
	private static string CountJoinResultType(int level, string documentTypeName, string countedTypeName)
		=> level == 0
			? $"JoinResult<{documentTypeName}, JoinCount<{countedTypeName}>>"
			: $"JoinResult<{documentTypeName}, {string.Join(", ", Enumerable.Range(1, level).Select(i => $"T{i}"))}, JoinCount<{countedTypeName}>>";

	/// <summary>
	/// Emits the three filter flavors (no-filter, filter, filter + arg) for a single
	/// JoinWith/InnerJoinWith direction. The underlying join extension already exposes all
	/// three via the resolver's TFilter strategy struct (NoFilter / JoinFilter /
	/// JoinFilterWithArg); these wrappers forward to it, threading an optional user filter
	/// lambda (and TArg user-state) onto the joined-in right side. The filter callback
	/// receives the non-executable paired builder (<paramref name="nonExec"/>), on which the
	/// codegen WithXxx / UseIndex extensions are callable.
	/// </summary>
	private static void EmitFkJoinWithOverloads(
		StringBuilder sb,
		string summary,
		string methodName,
		string methodGenericParams,
		string builderParam,
		string constraints,
		string getCacheCode,
		string keyTypeName,
		string documentTypeName,
		string resultType,
		string nonExec,
		Func<string, string> resolverFor,
		string delegateName,
		string baseDelegateArgs) {
		string ReturnType(string strategy)
			=> $"CacheQueryBuilderCombined<TDiscriminator, TExecutor, {keyTypeName}, {documentTypeName}, Resolvers<TResolverChain, {resolverFor(strategy)}>, {resultType}>";

		// (a) no filter
		sb.AppendLine();
		sb.AppendLine($"        /// <summary>{summary}</summary>");
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine($"        public static {ReturnType($"NoFilter<{nonExec}>")}");
		sb.AppendLine($"            {methodName}<{methodGenericParams}>({builderParam})");
		sb.AppendLine($"        {constraints}");
		sb.AppendLine("        {");
		sb.AppendLine($"            var cache = {getCacheCode};");
		sb.AppendLine($"            return Unsafe.AsRef(in builder).{delegateName}({baseDelegateArgs});");
		sb.AppendLine("        }");

		// The filtered forms take an eager callback, so they bind on live (eager) queries only; a prepared query
		// gets the twin (d) below.
		var liveConstraints = constraints.Replace("IBaseJoinable,", "IBaseJoinable, Prague.Core.TypeSystem.ILiveQuery,");

		// (b) filter
		sb.AppendLine();
		sb.AppendLine($"        /// <summary>{summary} Narrows the joined-in right side via the filter callback.</summary>");
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine($"        public static {ReturnType($"JoinFilter<{nonExec}>")}");
		sb.AppendLine($"            {methodName}<{methodGenericParams}>({builderParam}, Func<{nonExec}, {nonExec}> filter)");
		sb.AppendLine($"        {liveConstraints}");
		sb.AppendLine("        {");
		sb.AppendLine($"            var cache = {getCacheCode};");
		sb.AppendLine($"            return Unsafe.AsRef(in builder).{delegateName}({baseDelegateArgs}, filter);");
		sb.AppendLine("        }");

		// (c) filter + arg
		sb.AppendLine();
		sb.AppendLine($"        /// <summary>{summary} Narrows the joined-in right side via the filter callback with a user-state argument.</summary>");
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine($"        public static {ReturnType($"JoinFilterWithArg<{nonExec}, TArg>")}");
		sb.AppendLine($"            {methodName}<{methodGenericParams}, TArg>({builderParam}, Func<{nonExec}, TArg, {nonExec}> filter, TArg arg)");
		sb.AppendLine($"        {liveConstraints}");
		sb.AppendLine("        {");
		sb.AppendLine($"            var cache = {getCacheCode};");
		sb.AppendLine($"            return Unsafe.AsRef(in builder).{delegateName}({baseDelegateArgs}, filter, arg);");
		sb.AppendLine("        }");

		EmitPreparedFkJoinWithOverload(sb, summary, methodName, methodGenericParams, builderParam, constraints, getCacheCode,
			keyTypeName, documentTypeName, nonExec, ReturnType($"JoinFilter<{nonExec}>"), delegateName, baseDelegateArgs);
	}

	/// <summary>The type arguments of a generic type name. A comma inside a nested generic, a tuple or an array rank does not split.</summary>
	private static List<string> TopLevelTypeArguments(string type) {
		var result = new List<string>();
		var open = type.IndexOf('<');
		if (open < 0 || !type.EndsWith(">", StringComparison.Ordinal))
			return result;
		var depth = 0;
		var from = open + 1;
		for (var i = from; i < type.Length - 1; i++) {
			switch (type[i]) {
				case '<' or '(' or '[':
					depth++;
					break;
				case '>' or ')' or ']':
					depth--;
					break;
				case ',' when depth == 0:
					result.Add(type.Substring(from, i - from).Trim());
					from = i + 1;
					break;
			}
		}
		result.Add(type.Substring(from, type.Length - 1 - from).Trim());
		return result;
	}

	/// <summary>
	///   (d) The prepared twin of a filtered <c>JoinWith{T}</c>: on a <c>Prepare()</c> builder the callback gets the
	///   right cache's prepared builder, with the query's <c>TArgs</c>, so it narrows the right side exactly as the
	///   main chain narrows the left — bound values, <c>Func&lt;TArgs, …&gt;</c> selectors, <c>Where((v, in a) =&gt; …)</c>,
	///   <c>Or</c> / <c>If</c> / <c>Match</c>. It runs once, here, and records a chain; the join replays it per
	///   execution with that execution's arguments (<c>PreparedJoinFilter</c>), through the same resolver the eager
	///   form builds. The right cache, key and value are read back from the eager builder type this generator
	///   wrote, and the right cache instance from the join's own arguments.
	/// </summary>
	private static void EmitPreparedFkJoinWithOverload(
		StringBuilder sb,
		string summary,
		string methodName,
		string methodGenericParams,
		string builderParam,
		string constraints,
		string getCacheCode,
		string keyTypeName,
		string documentTypeName,
		string nonExec,
		string eagerReturnType,
		string delegateName,
		string baseDelegateArgs) {
		// The eager filter builder is CacheQueryBuilderCombined<NonExecutableQuery<TRightCache>, Paired…, TRightKey,
		// TRightValue, Resolvers<…>, TRightValue>, as this generator wrote it: split its arguments at depth 0.
		var builderArgs = TopLevelTypeArguments(nonExec);
		const string NonExecPrefix = "Prague.Core.TypeSystem.NonExecutableQuery<";
		if (builderArgs.Count != 6 || !builderArgs[0].StartsWith(NonExecPrefix, StringComparison.Ordinal))
			return;
		var rightCache = builderArgs[0].Substring(NonExecPrefix.Length, builderArgs[0].Length - NonExecPrefix.Length - 1);
		var rightKey = builderArgs[2];
		var rightValue = builderArgs[3];

		const string CarrierMarker = "ICacheCarrier<";
		var carrierAt = constraints.IndexOf(CarrierMarker, StringComparison.Ordinal);
		if (carrierAt < 0)
			return;
		var cacheClass = constraints.Substring(carrierAt + CarrierMarker.Length);
		cacheClass = cacheClass.Substring(0, cacheClass.IndexOf('>'));
		var rightCacheInstance = baseDelegateArgs.Split([", "], StringSplitOptions.None)
			.FirstOrDefault(a => a.StartsWith("cache.", StringComparison.Ordinal) && a.EndsWith("!", StringComparison.Ordinal));
		if (rightCacheInstance is null)
			return;

		string Prepared(string text)
			=> text.Replace("TDiscriminator, TExecutor,",
				$"Prague.Core.TypeSystem.PreparedQueryDiscriminator<{cacheClass}>, PreparedNarrowers<{keyTypeName}, {documentTypeName}, TArgs, TChain>,");
		string RightBuilder(string chain)
			=> $"CacheQueryBuilderCombined<Prague.Core.TypeSystem.PreparedConditionalBranch<{rightCache}>, PreparedNarrowers<{rightKey}, {rightValue}, TArgs, {chain}>, " +
			   $"{rightKey}, {rightValue}, Resolvers<BaseResolver<{rightKey}, {rightValue}>>, {rightValue}>";

		var genericParams = methodGenericParams.Replace("TDiscriminator, TExecutor, ", "") + ", TArgs, TChain, TFilterChain";
		var seed = RightBuilder($"EmptyNarrowers<{rightKey}, {rightValue}, TArgs>");

		sb.AppendLine();
		sb.AppendLine($"        /// <summary>{summary} Narrows the joined-in right side with a prepared callback: the query arguments flow into it, and it runs once, at build.</summary>");
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine($"        public static {Prepared(eagerReturnType)}");
		sb.AppendLine($"            {methodName}<{genericParams}>({Prepared(builderParam)}, Func<{seed}, {RightBuilder("TFilterChain")}> filter)");
		sb.AppendLine("        where TArgs : struct");
		sb.AppendLine($"        where TChain : struct, INarrowerChain<{keyTypeName}, {documentTypeName}, TArgs>");
		sb.AppendLine($"        where TFilterChain : struct, INarrowerChain<{rightKey}, {rightValue}, TArgs>");
		sb.AppendLine("        where TResolverChain : struct, IResolvers");
		sb.AppendLine("        {");
		sb.AppendLine($"            var cache = {Prepared(getCacheCode)};");
		sb.AppendLine($"            var recorded = PreparedJoinFilters.Record({rightCacheInstance}, filter);");
		sb.AppendLine($"            return Unsafe.AsRef(in builder).{delegateName}({baseDelegateArgs}, recorded.Apply);");
		sb.AppendLine("        }");
	}

	/// <summary>
	/// Emits the <c>Sort</c>/<c>SortBounded</c> twin of a single JoinWith/InnerJoinWith direction.
	/// A sorted builder carries <c>SortedQuery&lt;TInner&gt;</c> as its discriminator, which is
	/// <c>IBaseJoinable</c> but not <c>ICacheCarrier</c>, so the regular overload cannot bind and the
	/// cache is reached one hop deeper (<c>disc.Inner.Cache</c>). Outer and no-filter only — the
	/// filter flavors and <c>InnerJoinWith</c> are intentionally not emitted for the sorted shape.
	/// </summary>
	private static void EmitFkSortedJoinWithOverload(
		StringBuilder sb,
		string summary,
		string methodName,
		string methodGenericParamsSorted,
		string builderParamSorted,
		string constraintsSorted,
		string getCacheCodeSorted,
		string keyTypeName,
		string documentTypeName,
		string resultType,
		string nonExec,
		Func<string, string> resolverFor,
		string delegateName,
		string baseDelegateArgs) {
		var returnType = $"CacheQueryBuilderCombined<Prague.Core.TypeSystem.SortedQuery<TInner>, TExecutor, {keyTypeName}, {documentTypeName}, Resolvers<TResolverChain, {resolverFor($"NoFilter<{nonExec}>")}>, {resultType}>";

		sb.AppendLine();
		sb.AppendLine($"        /// <summary>{summary}</summary>");
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine($"        public static {returnType}");
		sb.AppendLine($"            {methodName}<{methodGenericParamsSorted}>({builderParamSorted})");
		sb.AppendLine($"        {constraintsSorted}");
		sb.AppendLine("        {");
		sb.AppendLine($"            var cache = {getCacheCodeSorted};");
		sb.AppendLine($"            return Unsafe.AsRef(in builder).{delegateName}({baseDelegateArgs});");
		sb.AppendLine("        }");
	}

	/// <summary>
	/// Emits a single nested-continuation overload of a reverse one-to-many <c>JoinWith{TOther}</c> /
	/// <c>InnerJoinWith{TOther}</c>. The continuation receives a fresh query builder rooted at the TOther
	/// cache and returns it with an inner join applied; the result nests as
	/// <c>JoinResult&lt;TThis, QueryResults&lt;TInnerResult&gt;&gt;</c>. Forwards to the runtime nested
	/// <c>JoinMany</c> / <c>InnerJoinMany</c> overload; the inner builder's
	/// TInnerDisc/TInnerExec/TInnerChain/TInnerResult are inferred from the continuation.
	/// </summary>
	private static void EmitFkNestedJoinWithOverload(
		StringBuilder sb,
		string summary,
		string methodName,
		string methodGenericParams,
		string builderParam,
		string constraints,
		string getCacheCode,
		string keyTypeName,
		string documentTypeName,
		string otherCacheClassFqn,
		string otherKeyTypeName,
		string otherTypeFullName,
		string nestedResultType,
		string delegateName,
		string baseDelegateArgs) {

		// Seed discriminator is the TOther WRAPPER (ExecutableQuery<TOtherCache>) — not the raw
		// InMemoryDataCache — so TOther's own JoinWith FK sugar (which needs ICacheCarrier<TOtherCache>)
		// is callable inside the continuation. The runtime JoinMany seed is generic over TRightCache,
		// so the same overload accepts this wrapper seed.
		var seedBuilder = $"CacheQueryBuilderCombined<Prague.Core.TypeSystem.ExecutableQuery<{otherCacheClassFqn}>, CacheQueryBuilderCoreCombined<{otherKeyTypeName}, {otherTypeFullName}>, {otherKeyTypeName}, {otherTypeFullName}, Resolvers<BaseResolver<{otherKeyTypeName}, {otherTypeFullName}>>, {otherTypeFullName}>";
		var nestedBuilder = $"CacheQueryBuilderCombined<TInnerDisc, TInnerExec, {otherKeyTypeName}, {otherTypeFullName}, TInnerChain, TInnerResult>";
		var resolver = $"JoinManyNestedResolver<{keyTypeName}, {documentTypeName}, {otherCacheClassFqn}, {otherKeyTypeName}, {otherTypeFullName}, TInnerDisc, TInnerExec, TInnerChain, TInnerResult>";
		var returnType = $"CacheQueryBuilderCombined<TDiscriminator, TExecutor, {keyTypeName}, {documentTypeName}, Resolvers<TResolverChain, {resolver}>, {nestedResultType}>";
		var nestedConstraints = $"{constraints}\n        where TInnerDisc : struct\n        where TInnerExec : struct, ICandidatesExecutor<{otherKeyTypeName}, {otherTypeFullName}>\n        where TInnerChain : struct, IResolvers\n        where TInnerResult : struct, IJoinResult<{otherTypeFullName}>";

		sb.AppendLine();
		sb.AppendLine($"        /// <summary>{summary}</summary>");
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine($"        public static {returnType}");
		sb.AppendLine($"            {methodName}<{methodGenericParams}, TInnerDisc, TInnerExec, TInnerChain, TInnerResult>({builderParam}, Func<{seedBuilder}, {nestedBuilder}> nested)");
		sb.AppendLine($"        {nestedConstraints}");
		sb.AppendLine("        {");
		sb.AppendLine($"            var cache = {getCacheCode};");
		sb.AppendLine($"            return Unsafe.AsRef(in builder).{delegateName}({baseDelegateArgs}, nested);");
		sb.AppendLine("        }");
	}

	/// <summary>
	/// Generates the cache interface implementation methods (AddOrUpdate, Remove, TryGet).
	/// </summary>
	private static void GenerateCacheInterfaceMethods(StringBuilder sb, CacheGenerationContext ctx) {
		var documentTypeName = ctx.DocumentTypeName;
		var keyTypeName = ctx.KeyTypeName;
		var keyPropertyName = ctx.KeyPropertyName;

		if (ctx.IsReadOnly) {
			GenerateReadOnlyCacheInterfaceMethods(sb, documentTypeName, keyTypeName, keyPropertyName);
			return;
		}

		// AddOrUpdate overloads
		sb.AppendLine();
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine($"        public void AddOrUpdate({documentTypeName} document)");
		sb.AppendLine("            => AddOrUpdate(document, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());");

		sb.AppendLine();
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine($"        public void AddOrUpdate({documentTypeName} document, long timestamp)");
		if (keyPropertyName != null)
			sb.AppendLine($"            => Cache.AddOrUpdate(document.{keyPropertyName}, document, timestamp);");
		else
			sb.AppendLine("            => Cache.AddOrUpdate(document.GetKey(), document, timestamp);");

		sb.AppendLine();
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine($"        public bool AddOrUpdate({documentTypeName} document, out {documentTypeName} oldDocument)");
		sb.AppendLine(
			"            => AddOrUpdate(document, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out oldDocument);");

		sb.AppendLine();
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine(
			$"        public bool AddOrUpdate({documentTypeName} document, long timestamp, out {documentTypeName} oldDocument)");
		if (keyPropertyName != null)
			sb.AppendLine(
				$"            => Cache.AddOrUpdate(document.{keyPropertyName}, document, timestamp, out oldDocument);");
		else
			sb.AppendLine("            => Cache.AddOrUpdate(document.GetKey(), document, timestamp, out oldDocument);");

		GenerateOnWriteAddOrUpdateMethods(sb, documentTypeName, keyTypeName, keyPropertyName);

		// Remove overloads
		sb.AppendLine();
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine($"        public void Remove({keyTypeName} key, long timestamp)");
		sb.AppendLine("            => Cache.Remove(key, timestamp);");

		sb.AppendLine();
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine($"        public void Remove({keyTypeName} key)");
		sb.AppendLine("            => Cache.Remove(key, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());");

		sb.AppendLine();
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine($"        public bool Remove({keyTypeName} key, long timestamp, out {documentTypeName} value)");
		sb.AppendLine("            => Cache.Remove(key, timestamp, out value);");

		sb.AppendLine();
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine($"        public bool Remove({keyTypeName} key, out {documentTypeName} value)");
		sb.AppendLine("            => Cache.Remove(key, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out value);");

		// TryGet
		sb.AppendLine();
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine(
			$"        public bool TryGet({keyTypeName} key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out {documentTypeName} document)");
		sb.AppendLine("            => Cache.TryGet(key, out document);");
	}

	/// <summary>
	/// The <c>[PragueReadOnly]</c> form of <see cref="GenerateCacheInterfaceMethods"/>: the six
	/// <c>IDataCache&lt;TKey, TValue&gt;</c> write members are implemented explicitly, so the Kafka consumer (which
	/// calls them through its <c>TCacheEntity : IDataCache&lt;TKey, TValue&gt;</c> constraint) still fills the cache,
	/// while the cache type itself exposes no <c>AddOrUpdate</c> or <c>Remove</c>. The non-interface overloads
	/// (<c>Remove(key)</c>, <c>Remove(key, out value)</c> and the on-write <c>AddOrUpdate</c> family) are not emitted.
	/// </summary>
	private static void GenerateReadOnlyCacheInterfaceMethods(StringBuilder sb, string documentTypeName, string keyTypeName,
		string? keyPropertyName) {
		var keyOf = keyPropertyName != null ? "document." + keyPropertyName : "document.GetKey()";
		var iface = $"Prague.Core.IDataCache<{keyTypeName}, {documentTypeName}>";

		sb.AppendLine();
		sb.AppendLine($"        void {iface}.AddOrUpdate({documentTypeName} document)");
		sb.AppendLine($"            => Cache.AddOrUpdate({keyOf}, document, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());");
		sb.AppendLine();
		sb.AppendLine($"        void {iface}.AddOrUpdate({documentTypeName} document, long timestamp)");
		sb.AppendLine($"            => Cache.AddOrUpdate({keyOf}, document, timestamp);");
		sb.AppendLine();
		sb.AppendLine($"        bool {iface}.AddOrUpdate({documentTypeName} document, out {documentTypeName}? oldDocument)");
		sb.AppendLine($"            => Cache.AddOrUpdate({keyOf}, document, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out oldDocument);");
		sb.AppendLine();
		sb.AppendLine($"        bool {iface}.AddOrUpdate({documentTypeName} document, long timestamp, out {documentTypeName}? oldDocument)");
		sb.AppendLine($"            => Cache.AddOrUpdate({keyOf}, document, timestamp, out oldDocument);");
		sb.AppendLine();
		sb.AppendLine($"        void {iface}.Remove({keyTypeName} key, long timestamp)");
		sb.AppendLine("            => Cache.Remove(key, timestamp);");
		sb.AppendLine();
		sb.AppendLine($"        bool {iface}.Remove({keyTypeName} key, long timestamp, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out {documentTypeName} value)");
		sb.AppendLine("            => Cache.Remove(key, timestamp, out value);");

		sb.AppendLine();
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine(
			$"        public bool TryGet({keyTypeName} key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out {documentTypeName} document)");
		sb.AppendLine("            => Cache.TryGet(key, out document);");
	}

	/// <summary>
	/// Generates the AddOrUpdate overloads that take an on-write callback. Every overload routes through the core
	/// <c>AddOrUpdate&lt;TState&gt;</c> with a static wrapper that runs the user callback and then re-reads the key,
	/// still under the store's bucket lock: a callback that changed the key throws before anything is written.
	/// </summary>
	private static void GenerateOnWriteAddOrUpdateMethods(StringBuilder sb, string documentTypeName, string keyTypeName,
		string? keyPropertyName) {
		var keyOf = keyPropertyName != null ? "." + keyPropertyName : ".GetKey()";
		var onWrite = $"System.Action<{documentTypeName}, {documentTypeName}?>";
		var onWriteState = $"System.Action<{documentTypeName}, {documentTypeName}?, TState>";
		var keyGuard =
			$"if (!System.Collections.Generic.EqualityComparer<{keyTypeName}>.Default.Equals(next{keyOf}, s.Key)) ThrowOnWriteKeyChanged();";

		sb.AppendLine();
		sb.AppendLine("        /// <summary>");
		sb.AppendLine("        /// Adds or updates a document; when the write goes ahead, <paramref name=\"onWrite\"/> mutates the incoming");
		sb.AppendLine("        /// document first. It runs at most once, under the store lock, after the equality check: on an add with the");
		sb.AppendLine("        /// resident argument <c>null</c>, on an update with the resident document, never when the document is");
		sb.AppendLine("        /// cache-equal to the resident one. Mutate only the incoming document; changing its key throws");
		sb.AppendLine("        /// <see cref=\"System.InvalidOperationException\"/> and leaves the cache unchanged. Do not touch the cache from it.");
		sb.AppendLine("        /// Returns whether the document was written.");
		sb.AppendLine("        /// </summary>");
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine($"        public bool AddOrUpdate({documentTypeName} document, {onWrite} onWrite)");
		sb.AppendLine("            => AddOrUpdate(document, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), onWrite, out _);");

		sb.AppendLine();
		sb.AppendLine("        /// <summary>The on-write <c>AddOrUpdate</c>; see the overload without a timestamp for the callback contract.</summary>");
		sb.AppendLine($"        public bool AddOrUpdate({documentTypeName} document, long timestamp, {onWrite} onWrite, out {documentTypeName}? oldDocument) {{");
		sb.AppendLine("            System.ArgumentNullException.ThrowIfNull(onWrite);");
		sb.AppendLine($"            var key = document{keyOf};");
		sb.AppendLine("            return Cache.AddOrUpdate(key, document, timestamp, (Key: key, OnWrite: onWrite),");
		sb.AppendLine($"                static (next, current, s) => {{ s.OnWrite(next, current); {keyGuard} }}, out oldDocument);");
		sb.AppendLine("        }");

		sb.AppendLine();
		sb.AppendLine("        /// <summary>The on-write <c>AddOrUpdate</c>; see the overload without a timestamp for the callback contract.</summary>");
		sb.AppendLine("        /// <remarks><paramref name=\"state\"/> is passed to a static <paramref name=\"onWrite\"/>, so no closure is allocated.</remarks>");
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine($"        public bool AddOrUpdate<TState>({documentTypeName} document, TState state, {onWriteState} onWrite)");
		sb.AppendLine("            => AddOrUpdate(document, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), state, onWrite, out _);");

		sb.AppendLine();
		sb.AppendLine("        /// <summary>The on-write <c>AddOrUpdate</c>; see the overload without a timestamp for the callback contract.</summary>");
		sb.AppendLine($"        public bool AddOrUpdate<TState>({documentTypeName} document, long timestamp, TState state, {onWriteState} onWrite, out {documentTypeName}? oldDocument) {{");
		sb.AppendLine("            System.ArgumentNullException.ThrowIfNull(onWrite);");
		sb.AppendLine($"            var key = document{keyOf};");
		sb.AppendLine("            return Cache.AddOrUpdate(key, document, timestamp, (Key: key, OnWrite: onWrite, State: state),");
		sb.AppendLine($"                static (next, current, s) => {{ s.OnWrite(next, current, s.State); {keyGuard} }}, out oldDocument);");
		sb.AppendLine("        }");

		sb.AppendLine();
		sb.AppendLine("        [System.Diagnostics.CodeAnalysis.DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]");
		sb.AppendLine("        private static void ThrowOnWriteKeyChanged()");
		sb.AppendLine("            => throw new System.InvalidOperationException(\"An AddOrUpdate onWrite callback changed the document's key; nothing was written.\");");
	}

	/// <summary>
	/// Generates the Query() method that returns the Combined builder.
	/// </summary>
	private static void GenerateQueryMethods(StringBuilder sb, string keyTypeName, string documentTypeName, string cacheClassName, string newBuilderType) {
		// Generate Query() method that returns the Combined builder
		var combinedBuilderType = $"CacheQueryBuilderCombined<Prague.Core.TypeSystem.ExecutableQuery<{cacheClassName}>, CacheQueryBuilderCoreCombined<{keyTypeName}, {documentTypeName}>, {keyTypeName}, {documentTypeName}, Resolvers<BaseResolver<{keyTypeName}, {documentTypeName}>>, {documentTypeName}>";
		sb.AppendLine();
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine($"        public {combinedBuilderType} Query() =>");
		sb.AppendLine($"            new(new Prague.Core.TypeSystem.ExecutableQuery<{cacheClassName}>(this),");
		sb.AppendLine($"                new CacheQueryBuilderCoreCombined<{keyTypeName}, {documentTypeName}>(Cache),");
		sb.AppendLine($"                new Resolvers<BaseResolver<{keyTypeName}, {documentTypeName}>>(new BaseResolver<{keyTypeName}, {documentTypeName}>()),");
		sb.AppendLine("                0);");

		// Prepare() / Prepare<TArgs>(): the build-once / execute-on-demand builder. The discriminator carries
		// THIS wrapper (not the raw InMemoryDataCache), so the generated prepared WithXxx / JoinWith{T}
		// extensions — scoped by ICacheCarrier<{cacheClassName}> exactly like the eager ones — bind on it,
		// and on the Or / If branch builders that inherit the same carrier.
		string PreparedBuilderType(string args)
			=> $"CacheQueryBuilderCombined<Prague.Core.TypeSystem.PreparedQueryDiscriminator<{cacheClassName}>, PreparedNarrowers<{keyTypeName}, {documentTypeName}, {args}, EmptyNarrowers<{keyTypeName}, {documentTypeName}, {args}>>, {keyTypeName}, {documentTypeName}, Resolvers<BaseResolver<{keyTypeName}, {documentTypeName}>>, {documentTypeName}>";
		sb.AppendLine();
		sb.AppendLine("        /// <summary>Starts a prepared (build-once / execute-on-demand) query whose values are all bound at build time. Terminal is <c>Build()</c>.</summary>");
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine($"        public {PreparedBuilderType("NoArgs")} Prepare() =>");
		sb.AppendLine($"            Cache.Prepare<{cacheClassName}, {keyTypeName}, {documentTypeName}, NoArgs>(this);");
		sb.AppendLine();
		sb.AppendLine("        /// <summary>Starts a prepared query parameterized by <typeparamref name=\"TArgs\" />, supplied on every execution. Terminal is <c>Build()</c>.</summary>");
		sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine($"        public {PreparedBuilderType("TArgs")} Prepare<TArgs>() where TArgs : struct =>");
		sb.AppendLine($"            Cache.Prepare<{cacheClassName}, {keyTypeName}, {documentTypeName}, TArgs>(this);");
	}

	/// <summary>
	/// Generates the static Register method for ICacheRegisterable.
	/// </summary>
	private static void GenerateRegisterMethod(StringBuilder sb, CacheGenerationContext ctx) {
		var cacheClassName = ctx.CacheClassName;
		var documentTypeName = ctx.DocumentTypeName;
		var keyTypeName = ctx.KeyTypeName;
		var keyPropertyName = ctx.KeyPropertyName;

		sb.AppendLine();
		sb.AppendLine("        /// <summary>");
		sb.AppendLine("        /// Creates and registers this cache with the build context.");
		sb.AppendLine("        /// </summary>");
		sb.AppendLine("        static void Prague.Core.ICacheRegisterable<" + cacheClassName + ">.Register(Prague.Core.DataCacheRegistryBuildContext context)");
		sb.AppendLine("        {");
		sb.AppendLine($"            if (context.IsRegistered<{cacheClassName}>()) return;");
		sb.AppendLine();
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
		sb.AppendLine("        }");
	}
}
