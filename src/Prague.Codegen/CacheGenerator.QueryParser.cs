namespace Prague.Codegen;

using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

public partial class CacheGenerator {
	private static void GenerateQueryParserClass(StringBuilder sb, string cacheClassName, INamedTypeSymbol classSymbol,
		string documentTypeName, string keyTypeName) {
		var queryParserClassName = $"{cacheClassName}QueryParser";

		// Get all public properties for the document type
		var properties = classSymbol.GetMembers()
			.OfType<IPropertySymbol>()
			.Where(p => p.DeclaredAccessibility == Accessibility.Public && p.GetMethod != null)
			.ToList();

		// Get indexed properties for the string-query parser. Collection-backed Many indexes are excluded:
		// they are keyed by the element type and live behind the symmetric index's .Forward half, which the
		// scalar string-query path (parse-property-type → UseIndex) cannot express. They remain queryable via
		// the fluent WithXxx API.
		var indexedProps = classSymbol.GetMembers()
			.OfType<IPropertySymbol>()
			.Where(p => p.GetAttributes().Any(a => a.AttributeClass?.Name == "DataCacheIndexAttribute")
			            && !IsCollectionType(p.Type, out _)
			            && !IsIndexedEnumForeignKey(p)) // CACHE052: the index is not emitted
			.ToList();

		sb.AppendLine();
		sb.AppendLine(
			$"    internal sealed class {queryParserClassName} : Prague.Core.IQueryParser<{documentTypeName}> {{");

		// Add cache field
		sb.AppendLine($"        private readonly {cacheClassName} _cache;");
		sb.AppendLine();

		// Generate static QueryableFields list
		sb.AppendLine(
			"        private static readonly System.Collections.Generic.List<Prague.Core.QueryableFieldInfo> _queryableFields = new()");
		sb.AppendLine("        {");
		foreach (var prop in properties) {
			var isIndexed = indexedProps.Any(ip => ip.Name == prop.Name);
			var isComparable = IsBuiltInComparable(prop.Type);
			// Range operations are supported for any comparable type (using index if available, Where clause otherwise)
			var operations = isComparable
				? "Prague.Core.QueryOperations.Equals | Prague.Core.QueryOperations.Range"
				: "Prague.Core.QueryOperations.Equals";
			var typeForTypeof = prop.Type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
			var friendlyTypeName = GetFriendlyTypeName(prop.Type);
			sb.AppendLine(
				$"            new Prague.Core.QueryableFieldInfo(\"{prop.Name}\", typeof({typeForTypeof}), \"{friendlyTypeName}\", {(isIndexed ? "true" : "false")}, {operations}),");
		}

		sb.AppendLine("        };");
		sb.AppendLine();
		sb.AppendLine(
			"        public System.Collections.Generic.IReadOnlyList<Prague.Core.QueryableFieldInfo> QueryableFields => _queryableFields;");
		sb.AppendLine();

		// Add constructor
		sb.AppendLine($"        public {queryParserClassName}({cacheClassName} cache) {{");
		sb.AppendLine("            _cache = cache;");
		sb.AppendLine("        }");

		// Generate property name constants
		sb.AppendLine();
		sb.AppendLine("        // Property name constants for fast lookup");
		foreach (var prop in properties)
			sb.AppendLine($"        private const string {prop.Name}Key = \"{prop.Name.ToLowerInvariant()}\";");

		sb.AppendLine();
		sb.AppendLine("        public Prague.Core.QueryResults<" + documentTypeName +
		              "> StringQuery(string queryString)");
		sb.AppendLine("            => StringQueryInternal(queryString, pooled: false);");
		sb.AppendLine();
		sb.AppendLine("        public Prague.Core.QueryResults<" + documentTypeName +
		              "> StringQueryPooled(string queryString)");
		sb.AppendLine("            => StringQueryInternal(queryString, pooled: true);");
		sb.AppendLine();
		sb.AppendLine("        private Prague.Core.QueryResults<" + documentTypeName +
		              "> StringQueryInternal(string queryString, bool pooled) {");
		sb.AppendLine("            var parser = new Prague.Core.QueryStringParser(queryString.AsSpan());");
		sb.AppendLine("            var builder = _cache.Query();");
		sb.AppendLine("            int from = 0;");
		sb.AppendLine("            int size = 100;");
		sb.AppendLine("            System.ReadOnlySpan<char> sortField = default;");
		sb.AppendLine();
		sb.AppendLine("            while (parser.TryGetNext(out var param)) {");
		sb.AppendLine("                if (param.Field.Equals(\"size\".AsSpan(), System.StringComparison.OrdinalIgnoreCase)) {");
		sb.AppendLine("                    if (int.TryParse(param.Value, out var s)) size = s;");
		sb.AppendLine("                    continue;");
		sb.AppendLine("                }");
		sb.AppendLine("                if (param.Field.Equals(\"from\".AsSpan(), System.StringComparison.OrdinalIgnoreCase)) {");
		sb.AppendLine("                    if (int.TryParse(param.Value, out var f)) from = f;");
		sb.AppendLine("                    continue;");
		sb.AppendLine("                }");
		sb.AppendLine("                if (param.Field.Equals(\"sort\".AsSpan(), System.StringComparison.OrdinalIgnoreCase)) {");
		sb.AppendLine("                    sortField = param.Value;");
		sb.AppendLine("                    continue;");
		sb.AppendLine("                }");
		sb.AppendLine();
		sb.AppendLine("                // Try to use index or apply filter directly");
		sb.AppendLine("                if (!TryApplyParam(ref param, ref builder))");
		sb.AppendLine("                    ApplyFilter(ref param, ref builder);");
		sb.AppendLine("            }");
		sb.AppendLine();
		sb.AppendLine("            // Execute query");
		sb.AppendLine("            var results = pooled ? builder.ExecutePooled() : builder.Execute();");
		sb.AppendLine();
		sb.AppendLine("            // Apply sorting if specified");
		sb.AppendLine("            if (sortField.Length > 0)");
		sb.AppendLine("                results = ApplySort(results, sortField);");
		sb.AppendLine();
		sb.AppendLine("            // Apply pagination");
		sb.AppendLine("            if (size > 0 && from + size < results.Count)");
		sb.AppendLine("                return results.Slice(from, size);");
		sb.AppendLine("            else if (from > 0 && from < results.Count)");
		sb.AppendLine("                return results.Slice(from, results.Count - from);");
		sb.AppendLine();
		sb.AppendLine("            return results;");
		sb.AppendLine("        }");

		// Generate TryApplyParam method for indexed fields
		GenerateTryApplyParam(sb, indexedProps, cacheClassName, documentTypeName, keyTypeName);

		// Generate ApplyFilter method for non-indexed fields
		GenerateApplyFilter(sb, properties, cacheClassName, documentTypeName, keyTypeName);

		// Generate ApplySort method
		GenerateApplySort(sb, properties, documentTypeName);

		sb.AppendLine("    }");
	}

