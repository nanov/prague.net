namespace Prague.Codegen;

using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

public partial class CacheGenerator {
	private static void ExecuteCloneMethods(Compilation compilation, ImmutableArray<TypeDeclarationSyntax> types,
		SourceProductionContext context) {
		if (types.IsDefaultOrEmpty)
			return;

		var ctx = new CompilationContext(compilation);
		var processedTypes = new HashSet<string>();
		var typeSymbols = new List<INamedTypeSymbol>();
		var externalTypeSymbols = new List<INamedTypeSymbol>(); // Types from DataCache<T>

		// First pass: collect all type symbols
		foreach (var typeDeclaration in types) {
			context.CancellationToken.ThrowIfCancellationRequested();

			var semanticModel = compilation.GetSemanticModel(typeDeclaration.SyntaxTree);
			if (semanticModel.GetDeclaredSymbol(typeDeclaration) is not INamedTypeSymbol typeSymbol)
				continue;

			var typeId = $"{typeSymbol.ContainingNamespace.ToDisplayString()}.{typeSymbol.Name}";

			if (!processedTypes.Add(typeId))
				continue;

			// Skip generated classes
			var members = typeSymbol.GetMembers();
			var hasInMemoryCacheField = members
				.OfType<IFieldSymbol>()
				.Any(f => f.Name == "Cache" && f.Type.Name.StartsWith("InMemoryCache"));

			if (hasInMemoryCacheField)
				continue;

			// Check for regular [DataCache] attribute
			var attribute = FindAttribute(typeSymbol, AttributeNames.DataCache);

			if (attribute != null) {
				typeSymbols.Add(typeSymbol);
				continue;
			}

			// Check for [DataCache<T>] attribute and collect the external type
			var genericAttribute = FindAttribute(typeSymbol, AttributeNames.DataCacheGeneric, useOriginalDefinition: true);

			if (genericAttribute != null) {
				var itemTypeSymbol = GetGenericTypeArgument(genericAttribute);
				if (itemTypeSymbol != null) {
					// Skip if item type already has [DataCache] - it's already handled by typeSymbols
					var itemHasDataCache = FindAttribute(itemTypeSymbol, AttributeNames.DataCache) != null;
					if (itemHasDataCache)
						continue;

					var externalTypeId = $"{itemTypeSymbol.ContainingNamespace.ToDisplayString()}.{itemTypeSymbol.Name}";
					if (processedTypes.Add(externalTypeId)) externalTypeSymbols.Add(itemTypeSymbol);
				}
			}
		}

		if (typeSymbols.Count == 0 && externalTypeSymbols.Count == 0)
			return;

		// Second pass: collect all referenced types (including polymorphic types)
		var allReferencedTypes = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
		foreach (var typeSymbol in typeSymbols)
			CollectReferencedTypes(typeSymbol, allReferencedTypes, context, typeSymbol, compilation);

		// Also collect referenced types from external types
		foreach (var externalType in externalTypeSymbols)
			CollectReferencedTypes(externalType, allReferencedTypes, context, externalType, compilation);

		// Generate centralized clone helper class
		var helperSource = GenerateCacheCloneHelper(allReferencedTypes.ToList(), compilation, context);
		if (helperSource != null)
			context.AddSource($"Prague.Core.{GetCloneHelperClass(compilation)}.g.cs", SourceText.From(helperSource, Encoding.UTF8));

		// Generate Clone() methods for each type with [DataCache]
		foreach (var typeSymbol in typeSymbols) {
			var source = GenerateCloneMethod(typeSymbol, ctx);
			if (source != null) {
				var hintName =
					$"{typeSymbol.ContainingNamespace.ToDisplayString().Replace(".", "_")}_{typeSymbol.Name}.Clone.g.cs";
				context.AddSource(hintName, SourceText.From(source, Encoding.UTF8));
			}
		}

		// Generate Clone() methods for each external type from [DataCache<T>]
		// Only for types that DON'T already have [DataCache] (those are handled above)
		foreach (var externalType in externalTypeSymbols) {
			var source = GenerateCloneMethodForExternalType(externalType, ctx);
			if (source != null) {
				var hintName =
					$"{externalType.ContainingNamespace.ToDisplayString().Replace(".", "_")}_{externalType.Name}.Clone.g.cs";
				context.AddSource(hintName, SourceText.From(source, Encoding.UTF8));
			}
		}
	}

	private static string GetHelperNamespace(Compilation? compilation) {
		return "Prague.Core";
	}

