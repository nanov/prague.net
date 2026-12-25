namespace Prague.Codegen;

using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

public partial class CacheGenerator {
	private static void ExecuteEqualityMethods(Compilation compilation, ImmutableArray<TypeDeclarationSyntax> types,
		SourceProductionContext context) {
		if (types.IsDefaultOrEmpty)
			return;

		var processedTypes = new HashSet<string>();
		var typesWithDataCache = new List<INamedTypeSymbol>();
		var externalTypeSymbols = new List<INamedTypeSymbol>(); // Types from DataCache<T>
		var allReferencedTypes = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);

		// First pass: collect all types with [DataCache] and external types from [DataCache<T>]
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
				typesWithDataCache.Add(typeSymbol);
				CollectReferencedTypes(typeSymbol, allReferencedTypes, context, typeSymbol, compilation);
				continue;
			}

			// Check for [DataCache<T>] attribute and collect the external type
			var genericAttribute = FindAttribute(typeSymbol, AttributeNames.DataCacheGeneric, useOriginalDefinition: true);

			if (genericAttribute != null) {
				var itemTypeSymbol = GetGenericTypeArgument(genericAttribute);
				if (itemTypeSymbol != null) {
					// Skip if item type already has [DataCache] - it's already handled by typesWithDataCache
					var itemHasDataCache = FindAttribute(itemTypeSymbol, AttributeNames.DataCache) != null;
					if (itemHasDataCache)
						continue;

					var externalTypeId = $"{itemTypeSymbol.ContainingNamespace.ToDisplayString()}.{itemTypeSymbol.Name}";
					if (processedTypes.Add(externalTypeId)) {
						externalTypeSymbols.Add(itemTypeSymbol);
						CollectReferencedTypes(itemTypeSymbol, allReferencedTypes, context, itemTypeSymbol, compilation);
					}
				}
			}
		}

		if (typesWithDataCache.Count == 0 && externalTypeSymbols.Count == 0)
			return;

		// Generate centralized equality helper class for all referenced types
		var helperSource = GenerateCacheEqualityHelper(allReferencedTypes.ToList(), compilation);
		context.AddSource($"Prague.Core.{GetEqualityHelperClass(compilation)}.g.cs", SourceText.From(helperSource, Encoding.UTF8));

		// Generate Equals() and GetHashCode() overrides for types with [DataCache]
		foreach (var typeSymbol in typesWithDataCache) {
			var source = GenerateEqualityMethods(typeSymbol, compilation);
			if (source != null) {
				var hintName =
					$"{typeSymbol.ContainingNamespace.ToDisplayString().Replace(".", "_")}_{typeSymbol.Name}.Equality.g.cs";
				context.AddSource(hintName, SourceText.From(source, Encoding.UTF8));
			}
		}

		// Generate Equals() and GetHashCode() for external types from [DataCache<T>]
		// Only for types that DON'T already have [DataCache] (those are handled above)
		foreach (var externalType in externalTypeSymbols) {
			var source = GenerateEqualityMethodsForExternalType(externalType, compilation);
			if (source != null) {
				var hintName =
					$"{externalType.ContainingNamespace.ToDisplayString().Replace(".", "_")}_{externalType.Name}.Equality.g.cs";
				context.AddSource(hintName, SourceText.From(source, Encoding.UTF8));
			}
		}
	}

	private static void CollectReferencedTypes(INamedTypeSymbol typeSymbol, HashSet<INamedTypeSymbol> collectedTypes,
		SourceProductionContext context, INamedTypeSymbol rootType, Compilation compilation) {
		if (!collectedTypes.Add(typeSymbol))
			return; // Already processed

		// If this is a polymorphic type (abstract class, interface, or non-sealed base class with inheritors),
		// also collect all derived/implementing types
		var isAbstractOrInterface = (typeSymbol.TypeKind == TypeKind.Class && typeSymbol.IsAbstract) ||
		                            typeSymbol.TypeKind == TypeKind.Interface;
		var hasInheritors = false;
		if (typeSymbol.TypeKind == TypeKind.Class && !typeSymbol.IsSealed) {
			var derivedCheck = FindAllDerivedTypes(typeSymbol, compilation);
			hasInheritors = derivedCheck.Count > 0;
		}

		if (isAbstractOrInterface || hasInheritors) {
			var derivedTypes = FindAllDerivedTypes(typeSymbol, compilation);
			foreach (var derivedType in derivedTypes)
				CollectReferencedTypes(derivedType, collectedTypes, context, rootType, compilation);
		}

		// Get all properties (for cloning, we include all properties regardless of DataCacheIgnoreEquality)
		var properties = typeSymbol.GetMembers()
			.OfType<IPropertySymbol>()
			.Where(p => p.DeclaredAccessibility == Accessibility.Public
			            && p.GetMethod != null)
			.ToList();

		foreach (var prop in properties)
			CollectFromType(prop.Type, collectedTypes, context, rootType, compilation);
	}

	/// <summary>
	/// Collects the types a property type refers to. A dictionary, set or collection is unwrapped, recursively, to its
	/// key, value and element types: a container is never collected itself, or its own members (a list's indexer and
	/// <c>Capacity</c>) would be walked as if it were a user type.
	/// </summary>
	private static void CollectFromType(ITypeSymbol type, HashSet<INamedTypeSymbol> collectedTypes,
		SourceProductionContext context, INamedTypeSymbol rootType, Compilation compilation) {
		// Strip nullable annotation to get the underlying type
		type = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);

		if (IsDictionaryType(type, out var keyType, out var valueType)) {
			CollectFromType(keyType!, collectedTypes, context, rootType, compilation);
			CollectFromType(valueType!, collectedTypes, context, rootType, compilation);
		}
		else if (IsHashSetType(type, out var setElementType)) {
			CollectFromType(setElementType!, collectedTypes, context, rootType, compilation);
		}
		else if (IsCollectionType(type, out var elementType)) {
			CollectFromType(elementType!, collectedTypes, context, rootType, compilation);
		}
		else if (type is INamedTypeSymbol namedType && ShouldCollectType(namedType)) {
			// Recursively collect nested types (classes and structs with reference fields)
			CollectReferencedTypes(namedType, collectedTypes, context, rootType, compilation);
		}
	}

	/// <summary>
	/// Determines if a type should be collected for equality/clone generation.
	/// Returns true for reference types (except string) and structs containing reference fields.
	/// </summary>
	private static bool ShouldCollectType(INamedTypeSymbol type) {
		// Skip strings - they have built-in equality
		if (type.SpecialType == SpecialType.System_String)
			return false;

		// Always collect reference types (classes)
		if (!type.IsValueType)
			return true;

		// For structs, check if they contain reference type fields/properties
		return ContainsReferenceTypes(type, new HashSet<string>());
	}

	/// <summary>
	/// Checks if a struct type contains any reference type fields or properties.
	/// </summary>
	private static bool ContainsReferenceTypes(INamedTypeSymbol structType, HashSet<string> visited) {
		// Prevent infinite recursion for cyclic types
		var typeKey = structType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
		if (!visited.Add(typeKey))
			return false;

		var members = structType.GetMembers();

		// Check properties
		foreach (var prop in members.OfType<IPropertySymbol>()) {
			if (prop.DeclaredAccessibility != Accessibility.Public || prop.GetMethod == null)
				continue;

			var propType = prop.Type;
			if (!propType.IsValueType && propType.SpecialType != SpecialType.System_String)
				return true;

			// Check for collections containing reference types
			if (IsDictionaryType(propType, out _, out var valueType) && valueType != null &&
			    !valueType.IsValueType && valueType.SpecialType != SpecialType.System_String)
				return true;

			if (IsCollectionType(propType, out var elementType) && elementType != null &&
			    !elementType.IsValueType && elementType.SpecialType != SpecialType.System_String)
				return true;

			// Recursively check nested structs
			if (propType is INamedTypeSymbol namedPropType && namedPropType.IsValueType &&
			    namedPropType.SpecialType == SpecialType.None && ContainsReferenceTypes(namedPropType, visited))
				return true;
		}

		return false;
	}

	private static List<INamedTypeSymbol> FindAllDerivedTypes(INamedTypeSymbol baseType, Compilation compilation) {
		var derivedTypes = new List<INamedTypeSymbol>();

		// Get all types from source files in the current compilation
		var sourceTypes = compilation.SyntaxTrees
			.SelectMany(tree => {
				var root = tree.GetRoot();
				return root.DescendantNodes().OfType<TypeDeclarationSyntax>();
			})
			.Select(syntax => {
				var semanticModel = compilation.GetSemanticModel(syntax.SyntaxTree);
				return semanticModel.GetDeclaredSymbol(syntax);
			})
			.OfType<INamedTypeSymbol>()
			.ToList();

		// Also get types from referenced assemblies
		var referencedTypes = new List<INamedTypeSymbol>();
		foreach (var reference in compilation.SourceModule.ReferencedAssemblySymbols)
			try {
				CollectTypesFromNamespace(reference.GlobalNamespace, referencedTypes);
			}
			catch {
				// Ignore errors when scanning assemblies
			}

		var allTypes = sourceTypes.Concat(referencedTypes).ToList();

		// Check if base type is interface or abstract class
		var isInterface = baseType.TypeKind == TypeKind.Interface;

		foreach (var type in allTypes) {
			// Must be a concrete class (not abstract)
			if (type.TypeKind != TypeKind.Class || type.IsAbstract)
				continue;

			// Check inheritance/implementation
			var isDerived = isInterface
				? ImplementsInterface(type, baseType)
				: InheritsFrom(type, baseType);

			if (isDerived)
				derivedTypes.Add(type);
		}

		// Order by inheritance depth (most derived first) for proper switch pattern matching
		// When we have NodeC : NodeA : BaseNode, NodeC must come before NodeA in the switch
		derivedTypes = derivedTypes
			.OrderByDescending(t => GetInheritanceDepth(t, baseType))
			.ToList();

		return derivedTypes;
	}

	private static void CollectTypesFromNamespace(INamespaceSymbol ns, List<INamedTypeSymbol> types) {
		foreach (var type in ns.GetTypeMembers()) {
			types.Add(type);
			// Also collect nested types
			CollectNestedTypes(type, types);
		}

		foreach (var nestedNs in ns.GetNamespaceMembers()) CollectTypesFromNamespace(nestedNs, types);
	}

	private static void CollectNestedTypes(INamedTypeSymbol type, List<INamedTypeSymbol> types) {
		foreach (var nested in type.GetTypeMembers()) {
			types.Add(nested);
			CollectNestedTypes(nested, types);
		}
	}

	private static int GetInheritanceDepth(INamedTypeSymbol type, INamedTypeSymbol baseType) {
		var depth = 0;
		var current = type.BaseType;
		while (current != null && !SymbolEqualityComparer.Default.Equals(current, baseType)) {
			depth++;
			current = current.BaseType;
		}

		return depth;
	}

	private static int GetAbsoluteInheritanceDepth(INamedTypeSymbol type) {
		var depth = 0;
		var current = type.BaseType;
		while (current != null) {
			depth++;
			current = current.BaseType;
		}

		return depth;
	}

	private static bool ImplementsInterface(INamedTypeSymbol type, INamedTypeSymbol interfaceType) {
		return type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, interfaceType));
	}

	private static bool InheritsFrom(INamedTypeSymbol type, INamedTypeSymbol baseType) {
		var current = type.BaseType;
		while (current != null) {
			if (SymbolEqualityComparer.Default.Equals(current, baseType))
				return true;
			current = current.BaseType;
		}

		return false;
	}

	private static List<IPropertySymbol> GetAllProperties(INamedTypeSymbol typeSymbol) {
		var properties = new List<IPropertySymbol>();
		var propertyNames = new HashSet<string>();
		var current = typeSymbol;

		while (current != null && current.SpecialType != SpecialType.System_Object) {
			// Get properties declared on this type (for cloning, we include all properties regardless of DataCacheIgnoreEquality)
			var declaredProps = current.GetMembers()
				.OfType<IPropertySymbol>()
				.Where(p => p.DeclaredAccessibility == Accessibility.Public
				            && p.GetMethod != null)
				.ToList();

			// Only add properties that haven't been seen yet (excludes overridden base properties)
			foreach (var prop in declaredProps)
				if (propertyNames.Add(prop.Name))
					properties.Add(prop);

			current = current.BaseType;
		}

		return properties;
	}

	private static string GenerateCacheEqualityHelper(List<INamedTypeSymbol> typeSymbols, Compilation compilation) {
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
		sb.AppendLine("    using Prague.Core.Utils;");
		sb.AppendLine();

		// Collect concrete (non-abstract, non-interface) types for IValueComparer implementations
		var concreteTypes = typeSymbols
			.Where(t => t.TypeKind != TypeKind.Interface && !t.IsAbstract)
			.Select(t => t.ToDisplayString().TrimEnd('?'))
			.Distinct()
			.ToList();

		// Build class declaration with IValueComparer<T> interfaces
		sb.AppendLine("    /// <summary>");
		sb.AppendLine("    /// Generated helper class for equality comparison and hash code generation.");
		sb.AppendLine("    /// </summary>");
		sb.Append($"    internal sealed class {GetEqualityHelperClass(compilation)}");
		if (concreteTypes.Count > 0) {
			sb.AppendLine(" :");
			for (var i = 0; i < concreteTypes.Count; i++) {
				var typeName = concreteTypes[i];
				var comma = i < concreteTypes.Count - 1 ? "," : "";
				sb.AppendLine($"        IValueComparer<{typeName}>{comma}");
			}
		}
		sb.AppendLine("    {");

		// Create a set of types that have equality methods
		var equalityTypes = new HashSet<string>(typeSymbols.Select(t => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));

		// Track which polymorphic hierarchies we've already generated methods for
		var generatedPolymorphicHierarchies = new HashSet<string>();

		// Generate Equals method for each type
		foreach (var typeSymbol in typeSymbols) {
			var fullTypeName = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).TrimEnd('?');
			var typeName = typeSymbol.Name;

			// Get all public properties including inherited ones, minus the ones excluded from equality:
			// a [DataCacheIgnoreEquality] property must not make AddOrUpdate report Update (conditional updates).
			var properties = GetAllProperties(typeSymbol)
				.Where(p => !p.GetAttributes().Any(a =>
					a.AttributeClass?.ToDisplayString() == "Prague.Core.DataCacheIgnoreEqualityAttribute"))
				.ToList();

			if (properties.Count == 0)
				continue;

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
				// Generate generic Equals<T1, T2> for polymorphic types with runtime type discrimination
				var derivedTypes = FindAllDerivedTypes(typeSymbol, compilation);

				if (derivedTypes.Count == 0)
					// No derived types found - skip or generate error
					continue;

				// Check if we've already generated for this hierarchy
				var hierarchyKey = fullTypeName;
				if (!generatedPolymorphicHierarchies.Add(hierarchyKey)) continue; // Already generated for this hierarchy

				// Create a safe method suffix from the type name
				var methodSuffix = typeName.Replace("<", "_").Replace(">", "_").Replace(",", "_");

				sb.AppendLine();
				sb.AppendLine("        /// <summary>");
				sb.AppendLine(
					$"        /// Polymorphic equality for {DocText(fullTypeName)} hierarchy.");
				sb.AppendLine("        /// Uses runtime type discrimination to dispatch to concrete type equality.");
				sb.AppendLine($"        /// Supports: {DocText(fullTypeName)} and all derived types.");
				sb.AppendLine("        /// </summary>");
				sb.AppendLine($"        public static bool EqualsPolymorphic_{methodSuffix}<T1, T2>(T1? left, T2? right, bool forceDeep = false)");
				sb.AppendLine($"            where T1 : {fullTypeName}");
				sb.AppendLine($"            where T2 : {fullTypeName}");
				sb.AppendLine("        {");
				sb.AppendLine("            if (!forceDeep && ReferenceEquals(left, right)) return true;");
				sb.AppendLine("            if (left is null || right is null) return ReferenceEquals(left, right);");
				sb.AppendLine();
				sb.AppendLine("            // Runtime type check - different types are not equal");
				sb.AppendLine("            if (left.GetType() != right.GetType()) return false;");
				sb.AppendLine();
				sb.AppendLine("            // Dispatch to concrete type equality");
				sb.AppendLine("            return left switch");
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
				// Filter to only include instantiable types (not abstract, not interfaces)
				var instantiableTypes = hierarchyTypes.Where(d => {
					// Skip abstract classes and interfaces - they cannot be instantiated
					if (d.TypeKind == TypeKind.Interface || d.IsAbstract)
						return false;

					// Include non-sealed classes with inheritors - they can be instantiated directly
					// and need to be in the switch for polymorphic dispatch
					return true;
				}).ToList();

				var orderedDerived = instantiableTypes.OrderByDescending(t => GetAbsoluteInheritanceDepth(t)).ToList();

				foreach (var derivedType in orderedDerived) {
					var derivedTypeName = derivedType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).TrimEnd('?');
					var derivedSimpleName = derivedType.Name;
					sb.AppendLine(
						$"                {derivedTypeName} {derivedSimpleName.ToLower()} => Equals({derivedSimpleName.ToLower()}, Unsafe.As<{derivedTypeName}>(right), forceDeep),");
				}

				sb.AppendLine("                _ => false");
				sb.AppendLine("            };");
				sb.AppendLine("        }");

				// Generate generic GetHashCode for polymorphic types
				sb.AppendLine();
				sb.AppendLine("        /// <summary>");
				sb.AppendLine(
					$"        /// Polymorphic GetHashCode for {DocText(fullTypeName)} hierarchy.");
				sb.AppendLine("        /// </summary>");
				sb.AppendLine($"        public static int GetHashCodePolymorphic_{methodSuffix}<T>(T obj)");
				sb.AppendLine($"            where T : {fullTypeName}");
				sb.AppendLine("        {");
				sb.AppendLine("            if (obj is null) return 0;");
				sb.AppendLine();
				sb.AppendLine("            // Dispatch to concrete type GetHashCode");
				sb.AppendLine("            return obj switch");
				sb.AppendLine("            {");

				foreach (var derivedType in orderedDerived) {
					var derivedTypeName = derivedType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).TrimEnd('?');
					var derivedSimpleName = derivedType.Name;
					sb.AppendLine(
						$"                {derivedTypeName} {derivedSimpleName.ToLower()} => GetHashCode({derivedSimpleName.ToLower()}),");
				}

				sb.AppendLine("                _ => obj.GetHashCode()");
				sb.AppendLine("            };");
				sb.AppendLine("        }");
			}

			// Only generate concrete Equals method for instantiable types
			// Skip abstract classes and interfaces (they use EqualsPolymorphic only)
			if (typeSymbol.TypeKind == TypeKind.Interface || typeSymbol.IsAbstract)
				continue;

			sb.AppendLine();
			sb.AppendLine($"        public static bool Equals({fullTypeName}? left, {fullTypeName}? right) => Equals(left, right, false);");
			sb.AppendLine();
			sb.AppendLine($"        public static bool Equals({fullTypeName}? left, {fullTypeName}? right, bool forceDeep)");
			sb.AppendLine("        {");
			sb.AppendLine("            if (!forceDeep && ReferenceEquals(left, right)) return true;");
			sb.AppendLine("            if (left is null || right is null) return ReferenceEquals(left, right);");
			sb.AppendLine();

			foreach (var prop in properties) {
				var equalityCheck = GenerateEqualityCheck(prop, "left", "right", equalityTypes, compilation);
				sb.AppendLine($"            if (!({equalityCheck})) return false;");
			}

			sb.AppendLine();
			sb.AppendLine("            return true;");
			sb.AppendLine("        }");

			// Generate GetHashCode method
			sb.AppendLine();
			sb.AppendLine($"        public static int GetHashCode({fullTypeName} obj)");
			sb.AppendLine("        {");
			sb.AppendLine("            if (obj is null) return 0;");
			sb.AppendLine();
			sb.AppendLine("            var hash = new System.HashCode();");

			foreach (var prop in properties) {
				var hashCodeExpression = GenerateHashCodeExpression(prop, "obj", equalityTypes, compilation);
				sb.AppendLine($"            {hashCodeExpression}");
			}

			sb.AppendLine();
			sb.AppendLine("            return hash.ToHashCode();");
			sb.AppendLine("        }");
		}

		sb.AppendLine("    }");
		sb.AppendLine("}");

		return sb.ToString();
	}

	private static string? GenerateEqualityMethods(INamedTypeSymbol typeSymbol, Compilation compilation) {
		var attribute = FindAttribute(typeSymbol, AttributeNames.DataCache);

		if (attribute == null)
			return null;

		var namespaceName = typeSymbol.ContainingNamespace.ToDisplayString();
		var typeName = typeSymbol.Name;
		var fullTypeName = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
		var isRecord = typeSymbol.IsRecord;

		// Get key type using helper
		var (keyProperty, keyTypeName, _) = ExtractKeyInfo(typeSymbol);

		// Get all public properties that should be included in equality
		var properties = typeSymbol.GetMembers()
			.OfType<IPropertySymbol>()
			.Where(p => p.DeclaredAccessibility == Accessibility.Public
			            && p.GetMethod != null
			            && !p.GetAttributes().Any(a =>
				            a.AttributeClass?.ToDisplayString() == "Prague.Core.DataCacheIgnoreEqualityAttribute"))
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
		sb.AppendLine($"    public {typeKeyword} {typeName} : Prague.Core.ICacheEquatable<{typeName}> {{");

		// Generate CacheEquals method
		sb.AppendLine("        /// <summary>");
		sb.AppendLine(
			"        /// Determines whether the specified instance is equal to the current instance using cache equality semantics.");
		sb.AppendLine("        /// </summary>");
		sb.AppendLine($"        public bool CacheEquals({typeName}? other)");
		sb.AppendLine("        {");
		sb.AppendLine($"            return {GetHelperNamespace(compilation)}.{GetEqualityHelperClass(compilation)}.Equals(this, other);");
		sb.AppendLine("        }");
		sb.AppendLine();

		// Generate CacheEquals overload honoring forceDeep
		sb.AppendLine("        /// <summary>");
		sb.AppendLine(
			"        /// Determines whether the specified instance is equal to the current instance using cache equality semantics.");
		sb.AppendLine(
			"        /// When <paramref name=\"forceDeep\"/> is true, skips the reference-equality fast path and runs the full structural comparison at every nested level.");
		sb.AppendLine("        /// </summary>");
		sb.AppendLine($"        public bool CacheEquals({typeName}? other, bool forceDeep)");
		sb.AppendLine("        {");
		sb.AppendLine($"            return {GetHelperNamespace(compilation)}.{GetEqualityHelperClass(compilation)}.Equals(this, other, forceDeep);");
		sb.AppendLine("        }");
		sb.AppendLine();

		// Generate CacheGetHashCode method
		sb.AppendLine("        /// <summary>");
		sb.AppendLine("        /// Returns the hash code for this instance using cache equality semantics.");
		sb.AppendLine("        /// </summary>");
		sb.AppendLine("        public int CacheGetHashCode()");
		sb.AppendLine("        {");
		sb.AppendLine($"            return {GetHelperNamespace(compilation)}.{GetEqualityHelperClass(compilation)}.GetHashCode(this);");
		sb.AppendLine("        }");
		sb.AppendLine();

		// Generate EqualityComparer
		sb.AppendLine("        /// <summary>");
		sb.AppendLine("        /// Gets a singleton instance of the cache equality comparer for this type.");
		sb.AppendLine("        /// </summary>");
		sb.AppendLine(
			$"        public static System.Collections.Generic.IEqualityComparer<{typeName}> CacheEqualityComparer {{ get; }} = new CacheEqualityComparerImpl();");
		sb.AppendLine();
		sb.AppendLine("        /// <summary>");
		sb.AppendLine("        /// Internal equality comparer implementation using cache equality semantics.");
		sb.AppendLine("        /// </summary>");
		sb.AppendLine(
			$"        private sealed class CacheEqualityComparerImpl : System.Collections.Generic.IEqualityComparer<{typeName}>");
		sb.AppendLine("        {");
		sb.AppendLine($"            public bool Equals({typeName}? x, {typeName}? y)");
		sb.AppendLine("            {");
		sb.AppendLine("                if (ReferenceEquals(x, y)) return true;");
		sb.AppendLine("                if (x is null || y is null) return false;");
		sb.AppendLine("                return x.CacheEquals(y);");
		sb.AppendLine("            }");
		sb.AppendLine();
		sb.AppendLine($"            public int GetHashCode({typeName} obj)");
		sb.AppendLine("            {");
		sb.AppendLine("                return obj?.CacheGetHashCode() ?? 0;");
		sb.AppendLine("            }");
		sb.AppendLine("        }");

		sb.AppendLine("    }");
		sb.AppendLine("}");

		return sb.ToString();
	}

	/// <summary>
	///   Generates Equality methods for external types used with DataCache&lt;T&gt;.
	/// </summary>
	private static string? GenerateEqualityMethodsForExternalType(INamedTypeSymbol typeSymbol, Compilation compilation) {
		var namespaceName = typeSymbol.ContainingNamespace.ToDisplayString();
		var typeName = typeSymbol.Name;
		var isRecord = typeSymbol.IsRecord;

		// Get all public properties that should be included in equality
		// Note: For external types, we don't have DataCacheIgnoreEquality on the type itself,
		// it would be on the cache class. For now, include all properties.
		var properties = typeSymbol.GetMembers()
			.OfType<IPropertySymbol>()
			.Where(p => p.DeclaredAccessibility == Accessibility.Public
			            && p.GetMethod != null)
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
		sb.AppendLine($"    public {typeKeyword} {typeName} : Prague.Core.ICacheEquatable<{typeName}> {{");

		// Generate CacheEquals method
		sb.AppendLine("        /// <summary>");
		sb.AppendLine(
			"        /// Determines whether the specified instance is equal to the current instance using cache equality semantics.");
		sb.AppendLine("        /// </summary>");
		sb.AppendLine($"        public bool CacheEquals({typeName}? other)");
		sb.AppendLine("        {");
		sb.AppendLine($"            return {GetHelperNamespace(compilation)}.{GetEqualityHelperClass(compilation)}.Equals(this, other);");
		sb.AppendLine("        }");
		sb.AppendLine();

		// Generate CacheEquals overload honoring forceDeep
		sb.AppendLine("        /// <summary>");
		sb.AppendLine(
			"        /// Determines whether the specified instance is equal to the current instance using cache equality semantics.");
		sb.AppendLine(
			"        /// When <paramref name=\"forceDeep\"/> is true, skips the reference-equality fast path and runs the full structural comparison at every nested level.");
		sb.AppendLine("        /// </summary>");
		sb.AppendLine($"        public bool CacheEquals({typeName}? other, bool forceDeep)");
		sb.AppendLine("        {");
		sb.AppendLine($"            return {GetHelperNamespace(compilation)}.{GetEqualityHelperClass(compilation)}.Equals(this, other, forceDeep);");
		sb.AppendLine("        }");
		sb.AppendLine();

		// Generate CacheGetHashCode method
		sb.AppendLine("        /// <summary>");
		sb.AppendLine("        /// Returns the hash code for this instance using cache equality semantics.");
		sb.AppendLine("        /// </summary>");
		sb.AppendLine("        public int CacheGetHashCode()");
		sb.AppendLine("        {");
		sb.AppendLine($"            return {GetHelperNamespace(compilation)}.{GetEqualityHelperClass(compilation)}.GetHashCode(this);");
		sb.AppendLine("        }");
		sb.AppendLine();

		// Generate EqualityComparer
		sb.AppendLine("        /// <summary>");
		sb.AppendLine("        /// Gets a singleton instance of the cache equality comparer for this type.");
		sb.AppendLine("        /// </summary>");
		sb.AppendLine(
			$"        public static System.Collections.Generic.IEqualityComparer<{typeName}> CacheEqualityComparer {{ get; }} = new CacheEqualityComparerImpl();");
		sb.AppendLine();
		sb.AppendLine("        /// <summary>");
		sb.AppendLine("        /// Internal equality comparer implementation using cache equality semantics.");
		sb.AppendLine("        /// </summary>");
		sb.AppendLine(
			$"        private sealed class CacheEqualityComparerImpl : System.Collections.Generic.IEqualityComparer<{typeName}>");
		sb.AppendLine("        {");
		sb.AppendLine($"            public bool Equals({typeName}? x, {typeName}? y)");
		sb.AppendLine("            {");
		sb.AppendLine("                if (ReferenceEquals(x, y)) return true;");
		sb.AppendLine("                if (x is null || y is null) return false;");
		sb.AppendLine("                return x.CacheEquals(y);");
		sb.AppendLine("            }");
		sb.AppendLine();
		sb.AppendLine($"            public int GetHashCode({typeName} obj)");
		sb.AppendLine("            {");
		sb.AppendLine("                return obj?.CacheGetHashCode() ?? 0;");
		sb.AppendLine("            }");
		sb.AppendLine("        }");

		sb.AppendLine("    }");
		sb.AppendLine("}");

		return sb.ToString();
	}

	private static string GenerateEqualityCheck(IPropertySymbol property, string leftVar, string rightVar,
		HashSet<string>? equalityTypes = null, Compilation? compilation = null) {
		var propertyType = property.Type;
		var propertyName = property.Name;
		var leftProp = $"{leftVar}.{propertyName}";
		var rightProp = $"{rightVar}.{propertyName}";

		// A container of containers: compared level by level, by content
		if (HasNestedContainer(propertyType))
			return GenerateValueEqualityExpression(propertyType, leftProp, rightProp, equalityTypes, compilation, 0);

		// Check if it's a collection type (List, Array, HashSet, Dictionary)
		if (IsDictionaryType(propertyType, out var keyType, out var valueType))
			return GenerateDictionaryEqualityCheck(keyType!, valueType!, leftProp, rightProp, equalityTypes, compilation);

		if (IsHashSetType(propertyType, out var setElementType))
			return
				$"(({leftProp} == null && {rightProp} == null) || ({leftProp} != null && {rightProp} != null && {leftProp}.SetEquals({rightProp})))";

		if (IsCollectionType(propertyType, out var elementType)) {
			// For value types and strings, use SequenceEqual (it's efficient)
			if (elementType!.IsValueType || elementType.SpecialType == SpecialType.System_String)
				return
					$"(({leftProp} == null && {rightProp} == null) || ({leftProp} != null && {rightProp} != null && System.Linq.Enumerable.SequenceEqual({leftProp}, {rightProp})))";

			// For reference types (classes), we need element-by-element comparison with structural equality
			// SequenceEqual uses EqualityComparer<T>.Default which uses reference equality for POCOs
			// Use CacheEqualityHelper.Equals for proper structural equality comparison
			return
				$"(({leftProp} == null && {rightProp} == null) || ({leftProp} != null && {rightProp} != null && System.Linq.Enumerable.Count({leftProp}) == System.Linq.Enumerable.Count({rightProp}) && System.Linq.Enumerable.All(System.Linq.Enumerable.Zip({leftProp}, {rightProp}, (l, r) => (l == null && r == null) || (l != null && r != null && {GetHelperNamespace(compilation)}.{GetEqualityHelperClass(compilation)}.Equals(l, r, forceDeep))), x => x)))";
		}

		// For non-nullable value types (primitives, enums, structs), use direct equality
		if (propertyType.IsValueType && propertyType.NullableAnnotation != NullableAnnotation.Annotated)
			return $"{leftProp} == {rightProp}";

		// For nullable value types, use Equals to handle null correctly
		if (propertyType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T })
			return $"{leftProp}.Equals({rightProp})";

		// For strings, use direct equality (handles null correctly)
		if (propertyType.SpecialType == SpecialType.System_String) return $"{leftProp} == {rightProp}";

		// For reference types, check if polymorphic (abstract/interface or non-sealed with inheritors)
		var isAbstractOrInterface = (propertyType.TypeKind == TypeKind.Class && propertyType.IsAbstract) ||
		                            propertyType.TypeKind == TypeKind.Interface;

		var hasInheritors = false;
		if (compilation != null && propertyType is INamedTypeSymbol namedTypeSymbol &&
		    propertyType.TypeKind == TypeKind.Class && !namedTypeSymbol.IsSealed) {
			var derivedTypes = FindAllDerivedTypes(namedTypeSymbol, compilation);
			hasInheritors = derivedTypes.Count > 0;
		}

		// Generate hierarchy-specific method name for polymorphic types
		string equalsMethod;
		if (isAbstractOrInterface || hasInheritors) {
			var typeName = propertyType is INamedTypeSymbol named ? named.Name : propertyType.Name;
			var methodSuffix = typeName.Replace("<", "_").Replace(">", "_").Replace(",", "_");
			equalsMethod = $"EqualsPolymorphic_{methodSuffix}";
		}
		else {
			equalsMethod = "Equals";
		}

		// For reference types, we'll have generated a helper method in CacheEqualityHelper
		return $"{GetHelperNamespace(compilation)}.{GetEqualityHelperClass(compilation)}.{equalsMethod}({leftProp}, {rightProp}, forceDeep)";
	}

	private static bool HashesByValue(ITypeSymbol type) => type.IsValueType || type.SpecialType == SpecialType.System_String;

	/// <summary>
	///   Hashes a dictionary that is compared key by key: entry order does not matter there, so it must not here.
	///   Values are left out, they need not hash by content.
	/// </summary>
	private static string GenerateDictionaryKeysHash(string propAccess)
		=> $"if ({propAccess} != null) {{ var keysHash = 0; foreach (var item in {propAccess}) keysHash ^= item.Key.GetHashCode(); hash.Add(keysHash); }}";

	private static string GenerateHashCodeExpression(IPropertySymbol property, string objVar,
		HashSet<string>? equalityTypes = null, Compilation? compilation = null) {
		var propertyType = property.Type;
		var propertyName = property.Name;
		var propAccess = $"{objVar}.{propertyName}";

		// Check if it's a HashSet - need order-independent hashing
		if (IsHashSetType(propertyType, out var setElementType))
			// For HashSet, combine hashes in an order-independent way (XOR)
			return $@"if ({propAccess} != null) {{
                int setHash = 0;
                foreach (var item in {propAccess}) {{
                    setHash ^= System.Collections.Generic.EqualityComparer<{setElementType!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>.Default.GetHashCode(item!);
                }}
                hash.Add(setHash);
            }}";

		// A container of containers: its inner containers compare by content but would hash by reference, so only what
		// equal values share is hashed (a dictionary's keys, a collection's or set's count)
		if (HasNestedContainer(propertyType)) {
			if (IsDictionaryType(propertyType, out _, out _))
				return GenerateDictionaryKeysHash(propAccess);
			return $"if ({propAccess} != null) hash.Add(System.Linq.Enumerable.Count({propAccess}));";
		}

		// Hash what GenerateEqualityCheck compares: cache-equal values must hash the same
		var isDictionary = IsDictionaryType(propertyType, out _, out var dictionaryValueType);
		if (isDictionary && (!HashesByValue(dictionaryValueType!)
		                     || equalityTypes?.Contains(dictionaryValueType!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)) == true))
			return GenerateDictionaryKeysHash(propAccess);

		ITypeSymbol? elementType = null;
		if (isDictionary || IsCollectionType(propertyType, out elementType)) {
			// Compared with SequenceEqual, so in order and with the element's own hash
			if (isDictionary || HashesByValue(elementType!))
				return $"if ({propAccess} != null) {{ foreach (var item in {propAccess}) hash.Add(item); }}";

			// Classes are compared by the helper; their own GetHashCode is by reference
			return $"if ({propAccess} != null) {{ foreach (var item in {propAccess}) hash.Add({GetHelperNamespace(compilation)}.{GetEqualityHelperClass(compilation)}.GetHashCode(item)); }}";
		}

		// For value types and strings, add directly
		if (propertyType.IsValueType || propertyType.SpecialType == SpecialType.System_String)
			return $"hash.Add({propAccess});";

		// For reference types, check if polymorphic (abstract/interface or non-sealed with inheritors)
		var isAbstractOrInterface = (propertyType.TypeKind == TypeKind.Class && propertyType.IsAbstract) ||
		                            propertyType.TypeKind == TypeKind.Interface;

		var hasInheritors = false;
		if (compilation != null && propertyType is INamedTypeSymbol namedTypeSymbol &&
		    propertyType.TypeKind == TypeKind.Class && !namedTypeSymbol.IsSealed) {
			var derivedTypes = FindAllDerivedTypes(namedTypeSymbol, compilation);
			hasInheritors = derivedTypes.Count > 0;
		}

		// Generate hierarchy-specific method name for polymorphic types
		string hashMethod;
		if (isAbstractOrInterface || hasInheritors) {
			var typeName = propertyType is INamedTypeSymbol named ? named.Name : propertyType.Name;
			var methodSuffix = typeName.Replace("<", "_").Replace(">", "_").Replace(",", "_");
			hashMethod = $"GetHashCodePolymorphic_{methodSuffix}";
		}
		else {
			hashMethod = "GetHashCode";
		}

		// For reference types, we'll have generated a helper method in CacheEqualityHelper
		return $"hash.Add({GetHelperNamespace(compilation)}.{GetEqualityHelperClass(compilation)}.{hashMethod}({propAccess}));";
	}
}