	private static void GenerateTryApplyParam(StringBuilder sb, List<IPropertySymbol> indexedProps, string cacheClassName,
		string documentTypeName, string keyTypeName) {
		sb.AppendLine();
		sb.AppendLine(
			$"        private bool TryApplyParam(ref Prague.Core.QueryParam param, ref Prague.Core.CacheQueryBuilderCombined<Prague.Core.TypeSystem.ExecutableQuery<{cacheClassName}>, Prague.Core.CacheQueryBuilderCoreCombined<{keyTypeName}, {documentTypeName}>, {keyTypeName}, {documentTypeName}, Prague.Core.Resolvers<Prague.Core.BaseResolver<{keyTypeName}, {documentTypeName}>>, {documentTypeName}> builder) {{");

		// Generate field matching using span comparisons
		foreach (var prop in indexedProps) {
			var lowerName = prop.Name.ToLowerInvariant();
			var indexName = $"{prop.Name}Index";
			var propertyType = prop.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
			var indexAttr = prop.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "DataCacheIndexAttribute");

			if (indexAttr == null) continue;

			var indexType = "Many";
			if (indexAttr.ConstructorArguments.Length > 0) {
				var arg = indexAttr.ConstructorArguments[0];
				// Only an enum-typed argument selects the index type; the
				// (int initialCapacity) constructor argument is a plain Int32.
				if (arg.Type?.TypeKind == TypeKind.Enum && arg.Value is int intValue)
					indexType = intValue switch {
						0 => "Unique",
						1 => "Many",
						2 => "Range",
						_ => "Many"
					};
			}

			var parserMethodName = prop.Type.TypeKind == TypeKind.Enum
				? $"TryParseSpan{prop.Name}"
				: $"TryParseSpan{GetSimpleTypeName(propertyType)}";

			sb.AppendLine($"            // Field: {prop.Name}");
			sb.AppendLine($"            if (param.Field.Equals(\"{lowerName}\".AsSpan(), System.StringComparison.OrdinalIgnoreCase)) {{");

			if (indexType == "Range") {
				// Range index - can handle all operators efficiently
				sb.AppendLine("                // Handle range syntax (e.g., 10..100, [10..100], (10..100), [10..100), (10..100])");
				sb.AppendLine("                if (param.IsRange) {");
				sb.AppendLine($"                    if ({parserMethodName}(param.Value, out var rangeStart) && {parserMethodName}(param.RangeEnd, out var rangeEnd)) {{");
				sb.AppendLine("                        if (param.RangeStartInclusive && param.RangeEndInclusive)");
				sb.AppendLine($"                            builder = builder.UseIndex(_cache.{indexName}, static (rb, args) => rb.Gte(args.start).Lte(args.end), (start: rangeStart, end: rangeEnd));");
				sb.AppendLine("                        else if (param.RangeStartInclusive && !param.RangeEndInclusive)");
				sb.AppendLine($"                            builder = builder.UseIndex(_cache.{indexName}, static (rb, args) => rb.Gte(args.start).Lt(args.end), (start: rangeStart, end: rangeEnd));");
				sb.AppendLine("                        else if (!param.RangeStartInclusive && param.RangeEndInclusive)");
				sb.AppendLine($"                            builder = builder.UseIndex(_cache.{indexName}, static (rb, args) => rb.Gt(args.start).Lte(args.end), (start: rangeStart, end: rangeEnd));");
				sb.AppendLine("                        else");
				sb.AppendLine($"                            builder = builder.UseIndex(_cache.{indexName}, static (rb, args) => rb.Gt(args.start).Lt(args.end), (start: rangeStart, end: rangeEnd));");
				sb.AppendLine("                    }");
				sb.AppendLine("                    return true;");
				sb.AppendLine("                }");
				sb.AppendLine();
				sb.AppendLine($"                if ({parserMethodName}(param.Value, out var parsed)) {{");
				sb.AppendLine("                    switch (param.Op) {");
				sb.AppendLine("                        case Prague.Core.QueryComparisonOp.Gt:");
				sb.AppendLine($"                            builder = builder.UseIndex(_cache.{indexName}, static (rb, v) => rb.Gt(v), parsed);");
				sb.AppendLine("                            break;");
				sb.AppendLine("                        case Prague.Core.QueryComparisonOp.Gte:");
				sb.AppendLine($"                            builder = builder.UseIndex(_cache.{indexName}, static (rb, v) => rb.Gte(v), parsed);");
				sb.AppendLine("                            break;");
				sb.AppendLine("                        case Prague.Core.QueryComparisonOp.Lt:");
				sb.AppendLine($"                            builder = builder.UseIndex(_cache.{indexName}, static (rb, v) => rb.Lt(v), parsed);");
				sb.AppendLine("                            break;");
				sb.AppendLine("                        case Prague.Core.QueryComparisonOp.Lte:");
				sb.AppendLine($"                            builder = builder.UseIndex(_cache.{indexName}, static (rb, v) => rb.Lte(v), parsed);");
				sb.AppendLine("                            break;");
				sb.AppendLine("                        default: // Equality - use Gte and Lte for exact match");
				sb.AppendLine($"                            builder = builder.UseIndex(_cache.{indexName}, static (rb, v) => rb.Gte(v).Lte(v), parsed);");
				sb.AppendLine("                            break;");
				sb.AppendLine("                    }");
				sb.AppendLine("                }");
				sb.AppendLine("                return true;");
			}
			else {
				// Unique or Many index - can only use index for equality, range ops fall back to Where
				sb.AppendLine("                // Handle range syntax - not supported for non-range index, use Where");
				sb.AppendLine("                if (param.IsRange) {");
				sb.AppendLine($"                    if ({parserMethodName}(param.Value, out var rangeStart) && {parserMethodName}(param.RangeEnd, out var rangeEnd)) {{");
				sb.AppendLine($"                        var startOp = param.RangeStartInclusive ? 0 : 1;");
				sb.AppendLine($"                        var endOp = param.RangeEndInclusive ? 0 : -1;");
				sb.AppendLine($"                        builder = builder.Where(item => System.Collections.Generic.Comparer<{propertyType}>.Default.Compare(item.{prop.Name}, rangeStart) >= startOp && System.Collections.Generic.Comparer<{propertyType}>.Default.Compare(item.{prop.Name}, rangeEnd) <= endOp);");
				sb.AppendLine("                    }");
				sb.AppendLine("                    return true;");
				sb.AppendLine("                }");
				sb.AppendLine();
				sb.AppendLine("                if (param.Op != Prague.Core.QueryComparisonOp.Eq) {");
				sb.AppendLine("                    // Range operator on non-range index: use Where clause");
				sb.AppendLine($"                    if ({parserMethodName}(param.Value, out var parsed)) {{");
				sb.AppendLine("                        switch (param.Op) {");
				sb.AppendLine("                            case Prague.Core.QueryComparisonOp.Gt:");
				sb.AppendLine($"                                builder = builder.Where(item => System.Collections.Generic.Comparer<{propertyType}>.Default.Compare(item.{prop.Name}, parsed) > 0);");
				sb.AppendLine("                                break;");
				sb.AppendLine("                            case Prague.Core.QueryComparisonOp.Gte:");
				sb.AppendLine($"                                builder = builder.Where(item => System.Collections.Generic.Comparer<{propertyType}>.Default.Compare(item.{prop.Name}, parsed) >= 0);");
				sb.AppendLine("                                break;");
				sb.AppendLine("                            case Prague.Core.QueryComparisonOp.Lt:");
				sb.AppendLine($"                                builder = builder.Where(item => System.Collections.Generic.Comparer<{propertyType}>.Default.Compare(item.{prop.Name}, parsed) < 0);");
				sb.AppendLine("                                break;");
				sb.AppendLine("                            case Prague.Core.QueryComparisonOp.Lte:");
				sb.AppendLine($"                                builder = builder.Where(item => System.Collections.Generic.Comparer<{propertyType}>.Default.Compare(item.{prop.Name}, parsed) <= 0);");
				sb.AppendLine("                                break;");
				sb.AppendLine("                        }");
				sb.AppendLine("                    }");
				sb.AppendLine("                    return true;");
				sb.AppendLine("                }");
				sb.AppendLine();
				sb.AppendLine("                // Equality: use index");
				sb.AppendLine("                if (param.IsArray) {");
				sb.AppendLine("                    // Array syntax [1,2,3]");
				sb.AppendLine($"                    var parsedValues = new System.Collections.Generic.List<{propertyType}>();");
				sb.AppendLine("                    var enumerator = new Prague.Core.ArrayValueEnumerator(param.Value);");
				sb.AppendLine("                    while (enumerator.MoveNext()) {");
				sb.AppendLine($"                        if ({parserMethodName}(enumerator.Current, out var v))");
				sb.AppendLine("                            parsedValues.Add(v);");
				sb.AppendLine("                    }");
				sb.AppendLine("                    if (parsedValues.Count > 0)");
				sb.AppendLine($"                        builder = builder.UseIndex(_cache.{indexName}, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(parsedValues));");
				sb.AppendLine("                } else if (param.Value.IndexOf(',') >= 0) {");
				sb.AppendLine("                    // Comma-separated values");
				sb.AppendLine($"                    var parsedValues = new System.Collections.Generic.List<{propertyType}>();");
				sb.AppendLine("                    var enumerator = new Prague.Core.ArrayValueEnumerator(param.Value);");
				sb.AppendLine("                    while (enumerator.MoveNext()) {");
				sb.AppendLine($"                        if ({parserMethodName}(enumerator.Current, out var v))");
				sb.AppendLine("                            parsedValues.Add(v);");
				sb.AppendLine("                    }");
				sb.AppendLine("                    if (parsedValues.Count > 0)");
				sb.AppendLine($"                        builder = builder.UseIndex(_cache.{indexName}, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(parsedValues));");
				sb.AppendLine("                } else {");
				sb.AppendLine("                    // Single value");
				sb.AppendLine($"                    if ({parserMethodName}(param.Value, out var parsed))");
				sb.AppendLine($"                        builder = builder.UseIndex(_cache.{indexName}, parsed);");
				sb.AppendLine("                }");
				sb.AppendLine("                return true;");
			}

			sb.AppendLine("            }");
			sb.AppendLine();
		}

