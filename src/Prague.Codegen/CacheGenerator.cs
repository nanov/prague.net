namespace Prague.Codegen;

using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

[Generator]
public partial class CacheGenerator : IIncrementalGenerator {
	/// <summary>
	///   The deepest join chain the generated <c>JoinWith{T}</c> family reaches: a chain of up to this many joins.
	///   Core's chained join overloads stop here (<c>MaxJoins</c> in <c>T4Constants.ttinclude</c>), so a project can
	///   lower it with the <c>PragueMaxJoinLevels</c> MSBuild property to generate less, never raise it.
	/// </summary>
	private const int MaxJoinLevels = 15;

	/// <summary><c>PragueMaxJoinLevels</c>, clamped to 1..<see cref="MaxJoinLevels" />; unset or unreadable is the maximum.</summary>
	private static int ReadMaxJoinLevels(string? value)
		=> int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var levels)
			? Math.Max(1, Math.Min(MaxJoinLevels, levels))
			: MaxJoinLevels;

	/// <summary>
	/// Escapes text interpolated into a generated XML doc comment. Type names reach the docs in
	/// fully qualified form, and a closed generic (<c>global::Ns.Envelope&lt;global::Ns.Order&gt;</c>)
	/// would otherwise emit raw angle brackets, which a consumer with doc generation on rejects as CS1570.
	/// </summary>
	private static string DocText(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

	public void Initialize(IncrementalGeneratorInitializationContext context) {
		var classDeclarations = context.SyntaxProvider
			.CreateSyntaxProvider(
				static (s, _) => IsSyntaxTargetForGeneration(s),
				static (ctx, _) => GetSemanticTargetForGeneration(ctx))
			.Where(static m => m is not null);

		// Every type declaration with a base list: an emitter looks for the subclasses of a polymorphic member anywhere,
		// so the gate walks those that name a reached type. Syntax only, so cheap to re-run.
		var headers = context.SyntaxProvider
			.CreateSyntaxProvider(
				static (s, _) => HasBaseList(s),
				static (ctx, _) => (TypeDeclarationSyntax)ctx.Node)
			.Collect();

		// The outputs read symbols, so they need the compilation; the gate lets an edit that changes nothing they read
		// leave them cached (CacheGenerator.Incremental.cs).
		var caches = context.CompilationProvider.Combine(classDeclarations.Collect()).Combine(headers)
			.Select(static (source, ct) => CreateCacheGate(source.Left.Left, source.Left.Right, source.Right, ct));

		// Get RootNamespace from build properties
		var rootNamespace = context.AnalyzerConfigOptionsProvider
			.Select(static (o, _) =>
				o.GlobalOptions.TryGetValue("build_property.RootNamespace", out var ns) ? ns : "Generated");

		var cachesAndNamespace = caches.Combine(rootNamespace);

		var maxJoinLevels = context.AnalyzerConfigOptionsProvider
			.Select(static (o, _) => ReadMaxJoinLevels(o.GlobalOptions.TryGetValue("build_property.PragueMaxJoinLevels", out var levels) ? levels : null));

		context.RegisterSourceOutput(cachesAndNamespace.Combine(maxJoinLevels),
			static (spc, source) => Execute(source.Left.Left.Compilation, source.Left.Left.Types, source.Left.Right, source.Right, spc));

		context.RegisterSourceOutput(caches,
			static (spc, gate) => ExecuteCloneMethods(gate.Compilation, gate.Types, spc));

		context.RegisterSourceOutput(caches,
			static (spc, gate) => ExecuteEqualityMethods(gate.Compilation, gate.Types, spc));

		context.RegisterSourceOutput(caches,
			static (spc, gate) => ExecuteKafkaExtensions(gate.Compilation, gate.Types, spc));

		context.RegisterSourceOutput(cachesAndNamespace,
			static (spc, source) => ExecuteJsonContextGeneration(source.Left.Compilation, source.Left.Types!, source.Right, spc));

		// Derived indexes: every WithX call this project makes (CacheGenerator.DerivedIndexes.cs).
		var indexUses = context.SyntaxProvider
			.CreateSyntaxProvider(
				static (s, _) => IsWithCall(s),
				static (ctx, ct) => GetIndexUse(ctx, ct))
			.SelectMany(static (uses, _) => uses);

		// Global usings come from their own provider, cached per file, instead of a walk over every tree per run.
		var globalUsings = context.SyntaxProvider
			.CreateSyntaxProvider(
				static (s, _) => IsGlobalNamespaceUsing(s),
				static (ctx, _) => ((UsingDirectiveSyntax)ctx.Node).Name!.ToString().Replace("global::", ""))
			.Collect();

		// Its own gate over the same compilation: the sites come from the same snapshot as the compilation they are
		// reported against.
		var derived = context.CompilationProvider.Combine(classDeclarations.Collect()).Combine(headers)
			.Combine(indexUses.Collect()).Combine(globalUsings)
			.Select(static (source, ct) => CreateDerivedGate(
				CreateCacheGate(source.Left.Left.Left.Left, source.Left.Left.Left.Right, source.Left.Left.Right, ct),
				source.Left.Right, source.Right));

		context.RegisterSourceOutput(derived,
			static (spc, gate) => ExecuteDerivedIndexes(gate.Caches.Compilation, gate.Caches.Types, gate.Sites, gate.GlobalUsings, spc));

		// Named join slots: one extension block per join row this project builds (CacheGenerator.NamedSlots.cs).
		RegisterNamedSlots(context, caches, globalUsings);

		RegisterMigrationWarning(context); // CACHE070

		// [PragueCacheSource] classes: their caches, and the calls over them (CacheGenerator.CacheSources.cs).
		var sourceCalls = RegisterCacheSources(context);

		// The same names for the joins of [PragueCache] caches (CacheGenerator.LinkedSlots.cs).
		RegisterLinkedSlots(context, sourceCalls);

		// The indexes the queries over [PragueCache] caches use (CacheGenerator.PragueCacheIndexes.cs).
		RegisterPragueCacheIndexes(context, sourceCalls);

		// Prepared chains: a clock read is read once, when the query is built (CACHE058, CacheGenerator.PreparedCallbacks.cs).
		var clockReads = context.SyntaxProvider
			.CreateSyntaxProvider(
				static (s, _) => IsPreparedCallCandidate(s),
				static (ctx, ct) => GetPreparedClockReads(ctx, ct))
			.SelectMany(static (reads, _) => reads);
		context.RegisterSourceOutput(clockReads.Combine(context.CompilationProvider),
			static (spc, pair) => ReportPreparedClockRead(spc, pair.Left, pair.Right));
	}

	private static bool IsSyntaxTargetForGeneration(SyntaxNode node) {
		// Must be a class or record with attributes
		if (node is not TypeDeclarationSyntax { AttributeLists.Count: > 0 })
			return false;

		// Further check if it's a class or record
		if (node is not ClassDeclarationSyntax && node is not RecordDeclarationSyntax)
			return false;

		return !IsPragueOutput(node.SyntaxTree);
	}

	/// <summary>The line every file Prague.Codegen emits carries near its top.</summary>
	internal const string OutputMarker = "// This file was generated by Prague.Codegen.";

	/// <summary>
	///   True for a file Prague.Codegen wrote: one of its outputs compiled back in from disk, e.g. from
	///   <c>EmitCompilerGeneratedFiles</c>. Only those are skipped. Code another tool generated (praguec, protoc)
	///   is input like any other, wherever it lives (obj/, Generated/, *.g.cs) and whatever its header says.
	/// </summary>
	private static bool IsPragueOutput(SyntaxTree tree) {
		var text = tree.GetText();
		var prefix = text.ToString(new TextSpan(0, Math.Min(text.Length, 500)));
		return prefix.Contains(OutputMarker);
	}

	private static TypeDeclarationSyntax? GetSemanticTargetForGeneration(GeneratorSyntaxContext context) {
		var typeDeclarationSyntax = (TypeDeclarationSyntax)context.Node;

		// Double-check: skip if this looks like a generated class
		var typeName = typeDeclarationSyntax.Identifier.Text;
		if (typeName.EndsWith("Cache") &&
		    context.SemanticModel.GetDeclaredSymbol(typeDeclarationSyntax) is INamedTypeSymbol symbol) {
			// Check if this class has the Cache field (likely generated)
			var hasGeneratedCacheField = symbol.GetMembers()
				.OfType<IFieldSymbol>()
				.Any(f => f.Name == "Cache" && f.Type.Name.StartsWith("InMemoryCache"));

			if (hasGeneratedCacheField)
				return null;
		}

		foreach (var attributeListSyntax in typeDeclarationSyntax.AttributeLists)
		foreach (var attributeSyntax in attributeListSyntax.Attributes) {
			if (context.SemanticModel.GetSymbolInfo(attributeSyntax).Symbol is not IMethodSymbol attributeSymbol)
				continue;

			var attributeContainingTypeSymbol = attributeSymbol.ContainingType;
			var fullName = attributeContainingTypeSymbol.ToDisplayString();

			// Check for [DataCache] attribute
			if (fullName == "Prague.Core.DataCacheAttribute")
				return typeDeclarationSyntax;

			// Check for [DataCache<T>] generic attribute (original definition without type args)
			if (attributeContainingTypeSymbol.OriginalDefinition.ToDisplayString() ==
			    "Prague.Core.DataCacheAttribute<TCacheItem>")
				return typeDeclarationSyntax;

			// Check for [DataCacheGlobalLastUpdateIndex<T>] generic attribute
			if (attributeContainingTypeSymbol.OriginalDefinition.ToDisplayString() ==
			    "Prague.Core.DataCacheGlobalLastUpdateIndexAttribute<TIndex>")
				return typeDeclarationSyntax;
		}

		return null;
	}

	private static void Execute(Compilation compilation, ImmutableArray<TypeDeclarationSyntax> types,
		string rootNamespace, int maxJoinLevels, SourceProductionContext context) {
		if (types.IsDefaultOrEmpty)
			return;

		// Use a HashSet to track already processed types by their full name
		var processedTypes = new HashSet<string>();
		var allCacheInfo =
			new List<(string Namespace, string CacheClassName, string FullCacheClassName, INamedTypeSymbol ClassSymbol)>();
		// External cache info: the cache class symbol, the external item type symbol, and attribute data
		var externalCacheInfo =
			new List<(INamedTypeSymbol CacheClassSymbol, INamedTypeSymbol ItemTypeSymbol, AttributeData Attribute)>();

		foreach (var typeDeclaration in types) {
			context.CancellationToken.ThrowIfCancellationRequested();

			var semanticModel = compilation.GetSemanticModel(typeDeclaration.SyntaxTree);
			if (semanticModel.GetDeclaredSymbol(typeDeclaration) is not INamedTypeSymbol classSymbol)
				continue;

			// Create a unique identifier for this type
			var typeId = $"{classSymbol.ContainingNamespace.ToDisplayString()}.{classSymbol.Name}";

			// Skip if already processed
			if (!processedTypes.Add(typeId))
				continue;

			// Final safety check: ensure this is not a generated class
			var members = classSymbol.GetMembers();
			var hasInMemoryCacheField = members
				.OfType<IFieldSymbol>()
				.Any(f => f.Name == "Cache" && f.Type.Name.StartsWith("InMemoryCache"));

			if (hasInMemoryCacheField)
				continue;

			// Check if this type has [DataCache] attribute (regular cache item)
			var attribute = FindAttribute(classSymbol, AttributeNames.DataCache);

			if (attribute != null) {
				var cacheClassName = GetCacheClassNameFromAttribute(attribute) ?? $"{classSymbol.Name}Cache";

				var namespaceName = classSymbol.ContainingNamespace.ToDisplayString();
				var fullCacheClassName = $"global::{namespaceName}.{cacheClassName}";

				allCacheInfo.Add((namespaceName, cacheClassName, fullCacheClassName, classSymbol));
				continue;
			}

			// Check if this type has [DataCache<T>] attribute (external type cache)
			var genericAttribute = FindAttribute(classSymbol, AttributeNames.DataCacheGeneric, useOriginalDefinition: true);

			if (genericAttribute != null) {
				// Get the type argument T from DataCache<T>
				var itemTypeSymbol = GetGenericTypeArgument(genericAttribute);
				if (itemTypeSymbol != null) {
					externalCacheInfo.Add((classSymbol, itemTypeSymbol, genericAttribute));

					// Also add to allCacheInfo for registry and other processing
					var namespaceName = classSymbol.ContainingNamespace.ToDisplayString();
					var cacheClassName = classSymbol.Name;
					var fullCacheClassName = $"global::{namespaceName}.{cacheClassName}";
					allCacheInfo.Add((namespaceName, cacheClassName, fullCacheClassName, itemTypeSymbol));
				}
			}
		}

		// Second pass: generate cache classes for regular [DataCache] types
		foreach (var (ns, cacheName, fullName, classSymbol) in allCacheInfo) {
			// Skip if this is an external cache (handled separately)
			if (externalCacheInfo.Any(e => SymbolEqualityComparer.Default.Equals(e.ItemTypeSymbol, classSymbol)))
				continue;

			var source = GenerateCacheClass(classSymbol, compilation, context, allCacheInfo, maxJoinLevels);
			if (source != null) {
				// Use namespace + class name for unique hint name
				var hintName = $"{classSymbol.ContainingNamespace.ToDisplayString().Replace(".", "_")}_{classSymbol.Name}.g.cs";
				context.AddSource(hintName, SourceText.From(source, Encoding.UTF8));
			}
		}

		// Generate external cache classes (DataCache<T>)
		foreach (var (cacheClassSymbol, itemTypeSymbol, attr) in externalCacheInfo) {
			var source =
				GenerateExternalCacheClass(cacheClassSymbol, itemTypeSymbol, attr, compilation, context, allCacheInfo);
			if (source != null) {
				var hintName =
					$"{cacheClassSymbol.ContainingNamespace.ToDisplayString().Replace(".", "_")}_{cacheClassSymbol.Name}.g.cs";
				context.AddSource(hintName, SourceText.From(source, Encoding.UTF8));
			}
		}

		// Collect and generate global last update index classes
		var globalLastUpdateIndexes = new Dictionary<string, (INamedTypeSymbol IndexClass, ITypeSymbol GroupKeyType)>();

		foreach (var (ns, cacheName, fullName, classSymbol) in allCacheInfo) {
			// Find properties with [DataCacheGlobalLastUpdateIndex<T>] attribute
			// Matches both the plain <TIndex> and filtered <TIndex, TFilter> forms; the index type is always
			// the first type argument, so partial-class generation is identical for both.
			var propsWithGlobalIndex = classSymbol.GetMembers()
				.OfType<IPropertySymbol>()
				.SelectMany(p => p.GetAttributes()
					.Where(a => a.AttributeClass?.OriginalDefinition.ToDisplayString() is
					            AttributeNames.DataCacheGlobalLastUpdateIndex or
					            AttributeNames.DataCacheGlobalLastUpdateIndexFiltered)
					.Select(a => new { Property = p, Attribute = a }))
				.ToList();

			foreach (var item in propsWithGlobalIndex)
				if (item.Attribute.AttributeClass is INamedTypeSymbol namedAttr && namedAttr.TypeArguments.Length > 0) {
					var indexType = namedAttr.TypeArguments[0];
					if (indexType is INamedTypeSymbol indexTypeSymbol) {
						// Get the TKey from IDataCacheGlobalLastUpdateIndex<TKey>
						var globalIndexInterface = indexTypeSymbol.AllInterfaces
							.FirstOrDefault(i =>
								i.OriginalDefinition.ToDisplayString() ==
								"Prague.Core.IDataCacheGlobalLastUpdateIndex<TKey>");

						if (globalIndexInterface == null) {
							var diagnostic = Diagnostic.Create(
								new DiagnosticDescriptor(
									"CACHE030",
									"Invalid global last update index type",
									"Type '{0}' used in [DataCacheGlobalLastUpdateIndex<{0}>] must implement IDataCacheGlobalLastUpdateIndex<TKey>.",
									"CacheGenerator",
									DiagnosticSeverity.Error,
									true),
								item.Property.Locations.FirstOrDefault(),
								indexTypeSymbol.Name);
							context.ReportDiagnostic(diagnostic);
							continue;
						}

						var expectedGroupKeyType = globalIndexInterface.TypeArguments[0];
						var actualPropertyType = item.Property.Type;

						// Validate that property type matches TKey
						if (!SymbolEqualityComparer.Default.Equals(actualPropertyType, expectedGroupKeyType)) {
							var diagnostic = Diagnostic.Create(
								new DiagnosticDescriptor(
									"CACHE031",
									"Global last update index type mismatch",
									"Property '{0}' has type '{1}' but [DataCacheGlobalLastUpdateIndex<{2}>] expects type '{3}' (from IDataCacheGlobalLastUpdateIndex<{3}>).",
									"CacheGenerator",
									DiagnosticSeverity.Error,
									true),
								item.Property.Locations.FirstOrDefault(),
								item.Property.Name,
								actualPropertyType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
								indexTypeSymbol.Name,
								expectedGroupKeyType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
							context.ReportDiagnostic(diagnostic);
							continue;
						}

						// The generator extends the index with a namespace-level `public partial class` and
						// references it from a public AddGlobalIndexes(...) parameter, so the index class must be
						// public and top-level. A nested or non-public declaration otherwise fails with a confusing
						// CS0262/CS0051 in generated code.
						if (indexTypeSymbol.ContainingType is not null || indexTypeSymbol.DeclaredAccessibility != Accessibility.Public) {
							context.ReportDiagnostic(Diagnostic.Create(
								new DiagnosticDescriptor(
									"CACHE035",
									"Global last update index class must be public and top-level",
									"Index type '{0}' used in [DataCacheGlobalLastUpdateIndex<{0}>] on '{1}' must be a public, non-nested (namespace-level) class.",
									"CacheGenerator",
									DiagnosticSeverity.Error,
									true),
								item.Property.Locations.FirstOrDefault(),
								indexTypeSymbol.Name,
								item.Property.Name));
							continue;
						}

						var indexFullName = indexTypeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
						if (!globalLastUpdateIndexes.ContainsKey(indexFullName))
							globalLastUpdateIndexes[indexFullName] = (indexTypeSymbol, expectedGroupKeyType);
					}
				}
		}

		// Generate partial class implementations for global last update indexes
		foreach (var kvp in globalLastUpdateIndexes) {
			var indexClass = kvp.Value.IndexClass;
			var groupKeyType = kvp.Value.GroupKeyType;
			var source = GenerateGlobalLastUpdateIndexClass(indexClass, groupKeyType);
			if (source != null) {
				var hintName =
					$"{indexClass.ContainingNamespace.ToDisplayString().Replace(".", "_")}_{indexClass.Name}.GlobalIndex.g.cs";
				context.AddSource(hintName, SourceText.From(source, Encoding.UTF8));
			}
		}

	}

	private static string GenerateGlobalLastUpdateIndexClass(INamedTypeSymbol indexClass, ITypeSymbol groupKeyType) {
		var namespaceName = indexClass.ContainingNamespace.ToDisplayString();
		var className = indexClass.Name;
		var groupKeyTypeName = groupKeyType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

		var w = new CodeWriter(stackalloc char[4096]);
		w.Line("// <auto-generated/>");
		w.Line("// This file was generated by Prague.Codegen. DO NOT EDIT!");
		w.Line("#nullable enable");
		w.Pragma("warning disable CS1591, CS8601, CS8625, CS8619");
		w.Line();
		w.Namespace(namespaceName);
		w.Using("Prague.Core");
		w.Using("System.Runtime.CompilerServices");
		w.Line();
		w.Class($"public partial class {className}", (ref CodeWriter w) => {
			w.Line($"public LastUpdatedIndex<{groupKeyTypeName}> Index {{ get; }} = new();").Line();
			w.Attribute("MethodImpl(MethodImplOptions.AggressiveInlining)");
			w.ExpressionBody(
				$"public bool TryGetMin(out long timestampMs, out {groupKeyTypeName} key)",
				"Index.TryGetMin(out timestampMs, out key)");
			w.Line();
			w.Attribute("MethodImpl(MethodImplOptions.AggressiveInlining)");
			w.ExpressionBody(
				$"public bool TryGetMax(out long timestampMs, out {groupKeyTypeName} key)",
				"Index.TryGetMax(out timestampMs, out key)");
			w.Line();
			w.Attribute("MethodImpl(MethodImplOptions.AggressiveInlining)");
			w.ExpressionBody(
				"public bool TryGetMin(out long timestampMs)",
				"Index.TryGetMin(out timestampMs, out _)");
			w.Line();
			w.Attribute("MethodImpl(MethodImplOptions.AggressiveInlining)");
			w.ExpressionBody(
				"public bool TryGetMax(out long timestampMs)",
				"Index.TryGetMax(out timestampMs, out _)");
			w.Line();
			w.Attribute("MethodImpl(MethodImplOptions.AggressiveInlining)");
			w.ExpressionBody(
				$"public int GetEntitiesCount({groupKeyTypeName} key)",
				"Index.GetEntitiesCount(key)");
			w.Line();
			w.Attribute("MethodImpl(MethodImplOptions.AggressiveInlining)");
			w.ExpressionBody(
				$"public bool TryGetMax(global::System.ReadOnlySpan<{groupKeyTypeName}> keys, out long timestampMs)",
				"Index.TryGetMax(keys, out timestampMs)");
		});
		return w.ToString();
	}
}