	private static string GetHelperSuffix(Compilation? compilation) {
		var assemblyName = compilation?.AssemblyName ?? "Generated";
		// Sanitize assembly name to be a valid identifier suffix
		var sanitized = new string(assemblyName.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
		if (char.IsDigit(sanitized[0]))
			sanitized = "_" + sanitized;
		return sanitized;
	}

	private static string GetCloneHelperClass(Compilation? compilation) {
		return $"CacheCloneHelper_{GetHelperSuffix(compilation)}";
	}

	private static string GetEqualityHelperClass(Compilation? compilation) {
		return $"CacheEqualityHelper_{GetHelperSuffix(compilation)}";
	}

	private static string? GenerateCacheCloneHelper(List<INamedTypeSymbol> typeSymbols, Compilation compilation,
		SourceProductionContext context) {
		var helperNamespace = GetHelperNamespace(compilation);
		var sb = new StringBuilder();
		sb.AppendLine("// <auto-generated/>");
		sb.AppendLine("// This file was generated by Prague.Codegen. DO NOT EDIT!");
		sb.AppendLine("#nullable enable");
		sb.AppendLine("#pragma warning disable CS1591, CS8601, CS8604, CS8625, CS8619");
		sb.AppendLine();
		sb.AppendLine($"namespace {helperNamespace} {{");
		sb.AppendLine("    using System.Collections.Generic;");
		sb.AppendLine("    using System.Linq;");
		sb.AppendLine("    using System.Runtime.CompilerServices;");
		sb.AppendLine();
		sb.AppendLine("    /// <summary>");
		sb.AppendLine("    /// Generated helper class for cloning cached entities efficiently without reflection.");
		sb.AppendLine("    /// </summary>");
		sb.AppendLine($"    internal static class {GetCloneHelperClass(compilation)} {{");

		// Add optimized dictionary cloning helper methods
		sb.AppendLine();
		sb.AppendLine("        /// <summary>");
		sb.AppendLine("        /// Optimized dictionary deep clone with pre-allocated capacity.");
		sb.AppendLine("        /// Uses dynamic dispatch to call appropriate Clone method.");
		sb.AppendLine("        /// </summary>");
		sb.AppendLine(
			"        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine(
			"        public static System.Collections.Generic.Dictionary<TKey, TValue> CloneDictionary<TKey, TValue>(System.Collections.Generic.Dictionary<TKey, TValue> source)");
		sb.AppendLine("            where TKey : notnull");
		sb.AppendLine("        {");
		sb.AppendLine("            var result = new System.Collections.Generic.Dictionary<TKey, TValue>(source.Count);");
		sb.AppendLine("            foreach (var kvp in source)");
		sb.AppendLine("                result.Add(kvp.Key, (TValue)(object)Clone((dynamic)kvp.Value!));");
		sb.AppendLine("            return result;");
		sb.AppendLine("        }");
		sb.AppendLine();
		sb.AppendLine("        /// <summary>");
		sb.AppendLine("        /// Optimized dictionary deep clone with nullable values.");
		sb.AppendLine("        /// Uses dynamic dispatch to call appropriate Clone method.");
		sb.AppendLine("        /// </summary>");
		sb.AppendLine(
			"        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
		sb.AppendLine(
			"        public static System.Collections.Generic.Dictionary<TKey, TValue?> CloneDictionaryWithNullableValues<TKey, TValue>(System.Collections.Generic.Dictionary<TKey, TValue?> source)");
		sb.AppendLine("            where TKey : notnull");
		sb.AppendLine("            where TValue : class");
		sb.AppendLine("        {");
		sb.AppendLine("            var result = new System.Collections.Generic.Dictionary<TKey, TValue?>(source.Count);");
		sb.AppendLine("            foreach (var kvp in source)");
		sb.AppendLine(
			"                result.Add(kvp.Key, kvp.Value == null ? null : (TValue)(object)Clone((dynamic)kvp.Value));");
		sb.AppendLine("            return result;");
		sb.AppendLine("        }");

		sb.AppendLine();
		sb.AppendLine("        /// <summary>");
		sb.AppendLine("        /// Dictionary deep clone with a per-value clone, for values that are themselves containers.");
		sb.AppendLine("        /// </summary>");
		sb.AppendLine(
			"        public static System.Collections.Generic.Dictionary<TKey, TValue> CloneDictionaryValues<TKey, TValue>(System.Collections.Generic.IDictionary<TKey, TValue> source, System.Func<TValue, TValue> cloneValue)");
		sb.AppendLine("            where TKey : notnull");
		sb.AppendLine("        {");
		sb.AppendLine("            var result = new System.Collections.Generic.Dictionary<TKey, TValue>(source.Count);");
		sb.AppendLine("            foreach (var kvp in source)");
		sb.AppendLine("                result.Add(kvp.Key, cloneValue(kvp.Value));");
		sb.AppendLine("            return result;");
		sb.AppendLine("        }");

		// Create a set of types that have clone methods
		var clonableTypes = new HashSet<string>(typeSymbols.Select(t => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));

		// Track which polymorphic hierarchies we've already generated clone methods for
		var generatedCloneHierarchies = new HashSet<string>();

		// Generate clone method for each type
		foreach (var typeSymbol in typeSymbols) {
			var fullTypeName = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).TrimEnd('?');
			var typeName = typeSymbol.Name;

			// Check if type is abstract or interface
			var isAbstractOrInterface = (typeSymbol.TypeKind == TypeKind.Class && typeSymbol.IsAbstract) ||
			                            typeSymbol.TypeKind == TypeKind.Interface;

			// Check if type is non-sealed with inheritors
			var hasInheritors = false;
			if (typeSymbol.TypeKind == TypeKind.Class && !typeSymbol.IsSealed) {
				var derivedTypesCheck = FindAllDerivedTypes(typeSymbol, compilation);
				hasInheritors = derivedTypesCheck.Count > 0;
			}

			// Treat non-sealed classes with inheritors the same as abstract classes
			if (isAbstractOrInterface || hasInheritors) {
				// Generate generic Clone<T> for polymorphic types with runtime type discrimination
				var derivedTypes = FindAllDerivedTypes(typeSymbol, compilation);

				if (derivedTypes.Count == 0)
					// No derived types found - skip
					continue;

				// Check if we've already generated for this hierarchy
				var hierarchyKey = fullTypeName;
				if (!generatedCloneHierarchies.Add(hierarchyKey)) continue; // Already generated for this hierarchy

				// Create a safe method suffix from the type name
				var methodSuffix = typeName.Replace("<", "_").Replace(">", "_").Replace(",", "_");

				sb.AppendLine();
				sb.AppendLine("        /// <summary>");
				sb.AppendLine(
					$"        /// Polymorphic clone for {DocText(fullTypeName)} hierarchy.");
				sb.AppendLine("        /// Uses runtime type discrimination to dispatch to concrete type clone.");
				sb.AppendLine($"        /// Supports: {DocText(fullTypeName)} and all derived types.");
				sb.AppendLine("        /// </summary>");
				sb.AppendLine($"        public static T ClonePolymorphic_{methodSuffix}<T>(T source)");
				// Only add 'class' constraint for interfaces (classes already imply it)
				var constraint = typeSymbol.TypeKind == TypeKind.Interface
					? $"class, {fullTypeName}"
					: fullTypeName;
				sb.AppendLine($"            where T : {constraint}");
				sb.AppendLine("        {");
				sb.AppendLine("            if (source is null) return default(T)!;");
				sb.AppendLine();
				sb.AppendLine("            // Dispatch to concrete type clone");
				sb.AppendLine("            return source switch");
				sb.AppendLine("            {");

				// Collect types from THIS hierarchy only (current type and its derived types)
				var hierarchyTypes = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);

				// Add the base type itself if it's not abstract (can be instantiated)
				if (!isAbstractOrInterface)
					hierarchyTypes.Add(typeSymbol);

				// Add all derived types from THIS hierarchy
				foreach (var d in derivedTypes)
					hierarchyTypes.Add(d);

				// Order by inheritance depth - deepest first (bottom to top)
				// This ensures most specific types are matched first in the switch
				// Filter to only include instantiable types (not abstract, not interfaces)
				var concreteTypes = hierarchyTypes.Where(d => {
					// Skip abstract classes and interfaces - they cannot be instantiated
					if (d.TypeKind == TypeKind.Interface || d.IsAbstract)
						return false;

					// Include non-sealed classes with inheritors - they can be instantiated directly
					// and need to be in the switch for polymorphic dispatch
					return true;
				}).ToList();

				var orderedDerived = concreteTypes.OrderByDescending(t => GetAbsoluteInheritanceDepth(t)).ToList();

				foreach (var derivedType in orderedDerived) {
					var derivedTypeName = derivedType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).TrimEnd('?');
					var derivedSimpleName = derivedType.Name;
					// Call the concrete Clone(ConcreteType) method directly - no generics
					sb.AppendLine(
						$"                {derivedTypeName} {derivedSimpleName.ToLower()} => Unsafe.As<T>(Clone({derivedSimpleName.ToLower()})),");
				}

				sb.AppendLine(
					"                _ => throw new System.NotSupportedException($\"Cannot clone type {{source.GetType().Name}}\")");
				sb.AppendLine("            };");
				sb.AppendLine("        }");
			}

			// Only generate concrete Clone method for instantiable types
			// Skip abstract classes and interfaces (they use ClonePolymorphic only)
			if (typeSymbol.TypeKind == TypeKind.Interface || typeSymbol.IsAbstract)
				continue;

			// Get all public properties that have both getter and setter (including inherited)
			var properties = GetAllProperties(typeSymbol)
				.Where(p => p.SetMethod != null)
				.ToList();

			if (properties.Count == 0)
				continue;

			sb.AppendLine();
			sb.AppendLine($"        public static {fullTypeName} Clone({fullTypeName} source)");
			sb.AppendLine("        {");
			sb.AppendLine($"            return new {fullTypeName}");
			sb.AppendLine("            {");

			for (var i = 0; i < properties.Count; i++) {
				var prop = properties[i];
				var comma = i < properties.Count - 1 ? "," : "";
				var cloneExpression = GenerateDeepCloneExpression(prop, "source", clonableTypes, context, compilation);
				if (cloneExpression == null)
					// Error was reported, skip code generation for this type
					return null;
				sb.AppendLine($"                {prop.Name} = {cloneExpression}{comma}");
			}

			sb.AppendLine("            };");
			sb.AppendLine("        }");
		}