		sb.AppendLine("            return false;");
		sb.AppendLine("        }");

		// Generate TryParse helper methods for different types
		GenerateTryParseHelpers(sb, indexedProps);
	}

	private static void GenerateTryParseHelpers(StringBuilder sb, List<IPropertySymbol> indexedProps) {
		sb.AppendLine();
		// Generate span-based TryParse helpers used by TryApplyParam
		sb.AppendLine(
			"        private static bool TryParseSpanInt32(System.ReadOnlySpan<char> value, out int result) => int.TryParse(value, out result);");
		sb.AppendLine(
			"        private static bool TryParseSpanInt64(System.ReadOnlySpan<char> value, out long result) => long.TryParse(value, out result);");
		sb.AppendLine(
			"        private static bool TryParseSpanString(System.ReadOnlySpan<char> value, out string result) { result = value.ToString(); return true; }");
		sb.AppendLine(
			"        private static bool TryParseSpanDecimal(System.ReadOnlySpan<char> value, out decimal result) => decimal.TryParse(value, out result);");
		sb.AppendLine(
			"        private static bool TryParseSpanDouble(System.ReadOnlySpan<char> value, out double result) => double.TryParse(value, out result);");
		sb.AppendLine(
			"        private static bool TryParseSpanBoolean(System.ReadOnlySpan<char> value, out bool result) => bool.TryParse(value, out result);");
		sb.AppendLine(
			"        private static bool TryParseSpanDateTime(System.ReadOnlySpan<char> value, out System.DateTime result) => System.DateTime.TryParse(value, out result);");
		sb.AppendLine(
			"        private static bool TryParseSpanDateTimeOffset(System.ReadOnlySpan<char> value, out System.DateTimeOffset result) => System.DateTimeOffset.TryParse(value, out result);");
		sb.AppendLine(
			"        private static bool TryParseSpanGuid(System.ReadOnlySpan<char> value, out System.Guid result) => System.Guid.TryParse(value, out result);");

		// Generate enum-specific parsers for indexed enum properties
		foreach (var prop in indexedProps)
			if (prop.Type.TypeKind == TypeKind.Enum) {
				var enumTypeName = prop.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
				var methodName = $"TryParseSpan{prop.Name}";
				sb.AppendLine(
					$"        private static bool {methodName}(System.ReadOnlySpan<char> value, out {enumTypeName} result) => System.Enum.TryParse<{enumTypeName}>(value, true, out result);");
			}
	}

	private static string GetSimpleTypeName(string fullTypeName) {
		if (fullTypeName.Contains("System.Int32") || fullTypeName == "int" || fullTypeName == "int?") return "Int32";
		if (fullTypeName.Contains("System.Int64") || fullTypeName == "long" || fullTypeName == "long?") return "Int64";
		if (fullTypeName.Contains("System.String") || fullTypeName == "string") return "String";
		if (fullTypeName.Contains("System.Decimal") || fullTypeName == "decimal") return "Decimal";
		if (fullTypeName.Contains("System.Double") || fullTypeName == "double") return "Double";
		if (fullTypeName.Contains("System.Boolean") || fullTypeName == "bool") return "Boolean";
		if (fullTypeName.Contains("DateTime") && !fullTypeName.Contains("Offset")) return "DateTime";
		if (fullTypeName.Contains("DateTimeOffset")) return "DateTimeOffset";
		if (fullTypeName.Contains("System.Guid")) return "Guid";
		return "String"; // fallback
	}

	private static string GetFriendlyTypeName(ITypeSymbol typeSymbol) {
		// Handle nullable value types (e.g., int? -> "int?")
		if (typeSymbol is INamedTypeSymbol namedType && namedType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T) {
			var underlyingType = namedType.TypeArguments[0];
			return GetFriendlyTypeName(underlyingType) + "?";
		}

		// Handle tuples (ValueTuple)
		if (typeSymbol is INamedTypeSymbol tupleType && tupleType.IsTupleType) {
			var elements = tupleType.TupleElements;
			var elementNames = new List<string>();
			foreach (var element in elements) {
				var typeName = GetFriendlyTypeName(element.Type);
				if (!string.IsNullOrEmpty(element.Name) && !element.Name.StartsWith("Item"))
					elementNames.Add($"{typeName} {element.Name}");
				else
					elementNames.Add(typeName);
			}
			return "(" + string.Join(", ", elementNames) + ")";
		}

		// Handle arrays
		if (typeSymbol is IArrayTypeSymbol arrayType)
			return GetFriendlyTypeName(arrayType.ElementType) + "[]";

		// Handle generic types (e.g., List<T>)
		if (typeSymbol is INamedTypeSymbol genericType && genericType.IsGenericType && !genericType.IsTupleType) {
			var typeName = genericType.Name;
			var typeArgs = genericType.TypeArguments.Select(GetFriendlyTypeName);
			return $"{typeName}<{string.Join(", ", typeArgs)}>";
		}

		// Map common system types to C# keywords
		return typeSymbol.SpecialType switch {
			SpecialType.System_Boolean => "bool",
			SpecialType.System_Byte => "byte",
			SpecialType.System_SByte => "sbyte",
			SpecialType.System_Int16 => "short",
			SpecialType.System_UInt16 => "ushort",
			SpecialType.System_Int32 => "int",
			SpecialType.System_UInt32 => "uint",
			SpecialType.System_Int64 => "long",
			SpecialType.System_UInt64 => "ulong",
			SpecialType.System_Single => "float",
			SpecialType.System_Double => "double",
			SpecialType.System_Decimal => "decimal",
			SpecialType.System_Char => "char",
			SpecialType.System_String => "string",
			SpecialType.System_Object => "object",
			_ => typeSymbol.Name
		};
	}

	private static void GenerateApplyFilter(StringBuilder sb, List<IPropertySymbol> properties,
		string cacheClassName, string documentTypeName, string keyTypeName) {
		sb.AppendLine();
		sb.AppendLine($"        private void ApplyFilter(ref Prague.Core.QueryParam param, ref Prague.Core.CacheQueryBuilderCombined<Prague.Core.TypeSystem.ExecutableQuery<{cacheClassName}>, Prague.Core.CacheQueryBuilderCoreCombined<{keyTypeName}, {documentTypeName}>, {keyTypeName}, {documentTypeName}, Prague.Core.Resolvers<Prague.Core.BaseResolver<{keyTypeName}, {documentTypeName}>>, {documentTypeName}> builder) {{");

		// Generate filter for each non-indexed property
		foreach (var prop in properties) {
			var lowerName = prop.Name.ToLowerInvariant();
			var propertyType = prop.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
			var predicateType = GetPredicateType(prop);

			if (predicateType == "Skip") continue;

			sb.AppendLine($"            if (param.Field.Equals(\"{lowerName}\".AsSpan(), System.StringComparison.OrdinalIgnoreCase)) {{");

			// Generate appropriate filter based on property type
			if (predicateType == "Numeric") {
				var tryParseMethod = GetTryParseMethod(propertyType);
				sb.AppendLine("                // Handle range syntax");
				sb.AppendLine("                if (param.IsRange) {");
				sb.AppendLine($"                    if ({tryParseMethod}(param.Value, out var rangeStart) && {tryParseMethod}(param.RangeEnd, out var rangeEnd)) {{");
				sb.AppendLine($"                        var startOp = param.RangeStartInclusive ? 0 : 1;");
				sb.AppendLine($"                        var endOp = param.RangeEndInclusive ? 0 : -1;");
				sb.AppendLine($"                        builder = builder.Where(item => System.Collections.Generic.Comparer<{propertyType}>.Default.Compare(item.{prop.Name}, rangeStart) >= startOp && System.Collections.Generic.Comparer<{propertyType}>.Default.Compare(item.{prop.Name}, rangeEnd) <= endOp);");
				sb.AppendLine("                    }");
				sb.AppendLine("                    return;");
				sb.AppendLine("                }");
				sb.AppendLine($"                if ({tryParseMethod}(param.Value, out var parsed)) {{");
				sb.AppendLine("                    switch (param.Op) {");
				sb.AppendLine("                        case Prague.Core.QueryComparisonOp.Gt:");
				sb.AppendLine($"                            builder = builder.Where(item => item.{prop.Name} > parsed);");
				sb.AppendLine("                            break;");
				sb.AppendLine("                        case Prague.Core.QueryComparisonOp.Gte:");
				sb.AppendLine($"                            builder = builder.Where(item => item.{prop.Name} >= parsed);");
				sb.AppendLine("                            break;");
				sb.AppendLine("                        case Prague.Core.QueryComparisonOp.Lt:");
				sb.AppendLine($"                            builder = builder.Where(item => item.{prop.Name} < parsed);");
				sb.AppendLine("                            break;");
				sb.AppendLine("                        case Prague.Core.QueryComparisonOp.Lte:");
				sb.AppendLine($"                            builder = builder.Where(item => item.{prop.Name} <= parsed);");
				sb.AppendLine("                            break;");
				sb.AppendLine("                        default:");
				sb.AppendLine($"                            builder = builder.Where(item => item.{prop.Name} == parsed);");
				sb.AppendLine("                            break;");
				sb.AppendLine("                    }");
				sb.AppendLine("                }");
				sb.AppendLine("                return;");
			}
			else if (predicateType == "DateTime") {
				var cleanTypeName = propertyType.Replace("?", "");
				sb.AppendLine("                // Handle range syntax");
				sb.AppendLine("                if (param.IsRange) {");
				sb.AppendLine($"                    if ({cleanTypeName}.TryParse(param.Value, out var rangeStart) && {cleanTypeName}.TryParse(param.RangeEnd, out var rangeEnd)) {{");
				sb.AppendLine($"                        var startInclusive = param.RangeStartInclusive;");
				sb.AppendLine($"                        var endInclusive = param.RangeEndInclusive;");
				sb.AppendLine($"                        builder = builder.Where(item => (startInclusive ? item.{prop.Name} >= rangeStart : item.{prop.Name} > rangeStart) && (endInclusive ? item.{prop.Name} <= rangeEnd : item.{prop.Name} < rangeEnd));");
				sb.AppendLine("                    }");
				sb.AppendLine("                    return;");
				sb.AppendLine("                }");
				sb.AppendLine($"                if ({cleanTypeName}.TryParse(param.Value, out var parsed)) {{");
				sb.AppendLine("                    switch (param.Op) {");
				sb.AppendLine("                        case Prague.Core.QueryComparisonOp.Gt:");
				sb.AppendLine($"                            builder = builder.Where(item => item.{prop.Name} > parsed);");
				sb.AppendLine("                            break;");
				sb.AppendLine("                        case Prague.Core.QueryComparisonOp.Gte:");
				sb.AppendLine($"                            builder = builder.Where(item => item.{prop.Name} >= parsed);");
				sb.AppendLine("                            break;");
				sb.AppendLine("                        case Prague.Core.QueryComparisonOp.Lt:");
				sb.AppendLine($"                            builder = builder.Where(item => item.{prop.Name} < parsed);");
				sb.AppendLine("                            break;");
				sb.AppendLine("                        case Prague.Core.QueryComparisonOp.Lte:");
				sb.AppendLine($"                            builder = builder.Where(item => item.{prop.Name} <= parsed);");
				sb.AppendLine("                            break;");
				sb.AppendLine("                        default:");
				sb.AppendLine($"                            builder = builder.Where(item => item.{prop.Name} == parsed);");
				sb.AppendLine("                            break;");
				sb.AppendLine("                    }");
				sb.AppendLine("                }");
				sb.AppendLine("                return;");
			}
			else if (predicateType == "String") {
				sb.AppendLine("                // String: equality or IN clause (no range ops)");
				sb.AppendLine("                var value = param.Value.ToString();");
				sb.AppendLine("                if (param.IsArray || param.Value.IndexOf(',') >= 0) {");
				sb.AppendLine("                    var set = new System.Collections.Generic.HashSet<string>();");
				sb.AppendLine("                    var enumerator = new Prague.Core.ArrayValueEnumerator(param.Value);");
				sb.AppendLine("                    while (enumerator.MoveNext())");
				sb.AppendLine("                        set.Add(enumerator.Current.ToString());");
				sb.AppendLine($"                    builder = builder.Where(item => item.{prop.Name} != null && set.Contains(item.{prop.Name}));");
				sb.AppendLine("                } else {");
				sb.AppendLine($"                    builder = builder.Where(item => item.{prop.Name} == value);");
				sb.AppendLine("                }");
				sb.AppendLine("                return;");
			}
			else if (predicateType == "Bool") {
				sb.AppendLine("                if (bool.TryParse(param.Value, out var parsed)) {");
				sb.AppendLine($"                    builder = builder.Where(item => item.{prop.Name} == parsed);");
				sb.AppendLine("                }");
				sb.AppendLine("                return;");
			}
			else if (predicateType == "Enum") {
				var cleanTypeName = propertyType.Replace("?", "");
				sb.AppendLine($"                if (System.Enum.TryParse<{cleanTypeName}>(param.Value, true, out var parsed)) {{");
				sb.AppendLine($"                    builder = builder.Where(item => item.{prop.Name} == parsed);");
				sb.AppendLine("                }");
				sb.AppendLine("                return;");
			}

			sb.AppendLine("            }");
			sb.AppendLine();
		}

		sb.AppendLine("            // No matching field or parsing failed - no filter applied");
		sb.AppendLine("        }");
	}

	private static void GenerateApplySort(StringBuilder sb, List<IPropertySymbol> properties, string documentTypeName) {
		sb.AppendLine();
		sb.AppendLine(
			$"        private Prague.Core.QueryResults<{documentTypeName}> ApplySort(Prague.Core.QueryResults<{documentTypeName}> results, System.ReadOnlySpan<char> sortField) {{");
		sb.AppendLine("            // Parse sort field (e.g., \"+field\" or \"-field\")");
		sb.AppendLine("            var descending = sortField.Length > 0 && sortField[0] == '-';");
		sb.AppendLine(
			"            var fieldName = (sortField.Length > 0 && (sortField[0] == '+' || sortField[0] == '-') ? sortField.Slice(1) : sortField);");
		sb.AppendLine();
		sb.AppendLine("            // For now, return unsorted - implement sorting as needed");
		sb.AppendLine("            return results;");
		sb.AppendLine("        }");
	}

	private static void GenerateParseSort(StringBuilder sb, List<IPropertySymbol> properties) {
		sb.AppendLine();
		sb.AppendLine(
			"        private static void ParseSort(string value, System.Collections.Generic.List<SortField> sortFields) {");
		sb.AppendLine(
			"            var fields = value.Split(',', System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries);");
		sb.AppendLine("            foreach (var field in fields) {");
		sb.AppendLine("                if (field.Length == 0) continue;");
		sb.AppendLine("                var descending = field[0] == '-';");
		sb.AppendLine(
			"                var fieldName = (field[0] is '+' or '-' ? field.Substring(1) : field).ToLowerInvariant();");
		sb.AppendLine();
		sb.AppendLine("                switch (fieldName) {");

		foreach (var prop in properties) {
			var lowerName = prop.Name.ToLowerInvariant();
			sb.AppendLine($"                    case \"{lowerName}\":");
			sb.AppendLine(
				$"                        sortFields.Add(new SortField(\"{prop.Name}\", descending, SortFieldType.{GetSortFieldType(prop)}));");
			sb.AppendLine("                        break;");
		}

		sb.AppendLine("                }");
		sb.AppendLine("            }");
		sb.AppendLine("        }");
	}

	private static string GetSortFieldType(IPropertySymbol prop) {
		var typeName = prop.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
		// FullyQualifiedFormat returns C# keyword for primitive special types (long, int, string, ...)
		// and "global::System.X" for non-special framework types (DateTime, DateTimeOffset, Guid).
		if (typeName == "int" || typeName == "System.Int32") return "Int";
		if (typeName == "long" || typeName == "System.Int64") return "Long";
		if (typeName == "string" || typeName == "System.String") return "String";
		if (typeName == "System.DateTime" || typeName == "global::System.DateTime") return "DateTime";
		if (typeName == "System.DateTimeOffset" || typeName == "global::System.DateTimeOffset") return "DateTimeOffset";
		if (typeName == "decimal" || typeName == "System.Decimal") return "Decimal";
		if (typeName == "double" || typeName == "System.Double") return "Double";
		if (typeName == "bool" || typeName == "System.Boolean") return "Bool";
		return "Object";
	}

	private static void GenerateParseCondition(StringBuilder sb, List<IPropertySymbol> properties,
		string documentTypeName) {
		sb.AppendLine();
		sb.AppendLine(
			$"        private static System.Func<{documentTypeName}, bool>? ParseCondition(string key, string value) {{");
		sb.AppendLine("            var lastDot = key.LastIndexOf('.');");
		sb.AppendLine("            string? op = null;");
		sb.AppendLine("            string fieldName;");
		sb.AppendLine();
		sb.AppendLine("            if (lastDot >= 0) {");
		sb.AppendLine("                var possibleOp = key.Substring(lastDot + 1).ToLowerInvariant();");
		sb.AppendLine(
			"                if (possibleOp == \"gte\" || possibleOp == \"lte\" || possibleOp == \"gt\" || possibleOp == \"lt\") {");
		sb.AppendLine("                    op = possibleOp;");
		sb.AppendLine("                    fieldName = key.Substring(0, lastDot).ToLowerInvariant();");
		sb.AppendLine("                } else {");
		sb.AppendLine("                    fieldName = key.ToLowerInvariant();");
		sb.AppendLine("                }");
		sb.AppendLine("            } else {");
		sb.AppendLine("                fieldName = key.ToLowerInvariant();");
		sb.AppendLine("            }");
		sb.AppendLine();
		sb.AppendLine("            switch (fieldName) {");

		foreach (var prop in properties) {
			var predicateType = GetPredicateType(prop);
			if (predicateType == "Skip") continue;

			var lowerName = prop.Name.ToLowerInvariant();
			sb.AppendLine($"                case \"{lowerName}\":");
			sb.AppendLine($"                    return Build{predicateType}Predicate_{prop.Name}(value, op);");
		}

		sb.AppendLine("                default:");
		sb.AppendLine("                    return null;");
		sb.AppendLine("            }");
		sb.AppendLine("        }");

		// Generate predicate builders for each property
		foreach (var prop in properties) GeneratePredicateBuilder(sb, prop, documentTypeName);
	}

	private static string GetPredicateType(IPropertySymbol prop) {
		var typeName = prop.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

		// Skip collection types, tuples, and complex types
		if (typeName.Contains("List<") || typeName.Contains("IEnumerable<") || typeName.Contains("[]")) return "Skip";
		if (typeName.StartsWith("(") || typeName.Contains("ValueTuple<")) return "Skip"; // Skip tuples
		if (typeName.Contains("Dictionary<")) return "Skip";

		// Simple numeric types - must check before complex patterns
		if (typeName == "int" || typeName == "System.Int32" || typeName == "int?") return "Numeric";
		if (typeName == "long" || typeName == "System.Int64" || typeName == "long?") return "Numeric";
		if (typeName == "decimal" || typeName == "System.Decimal" || typeName == "decimal?") return "Numeric";
		if (typeName == "double" || typeName == "System.Double" || typeName == "double?") return "Numeric";
		if (typeName == "float" || typeName == "System.Single" || typeName == "float?") return "Numeric";

		if (typeName == "string" || typeName == "System.String" || typeName == "string?") return "String";
		if (typeName.Contains("DateTime")) return "DateTime";
		if (typeName.Contains("bool") || typeName.Contains("Boolean")) return "Bool";

		// Check if it's an enum
		if (prop.Type.TypeKind == TypeKind.Enum) return "Enum";

		return "Generic";
	}

	private static void GeneratePredicateBuilder(StringBuilder sb, IPropertySymbol prop, string documentTypeName) {
		var predicateType = GetPredicateType(prop);
		if (predicateType == "Skip") return; // Skip collection types

		var typeName = prop.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
		var propName = prop.Name;

		sb.AppendLine();
		sb.AppendLine(
			$"        private static System.Func<{documentTypeName}, bool> Build{predicateType}Predicate_{propName}(string value, string? op) {{");

		if (predicateType == "String") {
			// String equality or IN clause
			sb.AppendLine(
				"            var values = value.Split(',', System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries);");
			sb.AppendLine("            if (values.Length == 1) {");
			sb.AppendLine("                var v = values[0];");
			sb.AppendLine($"                return item => item.{propName} == v;");
			sb.AppendLine("            }");
			sb.AppendLine("            var set = new System.Collections.Generic.HashSet<string>(values);");
			sb.AppendLine($"            return item => set.Contains(item.{propName});");
		}
		else if (predicateType == "Numeric") {
			sb.AppendLine($"            if (!{GetTryParseMethod(typeName)}(value, out var parsed)) return item => false;");
			sb.AppendLine("            return op switch {");
			sb.AppendLine($"                \"gte\" => item => item.{propName} >= parsed,");
			sb.AppendLine($"                \"lte\" => item => item.{propName} <= parsed,");
			sb.AppendLine($"                \"gt\" => item => item.{propName} > parsed,");
			sb.AppendLine($"                \"lt\" => item => item.{propName} < parsed,");
			sb.AppendLine($"                _ => item => item.{propName} == parsed");
			sb.AppendLine("            };");
		}
		else if (predicateType == "DateTime") {
			var cleanTypeName = typeName.Replace("?", "").Replace("System.", "");
			sb.AppendLine($"            if (!{cleanTypeName}.TryParse(value, out var parsed)) return item => false;");
			sb.AppendLine("            return op switch {");
			sb.AppendLine($"                \"gte\" => item => item.{propName} >= parsed,");
			sb.AppendLine($"                \"lte\" => item => item.{propName} <= parsed,");
			sb.AppendLine($"                \"gt\" => item => item.{propName} > parsed,");
			sb.AppendLine($"                \"lt\" => item => item.{propName} < parsed,");
			sb.AppendLine($"                _ => item => item.{propName} == parsed");
			sb.AppendLine("            };");
		}
		else if (predicateType == "Bool") {
			sb.AppendLine("            if (!bool.TryParse(value, out var parsed)) return item => false;");
			sb.AppendLine($"            return item => item.{propName} == parsed;");
		}
		else if (predicateType == "Enum") {
			var cleanTypeName = typeName.Replace("?", "");
			sb.AppendLine(
				$"            if (!System.Enum.TryParse<{cleanTypeName}>(value, true, out var parsed)) return item => false;");
			sb.AppendLine($"            return item => item.{propName} == parsed;");
		}
		else {
			// Generic comparison using ToString
			sb.AppendLine($"            return item => item.{propName}?.ToString() == value;");
		}

		sb.AppendLine("        }");
	}

	private static string GetTryParseMethod(string typeName) {
		if (typeName.Contains("int") || typeName == "System.Int32") return "int.TryParse";
		if (typeName.Contains("long") || typeName == "System.Int64") return "long.TryParse";
		if (typeName.Contains("decimal") || typeName == "System.Decimal") return "decimal.TryParse";
		if (typeName.Contains("double") || typeName == "System.Double") return "double.TryParse";
		return "int.TryParse"; // fallback
	}

	private static void GenerateSupportingStructs(StringBuilder sb, string documentTypeName) {
		sb.AppendLine();
		sb.AppendLine("    internal readonly record struct QueryParseResult {");
		sb.AppendLine($"        public required System.Predicate<{documentTypeName}> Predicate {{ get; init; }}");
		sb.AppendLine("        public required SortField[] SortFields { get; init; }");
		sb.AppendLine("        public required Pagination Pagination { get; init; }");
		sb.AppendLine("    }");
		sb.AppendLine();
		sb.AppendLine("    internal readonly record struct Pagination(int From, int Size) {");
		sb.AppendLine("        public bool IsUnlimited => Size == 0;");
		sb.AppendLine("    }");
		sb.AppendLine();
		sb.AppendLine("    internal readonly record struct SortField(string Name, bool Descending, SortFieldType Type);");
		sb.AppendLine();
		sb.AppendLine(
			"    internal enum SortFieldType { Int, Long, String, DateTime, DateTimeOffset, Decimal, Double, Bool, Object }");
	}
}