		sb.AppendLine("    }");
		sb.AppendLine("}");

		return sb.ToString();
	}

	private static string? GenerateCloneMethod(INamedTypeSymbol typeSymbol, CompilationContext ctx) {
		var attribute = FindAttribute(typeSymbol, AttributeNames.DataCache);

		if (attribute == null)
			return null;

		var namespaceName = typeSymbol.ContainingNamespace.ToDisplayString();
		var typeName = typeSymbol.Name;
		var isRecord = typeSymbol.IsRecord;

		// Get key type using helper
		var (keyProperty, keyTypeName, _) = ExtractKeyInfo(typeSymbol);

		// Get all public properties that have both getter and setter (including init setters)
		var properties = typeSymbol.GetMembers()
			.OfType<IPropertySymbol>()
			.Where(p => p.DeclaredAccessibility == Accessibility.Public
			            && p.GetMethod != null
			            && p.SetMethod != null)
			.ToList();

		if (properties.Count == 0)
			return null;

		var sb = new StringBuilder();
		sb.AppendLine("// <auto-generated/>");
		sb.AppendLine("// This file was generated by Prague.Codegen. DO NOT EDIT!");
		sb.AppendLine("#nullable enable");
		sb.AppendLine("#pragma warning disable CS1591, CS8601, CS8604, CS8625, CS8619");
		sb.AppendLine();
		sb.AppendLine($"namespace {namespaceName} {{");

		// Use appropriate keyword for class or record
		var typeKeyword = isRecord ? "partial record" : "partial class";
		sb.AppendLine(
			$"    public {typeKeyword} {typeName} : Prague.Core.IDataCacheItem<{keyTypeName}, {typeName}>, Prague.Core.ICacheClonable<{typeName}>, Prague.Core.IPragueMetadataSettable {{");

		GeneratePragueMetadataAndClone(sb, typeName, ctx);

		sb.AppendLine("    }");
		sb.AppendLine("}");

		return sb.ToString();
	}

	/// <summary>
	///   Generates Clone method implementation for external types used with DataCache&lt;T&gt;.
	/// </summary>
	private static string? GenerateCloneMethodForExternalType(INamedTypeSymbol typeSymbol, CompilationContext ctx) {
		var namespaceName = typeSymbol.ContainingNamespace.ToDisplayString();
		var typeName = typeSymbol.Name;
		var isRecord = typeSymbol.IsRecord;

		// Get all public properties that have both getter and setter
		var properties = typeSymbol.GetMembers()
			.OfType<IPropertySymbol>()
			.Where(p => p.DeclaredAccessibility == Accessibility.Public
			            && p.GetMethod != null
			            && p.SetMethod != null)
			.ToList();

		if (properties.Count == 0)
			return null;

		// For external types, we need to find a key property - check for DataCacheKey attribute
		// or use the first property as default
		var keyProperty = typeSymbol.GetMembers()
			.OfType<IPropertySymbol>()
			.FirstOrDefault(p => p.GetAttributes()
				.Any(a => a.AttributeClass?.ToDisplayString() == AttributeNames.DataCacheKey));

		string keyTypeName;
		if (keyProperty != null) {
			keyTypeName = keyProperty.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
		}
		else {
			// Try to get key type from IDataCacheItem interface
			var dataCacheItemInterface = typeSymbol.AllInterfaces
				.FirstOrDefault(i =>
					i.OriginalDefinition.ToDisplayString() == AttributeNames.DataCacheItem);

			if (dataCacheItemInterface != null && dataCacheItemInterface.TypeArguments.Length >= 2)
				keyTypeName = dataCacheItemInterface.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
			else
				// Default to string
				keyTypeName = "string";
		}

		var sb = new StringBuilder();
		sb.AppendLine("// <auto-generated/>");
		sb.AppendLine("// This file was generated by Prague.Codegen. DO NOT EDIT!");
		sb.AppendLine("#nullable enable");
		sb.AppendLine("#pragma warning disable CS1591, CS8601, CS8604, CS8625, CS8619");
		sb.AppendLine();
		sb.AppendLine($"namespace {namespaceName} {{");

		// Use appropriate keyword for class or record
		var typeKeyword = isRecord ? "partial record" : "partial class";
		sb.AppendLine(
			$"    public {typeKeyword} {typeName} : Prague.Core.ICacheClonable<{typeName}>, Prague.Core.IPragueMetadataSettable {{");

		GeneratePragueMetadataAndClone(sb, typeName, ctx);

		sb.AppendLine("    }");
		sb.AppendLine("}");

		return sb.ToString();
	}

	private static string? GenerateDeepCloneExpression(IPropertySymbol property, string sourceVariable,
		HashSet<string>? clonableTypes, SourceProductionContext context, Compilation? compilation = null) {
		var propertyType = property.Type;
		var propertyName = $"{sourceVariable}.{property.Name}";

		// Handle nullable types
		var isNullable = propertyType.NullableAnnotation == NullableAnnotation.Annotated;
		// Strip the nullable annotation to get the underlying type for lookups
		var underlyingType = propertyType.WithNullableAnnotation(NullableAnnotation.NotAnnotated);

		// A container of containers (Dictionary<K, List<V>>, List<List<T>>, ...): cloned level by level
		if (HasNestedContainer(underlyingType))
			return GenerateValueCloneExpression(underlyingType, propertyName, clonableTypes, compilation, 0);

		// Check if it's a dictionary type
		if (IsDictionaryType(underlyingType, out var keyType, out var valueType)) {
			var result = GenerateDictionaryClone(underlyingType, keyType!, valueType!, propertyName, isNullable,
				clonableTypes, context, property, compilation);
			if (result == null) return null; // Error was reported
			return result;
		}

		// Check if it's a HashSet type
		if (IsHashSetType(underlyingType, out var elementType)) {
			var result = GenerateHashSetClone(underlyingType, elementType!, propertyName, isNullable, clonableTypes, context,
				property, compilation);
			if (result == null) return null; // Error was reported
			return result;
		}

		// Check if it's a collection type
		if (IsCollectionType(underlyingType, out elementType)) {
			var result = GenerateCollectionClone(underlyingType, elementType!, propertyName, isNullable, clonableTypes,
				context, property, compilation);
			if (result == null) return null; // Error was reported
			return result;
		}

		// For value types and strings (immutable), just copy
		if (underlyingType.IsValueType || underlyingType.SpecialType == SpecialType.System_String) return propertyName;

		// For all other reference types, check if they have a clone method
		var fullTypeName = underlyingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
		if (clonableTypes != null && clonableTypes.Contains(fullTypeName)) {
			// Type has a generated clone method
			// Always use null check for reference types, even if not explicitly nullable
			// This handles cases where non-nullable properties may not be initialized

			// Check if this is a polymorphic type (abstract class, interface, or non-sealed base class with inheritors)
			var isAbstractOrInterface = (underlyingType.TypeKind == TypeKind.Class && underlyingType.IsAbstract) ||
			                            underlyingType.TypeKind == TypeKind.Interface;

			var hasInheritors = false;
			if (compilation != null && underlyingType is INamedTypeSymbol namedTypeSymbol &&
			    underlyingType.TypeKind == TypeKind.Class && !namedTypeSymbol.IsSealed) {
				var derivedTypes = FindAllDerivedTypes(namedTypeSymbol, compilation);
				hasInheritors = derivedTypes.Count > 0;
			}

			if (isAbstractOrInterface || hasInheritors) {
				// Generate hierarchy-specific method name for polymorphic types
				var typeName = underlyingType is INamedTypeSymbol named ? named.Name : underlyingType.Name;
				var methodSuffix = typeName.Replace("<", "_").Replace(">", "_").Replace(",", "_");
				return
					$"{propertyName} == null ? null! : {GetHelperNamespace(compilation)}.{GetCloneHelperClass(compilation)}.ClonePolymorphic_{methodSuffix}({propertyName})";
			}

			// Concrete type - use regular Clone
			return $"{propertyName} == null ? null! : {GetHelperNamespace(compilation)}.{GetCloneHelperClass(compilation)}.Clone({propertyName})";
		}

		// Type doesn't have a clone method - just copy the reference
		return propertyName;
	}

	private static bool IsCollectionType(ITypeSymbol type, out ITypeSymbol? elementType) {
		elementType = null;

		if (type is not INamedTypeSymbol namedType) {
			// Handle array types
			if (type is IArrayTypeSymbol arrayType) {
				elementType = arrayType.ElementType;
				return true;
			}

			return false;
		}

		// Check for common collection interfaces and types
		var typeName = namedType.OriginalDefinition.ToDisplayString();

		if (typeName.StartsWith("System.Collections.Generic.List<") ||
		    typeName.StartsWith("System.Collections.Generic.IList<") ||
		    typeName.StartsWith("System.Collections.Generic.ICollection<") ||
		    typeName.StartsWith("System.Collections.Generic.IEnumerable<"))
			if (namedType.TypeArguments.Length > 0) {
				elementType = namedType.TypeArguments[0];
				return true;
			}

		return false;
	}

	private static string? GenerateCollectionClone(ITypeSymbol collectionType, ITypeSymbol elementType,
		string propertyName, bool isNullable, HashSet<string>? clonableTypes, SourceProductionContext context,
		IPropertySymbol property, Compilation? compilation = null) {
		var elementTypeName = elementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

		// Determine cloning strategy for elements
		var isValueType = elementType.IsValueType;
		var isString = elementType.SpecialType == SpecialType.System_String;
		var elementIsNullable = elementType.NullableAnnotation == NullableAnnotation.Annotated;

		// Check if element type is 'object' or 'dynamic' - these cannot be cloned
		if (!isValueType && !isString &&
		    (elementType.SpecialType == SpecialType.System_Object || elementType.TypeKind == TypeKind.Dynamic)) {
			var diagnostic = Diagnostic.Create(
				new DiagnosticDescriptor(
					"CACHE006",
					"Cannot clone collection with object or dynamic element type",
					"Property '{0}' has type '{1}' with 'object' or 'dynamic' elements. Collections with 'object' or 'dynamic' cannot be cloned safely. Use a concrete type instead.",
					"DataCache",
					DiagnosticSeverity.Error,
					true),
				property.Locations.FirstOrDefault(),
				property.Name,
				collectionType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
			context.ReportDiagnostic(diagnostic);
			return null;
		}

		string cloneExpression;

		// Handle arrays
		if (collectionType is IArrayTypeSymbol) {
			if (isValueType || isString) {
				// For value types/strings, use Array.Clone for performance
				cloneExpression = $"(({elementTypeName}[])({propertyName}.Clone()))";
			}
			else {
				// Reference types - check if they have a clone method
				var elementFullTypeName = elementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
				if (clonableTypes != null && clonableTypes.Contains(elementFullTypeName)) {
					var isAbstractOrInterface = (elementType.TypeKind == TypeKind.Class && elementType.IsAbstract) ||
					                            elementType.TypeKind == TypeKind.Interface;

					// Generate hierarchy-specific method name for polymorphic types
					string cloneMethod;
					if (isAbstractOrInterface) {
						var typeName = elementType is INamedTypeSymbol named ? named.Name : elementType.Name;
						var methodSuffix = typeName.Replace("<", "_").Replace(">", "_").Replace(",", "_");
						cloneMethod = $"ClonePolymorphic_{methodSuffix}";
					}
					else {
						cloneMethod = "Clone";
					}

					if (elementIsNullable)
						cloneExpression =
							$"System.Array.ConvertAll({propertyName}, x => {{ {elementFullTypeName}? typed = x; return typed == null ? null : {GetHelperNamespace(compilation)}.{GetCloneHelperClass(compilation)}.{cloneMethod}(typed); }})";
					else
						cloneExpression =
							$"System.Array.ConvertAll({propertyName}, x => {{ {elementFullTypeName} typed = x; return typed == null ? null : {GetHelperNamespace(compilation)}.{GetCloneHelperClass(compilation)}.{cloneMethod}(typed); }})";
				}
				else {
					// Element type doesn't have a clone method - just copy references
					cloneExpression = $"System.Array.ConvertAll({propertyName}, x => x)";
				}
			}
		}
		else {
			// Handle List<T> and other collection types
			var collectionTypeName = collectionType is INamedTypeSymbol namedCollection
				? namedCollection.OriginalDefinition.ToDisplayString()
				: string.Empty;

			var isListType = collectionTypeName.StartsWith("System.Collections.Generic.List<");
			var isIListType = collectionTypeName.StartsWith("System.Collections.Generic.IList<");
			var isICollectionType = collectionTypeName.StartsWith("System.Collections.Generic.ICollection<");

			// Only use CollectionsMarshal.AsSpan for concrete List<T> (not interfaces like IList<T> or ICollection<T>)
			if (isListType) {
				if (isValueType || isString) {
					// Value types and strings - use ToList for simple copy (List constructor already optimizes for List<T>)
					cloneExpression = $"new System.Collections.Generic.List<{elementTypeName}>({propertyName})";
				}
				else {
					// Reference types - check if they have a clone method
					var elementFullTypeName = elementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
					if (clonableTypes != null && clonableTypes.Contains(elementFullTypeName)) {
						var isAbstractOrInterface = (elementType.TypeKind == TypeKind.Class && elementType.IsAbstract) ||
						                            elementType.TypeKind == TypeKind.Interface;

						// Generate hierarchy-specific method name for polymorphic types
						string cloneMethod;
						if (isAbstractOrInterface) {
							var typeName = elementType is INamedTypeSymbol named ? named.Name : elementType.Name;
							var methodSuffix = typeName.Replace("<", "_").Replace(">", "_").Replace(",", "_");
							cloneMethod = $"ClonePolymorphic_{methodSuffix}";
						}
						else {
							cloneMethod = "Clone";
						}

						// Use ConvertAll which is optimized for List<T> and internally uses the span
						if (elementIsNullable)
							cloneExpression =
								$"{propertyName}.ConvertAll(x => x == null ? null : {GetHelperNamespace(compilation)}.{GetCloneHelperClass(compilation)}.{cloneMethod}(x))";
						else
							cloneExpression =
								$"{propertyName}.ConvertAll(x => x == null ? null : {GetHelperNamespace(compilation)}.{GetCloneHelperClass(compilation)}.{cloneMethod}(x))";
					}
					else {
						// Element type doesn't have a clone method - just copy references
						cloneExpression = $"new System.Collections.Generic.List<{elementTypeName}>({propertyName})";
					}
				}
			}
			else if (isIListType || isICollectionType) {
				// For IList<T> and ICollection<T>, check at runtime if it's actually a List<T> and use the optimized path
				// Use switch expression to avoid variable scope conflicts
				if (isValueType || isString) {
					cloneExpression =
						$"{propertyName} switch {{ System.Collections.Generic.List<{elementTypeName}> l => new System.Collections.Generic.List<{elementTypeName}>(l), _ => System.Linq.Enumerable.ToList({propertyName}) }}";
				}
				else {
					var elementFullTypeName = elementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
					if (clonableTypes != null && clonableTypes.Contains(elementFullTypeName)) {
						var isAbstractOrInterface = (elementType.TypeKind == TypeKind.Class && elementType.IsAbstract) ||
						                            elementType.TypeKind == TypeKind.Interface;

						// Generate hierarchy-specific method name for polymorphic types
						string cloneMethod;
						if (isAbstractOrInterface) {
							var typeName = elementType is INamedTypeSymbol named ? named.Name : elementType.Name;
							var methodSuffix = typeName.Replace("<", "_").Replace(">", "_").Replace(",", "_");
							cloneMethod = $"ClonePolymorphic_{methodSuffix}";
						}
						else {
							cloneMethod = "Clone";
						}

						if (elementIsNullable)
							cloneExpression =
								$"{propertyName} switch {{ System.Collections.Generic.List<{elementTypeName}> l => l.ConvertAll(x => x == null ? null : {GetHelperNamespace(compilation)}.{GetCloneHelperClass(compilation)}.{cloneMethod}(x)), _ => System.Linq.Enumerable.ToList(System.Linq.Enumerable.Select({propertyName}, x => x == null ? null : {GetHelperNamespace(compilation)}.{GetCloneHelperClass(compilation)}.{cloneMethod}(x))) }}";
						else
							cloneExpression =
								$"{propertyName} switch {{ System.Collections.Generic.List<{elementTypeName}> l => l.ConvertAll(x => x == null ? null : {GetHelperNamespace(compilation)}.{GetCloneHelperClass(compilation)}.{cloneMethod}(x)), _ => System.Linq.Enumerable.ToList(System.Linq.Enumerable.Select({propertyName}, x => x == null ? null : {GetHelperNamespace(compilation)}.{GetCloneHelperClass(compilation)}.{cloneMethod}(x))) }}";
					}
					else {
						cloneExpression =
							$"{propertyName} switch {{ System.Collections.Generic.List<{elementTypeName}> l => new System.Collections.Generic.List<{elementTypeName}>(l), _ => System.Linq.Enumerable.ToList({propertyName}) }}";
					}
				}
			}
			else {
				// Fallback to LINQ for other IEnumerable types
				if (isValueType || isString) {
					cloneExpression = $"System.Linq.Enumerable.ToList({propertyName})";
				}
				else {
					var elementFullTypeName = elementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
					if (clonableTypes != null && clonableTypes.Contains(elementFullTypeName)) {
						var isAbstractOrInterface = (elementType.TypeKind == TypeKind.Class && elementType.IsAbstract) ||
						                            elementType.TypeKind == TypeKind.Interface;

						// Generate hierarchy-specific method name for polymorphic types
						string cloneMethod;
						if (isAbstractOrInterface) {
							var typeName = elementType is INamedTypeSymbol named ? named.Name : elementType.Name;
							var methodSuffix = typeName.Replace("<", "_").Replace(">", "_").Replace(",", "_");
							cloneMethod = $"ClonePolymorphic_{methodSuffix}";
						}
						else {
							cloneMethod = "Clone";
						}

						if (elementIsNullable)
							cloneExpression =
								$"System.Linq.Enumerable.ToList(System.Linq.Enumerable.Select({propertyName}, x => x == null ? null : {GetHelperNamespace(compilation)}.{GetCloneHelperClass(compilation)}.{cloneMethod}(x)))";
						else
							cloneExpression =
								$"System.Linq.Enumerable.ToList(System.Linq.Enumerable.Select({propertyName}, x => x == null ? null : {GetHelperNamespace(compilation)}.{GetCloneHelperClass(compilation)}.{cloneMethod}(x)))";
					}
					else {
						cloneExpression = $"System.Linq.Enumerable.ToList({propertyName})";
					}
				}
			}
		}

		// Add null check for reference types (collections, dictionaries, hashsets)
		// Always add null check for collections, even if not explicitly nullable
		// This handles cases where non-nullable properties may not be initialized at runtime
		// Collections are always reference types, so always add null check
		return $"{propertyName} == null ? null : {cloneExpression}";
	}

	private static bool IsContainerType(ITypeSymbol type) =>
		IsDictionaryType(type, out _, out _) || IsHashSetType(type, out _) || IsCollectionType(type, out _);

	/// <summary>
	/// True for a dictionary whose values, or a set or collection whose elements, are themselves containers. Those are
	/// cloned and compared by <see cref="GenerateValueCloneExpression"/> and <see cref="GenerateValueEqualityExpression"/>,
	/// which recurse to any depth; the single-level paths would copy or compare the inner containers by reference.
	/// </summary>
	private static bool HasNestedContainer(ITypeSymbol type) {
		type = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
		if (IsDictionaryType(type, out _, out var valueType))
			return IsContainerType(valueType!.WithNullableAnnotation(NullableAnnotation.NotAnnotated));
		if (IsHashSetType(type, out var setElementType))
			return IsContainerType(setElementType!.WithNullableAnnotation(NullableAnnotation.NotAnnotated));
		if (IsCollectionType(type, out var elementType))
			return IsContainerType(elementType!.WithNullableAnnotation(NullableAnnotation.NotAnnotated));
		return false;
	}

	private static bool IsImmutableValue(ITypeSymbol type) =>
		type.SpecialType == SpecialType.System_String || (type.IsValueType && !IsContainerType(type));

	private static string HelperMethodName(ITypeSymbol type, string prefix, Compilation? compilation) {
		var isAbstractOrInterface = (type.TypeKind == TypeKind.Class && type.IsAbstract) || type.TypeKind == TypeKind.Interface;
		var hasInheritors = compilation != null && type is INamedTypeSymbol named && type.TypeKind == TypeKind.Class &&
		                    !named.IsSealed && FindAllDerivedTypes(named, compilation).Count > 0;
		if (!isAbstractOrInterface && !hasInheritors)
			return prefix;
		var typeName = type is INamedTypeSymbol namedType ? namedType.Name : type.Name;
		return $"{prefix}Polymorphic_{typeName.Replace("<", "_").Replace(">", "_").Replace(",", "_")}";
	}

	/// <summary>
	/// A deep-clone expression for <paramref name="expression"/> of <paramref name="type"/>, recursing through dictionaries,
	/// sets, arrays and lists to any depth. <paramref name="depth"/> keeps nested lambda parameters distinct.
	/// </summary>
	private static string GenerateValueCloneExpression(ITypeSymbol type, string expression, HashSet<string>? clonableTypes,
		Compilation? compilation, int depth) {
		type = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
		var helper = $"{GetHelperNamespace(compilation)}.{GetCloneHelperClass(compilation)}";
		var item = $"v{depth}";

		if (IsDictionaryType(type, out var keyType, out var valueType)) {
			var keyName = keyType!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
			var valueName = valueType!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
			if (IsImmutableValue(valueType))
				return $"({expression} == null ? null! : new System.Collections.Generic.Dictionary<{keyName}, {valueName}>({expression}))";
			var cloneValue = GenerateValueCloneExpression(valueType, item, clonableTypes, compilation, depth + 1);
			return $"({expression} == null ? null! : {helper}.CloneDictionaryValues({expression}, {item} => {cloneValue}))";
		}

		if (IsHashSetType(type, out var setElementType)) {
			var elementName = setElementType!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
			if (IsImmutableValue(setElementType))
				return $"({expression} == null ? null! : new System.Collections.Generic.HashSet<{elementName}>({expression}))";
			var cloneElement = GenerateValueCloneExpression(setElementType, item, clonableTypes, compilation, depth + 1);
			return $"({expression} == null ? null! : new System.Collections.Generic.HashSet<{elementName}>(System.Linq.Enumerable.Select({expression}, {item} => {cloneElement})))";
		}

		if (IsCollectionType(type, out var elementType)) {
			var elementName = elementType!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
			var immutable = IsImmutableValue(elementType);
			if (type is IArrayTypeSymbol) {
				if (immutable)
					return $"({expression} == null ? null! : ({elementName}[]){expression}.Clone())";
				var cloneArrayElement = GenerateValueCloneExpression(elementType, item, clonableTypes, compilation, depth + 1);
				return $"({expression} == null ? null! : System.Array.ConvertAll({expression}, {item} => {cloneArrayElement}))";
			}
			if (immutable)
				return $"({expression} == null ? null! : new System.Collections.Generic.List<{elementName}>({expression}))";
			var cloneElement = GenerateValueCloneExpression(elementType, item, clonableTypes, compilation, depth + 1);
			return $"({expression} == null ? null! : System.Linq.Enumerable.ToList(System.Linq.Enumerable.Select({expression}, {item} => {cloneElement})))";
		}

		if (IsImmutableValue(type))
			return expression;

		var fullTypeName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
		if (clonableTypes != null && clonableTypes.Contains(fullTypeName))
			return $"({expression} == null ? null! : {helper}.{HelperMethodName(type, "Clone", compilation)}({expression}))";

		// No clone method: the reference is shared, as for a single-level container of such a type
		return expression;
	}

	/// <summary>
	/// A content-equality expression for two values of <paramref name="type"/>, recursing through dictionaries, sets,
	/// arrays and lists to any depth. Uses <c>forceDeep</c> from the enclosing generated Equals.
	/// </summary>
	private static string GenerateValueEqualityExpression(ITypeSymbol type, string left, string right,
		HashSet<string>? equalityTypes, Compilation? compilation, int depth) {
		type = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
		var l = $"l{depth}";
		var r = $"r{depth}";

		if (IsDictionaryType(type, out _, out var valueType)) {
			var valueEquals = GenerateValueEqualityExpression(valueType!, l, r, equalityTypes, compilation, depth + 1);
			return $"(({left} == null && {right} == null) || ({left} != null && {right} != null && Prague.Core.Utils.CompareUtils.CompareDictionaries({left}, {right}, ({l}, {r}) => {valueEquals})))";
		}

		if (IsHashSetType(type, out _))
			return $"(({left} == null && {right} == null) || ({left} != null && {right} != null && {left}.SetEquals({right})))";

		if (IsCollectionType(type, out var elementType)) {
			if (IsImmutableValue(elementType!))
				return $"(({left} == null && {right} == null) || ({left} != null && {right} != null && System.Linq.Enumerable.SequenceEqual({left}, {right})))";
			var elementEquals = GenerateValueEqualityExpression(elementType!, l, r, equalityTypes, compilation, depth + 1);
			return $"(({left} == null && {right} == null) || ({left} != null && {right} != null && System.Linq.Enumerable.Count({left}) == System.Linq.Enumerable.Count({right}) && System.Linq.Enumerable.All(System.Linq.Enumerable.Zip({left}, {right}, ({l}, {r}) => {elementEquals}), x{depth} => x{depth})))";
		}

		var fullTypeName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
		if (equalityTypes != null && equalityTypes.Contains(fullTypeName))
			return $"(({left} == null && {right} == null) || ({left} != null && {right} != null && {GetHelperNamespace(compilation)}.{GetEqualityHelperClass(compilation)}.{HelperMethodName(type, "Equals", compilation)}({left}, {right}, forceDeep)))";

		return $"System.Collections.Generic.EqualityComparer<{fullTypeName}>.Default.Equals({left}, {right})";
	}

	private static bool IsDictionaryType(ITypeSymbol type, out ITypeSymbol? keyType, out ITypeSymbol? valueType) {
		keyType = null;
		valueType = null;

		if (type is not INamedTypeSymbol namedType)
			return false;

		// Check for Dictionary<TKey, TValue> and IDictionary<TKey, TValue>
		var typeName = namedType.OriginalDefinition.ToDisplayString();

		if (typeName.StartsWith("System.Collections.Generic.Dictionary<") ||
		    typeName.StartsWith("System.Collections.Generic.IDictionary<"))
			if (namedType.TypeArguments.Length == 2) {
				keyType = namedType.TypeArguments[0];
				valueType = namedType.TypeArguments[1];
				return true;
			}

		return false;
	}

	private static bool IsHashSetType(ITypeSymbol type, out ITypeSymbol? elementType) {
		elementType = null;

		if (type is not INamedTypeSymbol namedType)
			return false;

		// Check for HashSet<T> and ISet<T>
		var typeName = namedType.OriginalDefinition.ToDisplayString();

		if (typeName.StartsWith("System.Collections.Generic.HashSet<") ||
		    typeName.StartsWith("System.Collections.Generic.ISet<"))
			if (namedType.TypeArguments.Length == 1) {
				elementType = namedType.TypeArguments[0];
				return true;
			}

		return false;
	}

	private static string? GenerateDictionaryClone(ITypeSymbol dictionaryType, ITypeSymbol keyType, ITypeSymbol valueType,
		string propertyName, bool isNullable, HashSet<string>? clonableTypes, SourceProductionContext context,
		IPropertySymbol property, Compilation? compilation = null) {
		var keyTypeName = keyType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
		var valueTypeName = valueType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

		// Determine cloning strategy for keys and values
		var keyIsValueType = keyType.IsValueType || keyType.SpecialType == SpecialType.System_String;
		var valueIsValueType = valueType.IsValueType || valueType.SpecialType == SpecialType.System_String;
		var valueIsNullable = valueType.NullableAnnotation == NullableAnnotation.Annotated;

		// Check if value type is 'object' or 'dynamic' - these cannot be cloned
		if (!valueIsValueType &&
		    (valueType.SpecialType == SpecialType.System_Object || valueType.TypeKind == TypeKind.Dynamic)) {
			var diagnostic = Diagnostic.Create(
				new DiagnosticDescriptor(
					"CACHE005",
					"Cannot clone Dictionary with object or dynamic value type",
					"Property '{0}' has type '{1}' with 'object' or 'dynamic' values. Collections with 'object' or 'dynamic' cannot be cloned safely. Use a concrete type instead.",
					"DataCache",
					DiagnosticSeverity.Error,
					true),
				property.Locations.FirstOrDefault(),
				property.Name,
				dictionaryType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
			context.ReportDiagnostic(diagnostic);
			return null;
		}

		string cloneExpression;

		// OPTIMIZATION: If value is unmanaged (value type without refs) OR string (immutable),
		// use Dictionary copy constructor - it's fastest (uses Array.Copy internally)
		if (valueIsValueType) {
			cloneExpression = $"new System.Collections.Generic.Dictionary<{keyTypeName}, {valueTypeName}>({propertyName})";
		}
		else {
			// Value is a reference type - check if it needs deep cloning
			var valueFullTypeName = valueType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
			var needsDeepClone = clonableTypes != null && clonableTypes.Contains(valueFullTypeName);

			if (!needsDeepClone) {
				// Reference type doesn't need cloning - use copy constructor (shallow copy)
				cloneExpression = $"new System.Collections.Generic.Dictionary<{keyTypeName}, {valueTypeName}>({propertyName})";
			}
			else {
				// Value needs deep cloning - use helper method with dynamic dispatch
				// The helper methods (CloneDictionary/CloneDictionaryWithNullableValues) are optimized:
				// - Pre-allocate with exact capacity (source.Count)
				// - Use foreach enumeration (efficient for dictionaries)
				// - Dynamic dispatch to call the correct Clone method
				var cloneMethodName = valueIsNullable ? "CloneDictionaryWithNullableValues" : "CloneDictionary";
				cloneExpression = $"{GetHelperNamespace(compilation)}.{GetCloneHelperClass(compilation)}.{cloneMethodName}({propertyName})";
			}
		}

		// Add null check if nullable
		if (isNullable) return $"{propertyName} == null ? null : {cloneExpression}";

		return cloneExpression;
	}

	private static string GenerateDictionaryEqualityCheck(ITypeSymbol keyType, ITypeSymbol valueType, string leftProp, string rightProp,
		HashSet<string>? equalityTypes = null, Compilation? compilation = null) {
		// Determine if we need deep equality for values
		var valueIsValueType = valueType.IsValueType || valueType.SpecialType == SpecialType.System_String;
		var valueFullTypeName = valueType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
		var keyFullTypeName = keyType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
		var needsDeepEquality = equalityTypes != null && equalityTypes.Contains(valueFullTypeName);

		// For simple value types (primitives, strings) without custom equality, use SequenceEqual (JIT optimized)
		if (valueIsValueType && !needsDeepEquality)
			return $"(({leftProp} == null && {rightProp} == null) || ({leftProp} != null && {rightProp} != null && {leftProp}.Count == {rightProp}.Count && System.Linq.Enumerable.SequenceEqual({leftProp}, {rightProp})))";

		// For types with custom equality (in equalityTypes), use IValueComparer overload
		if (needsDeepEquality) {
			var helperNamespace = GetHelperNamespace(compilation);
			return $"(({leftProp} == null && {rightProp} == null) || ({leftProp} != null && {rightProp} != null && Prague.Core.Utils.CompareUtils.CompareDictionaries<{keyFullTypeName}, {valueFullTypeName}, {helperNamespace}.{GetEqualityHelperClass(compilation)}>({leftProp}, {rightProp}, forceDeep)))";
		}

		// For reference types without custom equality, use default comparer
		return $"(({leftProp} == null && {rightProp} == null) || ({leftProp} != null && {rightProp} != null && Prague.Core.Utils.CompareUtils.CompareDictionaries({leftProp}, {rightProp})))";
	}

	private static string? GenerateHashSetClone(ITypeSymbol hashSetType, ITypeSymbol elementType,
		string propertyName, bool isNullable, HashSet<string>? clonableTypes, SourceProductionContext context,
		IPropertySymbol property, Compilation? compilation = null) {
		var elementTypeName = elementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

		// Determine cloning strategy for elements
		var isValueType = elementType.IsValueType || elementType.SpecialType == SpecialType.System_String;
		var elementIsNullable = elementType.NullableAnnotation == NullableAnnotation.Annotated;

		// Check if element type is 'object' or 'dynamic' - these cannot be cloned
		if (!isValueType &&
		    (elementType.SpecialType == SpecialType.System_Object || elementType.TypeKind == TypeKind.Dynamic)) {
			var diagnostic = Diagnostic.Create(
				new DiagnosticDescriptor(
					"CACHE007",
					"Cannot clone HashSet with object or dynamic element type",
					"Property '{0}' has type '{1}' with 'object' or 'dynamic' elements. Collections with 'object' or 'dynamic' cannot be cloned safely. Use a concrete type instead.",
					"DataCache",
					DiagnosticSeverity.Error,
					true),
				property.Locations.FirstOrDefault(),
				property.Name,
				hashSetType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
			context.ReportDiagnostic(diagnostic);
			return null;
		}

		string cloneExpression;

		// If elements are value types or strings, simple copy
		if (isValueType) {
			cloneExpression = $"new System.Collections.Generic.HashSet<{elementTypeName}>({propertyName})";
		}
		else {
			// Reference types - check if they have a clone method
			var elementFullTypeName = elementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
			string selectExpression;

			if (clonableTypes != null && clonableTypes.Contains(elementFullTypeName)) {
				// Element type has a generated clone method
				// Check if this is an abstract class or interface
				var isAbstractOrInterface = (elementType.TypeKind == TypeKind.Class && elementType.IsAbstract) ||
				                            elementType.TypeKind == TypeKind.Interface;

				// Generate hierarchy-specific method name for polymorphic types
				string cloneMethod;
				if (isAbstractOrInterface) {
					var typeName = elementType is INamedTypeSymbol named ? named.Name : elementType.Name;
					var methodSuffix = typeName.Replace("<", "_").Replace(">", "_").Replace(",", "_");
					cloneMethod = $"ClonePolymorphic_{methodSuffix}";
				}
				else {
					cloneMethod = "Clone";
				}

				if (elementIsNullable)
					selectExpression =
						$"x => {{ {elementFullTypeName}? typed = x; return typed == null ? null : {GetHelperNamespace(compilation)}.{GetCloneHelperClass(compilation)}.{cloneMethod}(typed); }}";
				else
					selectExpression =
						$"x => {{ {elementFullTypeName} typed = x; return {GetHelperNamespace(compilation)}.{GetCloneHelperClass(compilation)}.{cloneMethod}(typed); }}";
			}
			else {
				// Element type doesn't have a clone method - just copy references
				selectExpression = "x => x";
			}

			cloneExpression =
				$"new System.Collections.Generic.HashSet<{elementTypeName}>(System.Linq.Enumerable.Select({propertyName}, {selectExpression}))";
		}

		// Add null check if nullable
		if (isNullable) return $"{propertyName} == null ? null : {cloneExpression}";

		return cloneExpression;
	}
}
