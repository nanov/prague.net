namespace Prague.Codegen;

using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

public partial class CacheGenerator {
	private static void GenerateProducerHelper(ref CodeWriter w, EnrichInfo enrichInfo) {
		var typeName = enrichInfo.DocumentTypeName;
		var cacheClassName = enrichInfo.CacheClassName;
		var keyTypeName = enrichInfo.KeyTypeName;
		var helperClassName = $"{cacheClassName}ProducerHelper";

		w.Summary($"Producer helper for {cacheClassName} - manages producer and topic configuration.");
		w.Class($"internal sealed class {helperClassName}", (ref CodeWriter w) => {
			w.Line("private IO.KafkaCacheProducer? _producer;");
			w.Line("private string? _topicName;").Line();
			w.Line("public string? TopicName => _topicName;").Line();
			w.Method("internal void Configure(IO.KafkaCacheProducer producer, string topicName)", (ref CodeWriter w) => {
				w.Line("_producer = producer;");
				w.Line("_topicName = topicName;");
			});
			w.Line();
			w.Method($"internal void Produce({keyTypeName} key, {typeName} value)", (ref CodeWriter w) => {
				w.If("_producer == null || _topicName == null", (ref CodeWriter w) => {
					w.Line("throw new System.InvalidOperationException(\"Producer not configured. Ensure this cache is registered with Kafka.\");");
				});
				w.Line("_producer.Produce(_topicName, key, value);");
			});
		});
		w.Line();
	}

	private static void GenerateProducerExtensions(ref CodeWriter w, List<EnrichInfo> enrichInfoList) {
		// Group by namespace to generate one CacheMarshall per namespace
		var namespaceGroups = enrichInfoList.GroupBy(e => e.Namespace);

		foreach (var namespaceGroup in namespaceGroups) {
			var namespaceName = namespaceGroup.Key;

			w.NamespaceBlock(namespaceName, (ref CodeWriter w) => {
				w.Using("System");
				w.Line();
				w.Summary("Provides access to producer functionality for cache instances.");
				w.Class("public static class CacheMarshall", (ref CodeWriter w) => {
					// Generate Produce and Delete methods for each cache type in this namespace.
					// A [PragueReadOnly] cache gets none: nothing in this service may write its topic.
					foreach (var enrichInfo in namespaceGroup) {
						if (enrichInfo.IsReadOnly)
							continue;

						var typeName = enrichInfo.DocumentTypeName;
						var cacheClassName = enrichInfo.CacheClassName;
						var keyTypeName = enrichInfo.KeyTypeName;

						w.Line();
						w.Summary("Produces a message to Kafka for the given cache instance; the producer's partitioner chooses the partition.");
						w.Line($"public static void Produce({cacheClassName} cache, {keyTypeName} key, {typeName} value) => Produce(cache, Prague.Core.PersistenceInfo.UnknownPartition, key, value);");

						w.Line();
						w.Summary("Produces a message to Kafka for the given cache instance, to <paramref name=\"partition\"/>;",
							"<see cref=\"Prague.Core.PersistenceInfo.UnknownPartition\"/> lets the producer's partitioner choose.");
						w.Method($"public static void Produce({cacheClassName} cache, int partition, {keyTypeName} key, {typeName} value)", (ref CodeWriter w) => {
							w.If("cache._producer == null || cache._topicName == null", (ref CodeWriter w) => {
								w.Line("throw new System.InvalidOperationException(\"Producer not configured. Ensure this cache is registered with Kafka.\");");
							});
							w.Line("cache._producer.Produce(cache._topicName, partition, key, value);");
						});

						w.Line();
						w.Summary("Produces a delete (tombstone) message to Kafka for the given cache instance; the producer's partitioner chooses the partition.");
						w.Line($"public static void Delete({cacheClassName} cache, {keyTypeName} key) => Delete(cache, Prague.Core.PersistenceInfo.UnknownPartition, key);");

						w.Line();
						w.Summary("Produces a delete (tombstone) message to Kafka for the given cache instance, to <paramref name=\"partition\"/>;",
							"<see cref=\"Prague.Core.PersistenceInfo.UnknownPartition\"/> lets the producer's partitioner choose.");
						w.Method($"public static void Delete({cacheClassName} cache, int partition, {keyTypeName} key)", (ref CodeWriter w) => {
							w.If("cache._producer == null || cache._topicName == null", (ref CodeWriter w) => {
								w.Line("throw new System.InvalidOperationException(\"Producer not configured. Ensure this cache is registered with Kafka.\");");
							});
							w.Line("cache._producer.Delete(cache._topicName, partition, key);");
						});
					}
				});
			});
			w.Line();
		}

		// Generate extension methods in Kafka namespace
		w.NamespaceBlock("Prague.Kafka", (ref CodeWriter w) => {
			w.Using("System");
			w.Using("Prague.Core");

			// Add unique namespaces
			var uniqueNamespaces = enrichInfoList.Select(e => e.Namespace).Distinct().OrderBy(n => n);
			foreach (var ns in uniqueNamespaces)
				w.Using(ns);

			w.Line();
			w.Summary("Extension methods for producing messages to Kafka from cache operations.");
			w.Class("public static class CacheProducerExtensions", (ref CodeWriter w) => {
				foreach (var enrichInfo in enrichInfoList) {
					var typeName = enrichInfo.DocumentTypeName;
					var cacheClassName = enrichInfo.CacheClassName;
					var cacheFullName = $"{enrichInfo.Namespace}.{cacheClassName}";
					var keyPropertyName = enrichInfo.KeyPropertyName;
					var namespaceName = enrichInfo.Namespace;

					var keyExpression = string.IsNullOrEmpty(keyPropertyName) ? "document.GetKey()" : $"document.{keyPropertyName}";

					// [PragueReadOnly]: no AddOrUpdateAndProduce / RemoveAndProduce / ForceProduceAll. Only the
					// internal ConfigureProducer stays, so the DI wiring compiles unchanged for every cache.
					if (enrichInfo.IsReadOnly) {
						GenerateConfigureProducerExtension(ref w, cacheFullName);
						continue;
					}

					// Every produce routes through PartitionRouting.Resolve before the local write: the resident record's
					// stored partition wins when no partition is given, an explicit partition must match it (a key's
					// partition is immutable), and a rejected request throws before anything is written. The resolved
					// partition is stamped on the document so the next write of the key finds it.
					w.Line();
					w.Summary("Adds or updates a document in the cache and produces it to Kafka if changed.",
						"An update is produced to the partition the record is stored on; a new key, or one written here",
						"without a partition, goes where the producer's partitioner sends it.");
					w.Line($"public static void AddOrUpdateAndProduce(this {cacheFullName} cache, {typeName} document) => AddOrUpdateAndProduce(cache, Prague.Core.PersistenceInfo.UnknownPartition, document, false);");

					// AddOrUpdateAndProduce(document, force): the same conditional local write, but the produce
					// step is unconditional. Re-emits the current state onto the topic (a fresh compacted record,
					// consumers that rebuild or join later see it) without pretending the local value changed.
					w.Line();
					w.Summary("Adds or updates a document in the cache and produces it to Kafka.",
						"With <paramref name=\"force\"/> the message is produced even when the local write reported no change",
						"(the document is cache-equal to the resident one); the local write itself stays conditional, and",
						"consumers apply the record through their ordinary equality gate.");
					w.Line($"public static void AddOrUpdateAndProduce(this {cacheFullName} cache, {typeName} document, bool force) => AddOrUpdateAndProduce(cache, Prague.Core.PersistenceInfo.UnknownPartition, document, force);");

					w.Line();
					w.Summary("Adds or updates a document in the cache and produces it to Kafka partition <paramref name=\"partition\"/> if changed.",
						"<exception cref=\"System.ArgumentOutOfRangeException\">The topic has no such partition.</exception>",
						"<exception cref=\"System.InvalidOperationException\">The key is stored on a different partition.</exception>");
					w.Line($"public static void AddOrUpdateAndProduce(this {cacheFullName} cache, int partition, {typeName} document) => AddOrUpdateAndProduce(cache, partition, document, false);");

					w.Line();
					w.Summary("Adds or updates a document in the cache and produces it to Kafka partition <paramref name=\"partition\"/>;",
						"with <paramref name=\"force\"/> even when the local write reported no change.",
						"<see cref=\"Prague.Core.PersistenceInfo.UnknownPartition\"/> behaves as the overload without a partition.",
						"The partition is checked before the local cache is written, so a rejected call changes nothing.",
						"<exception cref=\"System.ArgumentOutOfRangeException\">The topic has no such partition.</exception>",
						"<exception cref=\"System.InvalidOperationException\">The key is stored on a different partition.</exception>");
					w.Method($"public static void AddOrUpdateAndProduce(this {cacheFullName} cache, int partition, {typeName} document, bool force)", (ref CodeWriter w) => {
						w.Line($"var key = {keyExpression};");
						w.Line("var target = ResolvePartition(cache, partition, key);");
						w.Line("var metadata = ((Prague.Core.IPragueMetadataSettable)document).__PragueMetadata__;");
						w.Line("((Prague.Core.IPragueMetadataSettable)document).SetPragueMetadata(metadata.Timestamp, metadata.Offset, target);");
						w.Line("var changed = cache.Cache.AddOrUpdate(key, document);").Line();
						w.If("changed || force", (ref CodeWriter w) => {
							w.Line($"{namespaceName}.CacheMarshall.Produce(cache, target, key, document);");
						});
					});

					// AddOrUpdateAndProduce with an on-write callback: the callback runs inside the local write (after the
					// equality check, under the store lock) so the produced record is the mutated document. There is no
					// force variant: force only matters when the write reported Same, and then the callback does not run.
					var onWrite = $"System.Action<{typeName}, {typeName}?>";
					var onWriteState = $"System.Action<{typeName}, {typeName}?, TState>";
					const string onWriteDoc = "<paramref name=\"onWrite\"/> mutates the document inside the local write, after the equality check and only when it writes; see the cache's on-write <c>AddOrUpdate</c> for its contract.";

					w.Line();
					w.Summary("Adds or updates a document in the cache and produces it to Kafka if changed.", onWriteDoc);
					w.Line($"public static void AddOrUpdateAndProduce(this {cacheFullName} cache, {typeName} document, {onWrite} onWrite) => AddOrUpdateAndProduce(cache, Prague.Core.PersistenceInfo.UnknownPartition, document, onWrite);");

					w.Line();
					w.Summary("Adds or updates a document in the cache and produces it to Kafka partition <paramref name=\"partition\"/> if changed.",
						onWriteDoc,
						"<exception cref=\"System.ArgumentOutOfRangeException\">The topic has no such partition.</exception>",
						"<exception cref=\"System.InvalidOperationException\">The key is stored on a different partition, or the callback changed the key.</exception>");
					w.Method($"public static void AddOrUpdateAndProduce(this {cacheFullName} cache, int partition, {typeName} document, {onWrite} onWrite)", (ref CodeWriter w) => {
						w.Line($"var key = {keyExpression};");
						w.Line("var target = ResolvePartition(cache, partition, key);");
						w.Line("var metadata = ((Prague.Core.IPragueMetadataSettable)document).__PragueMetadata__;");
						w.Line("((Prague.Core.IPragueMetadataSettable)document).SetPragueMetadata(metadata.Timestamp, metadata.Offset, target);");
						w.If("cache.AddOrUpdate(document, onWrite)", (ref CodeWriter w) => {
							w.Line($"{namespaceName}.CacheMarshall.Produce(cache, target, key, document);");
						});
					});

					w.Line();
					w.Summary("Adds or updates a document in the cache and produces it to Kafka if changed.", onWriteDoc,
						"<paramref name=\"state\"/> is passed to a static <paramref name=\"onWrite\"/>, so no closure is allocated.");
					w.Line($"public static void AddOrUpdateAndProduce<TState>(this {cacheFullName} cache, {typeName} document, TState state, {onWriteState} onWrite) => AddOrUpdateAndProduce(cache, Prague.Core.PersistenceInfo.UnknownPartition, document, state, onWrite);");

					w.Line();
					w.Summary("Adds or updates a document in the cache and produces it to Kafka partition <paramref name=\"partition\"/> if changed.",
						onWriteDoc,
						"<exception cref=\"System.ArgumentOutOfRangeException\">The topic has no such partition.</exception>",
						"<exception cref=\"System.InvalidOperationException\">The key is stored on a different partition, or the callback changed the key.</exception>");
					w.Method($"public static void AddOrUpdateAndProduce<TState>(this {cacheFullName} cache, int partition, {typeName} document, TState state, {onWriteState} onWrite)", (ref CodeWriter w) => {
						w.Line($"var key = {keyExpression};");
						w.Line("var target = ResolvePartition(cache, partition, key);");
						w.Line("var metadata = ((Prague.Core.IPragueMetadataSettable)document).__PragueMetadata__;");
						w.Line("((Prague.Core.IPragueMetadataSettable)document).SetPragueMetadata(metadata.Timestamp, metadata.Offset, target);");
						w.If("cache.AddOrUpdate(document, state, onWrite)", (ref CodeWriter w) => {
							w.Line($"{namespaceName}.CacheMarshall.Produce(cache, target, key, document);");
						});
					});

					// RemoveAndProduce extension methods
					w.Line();
					w.Summary("Removes a document from the cache and produces a delete (tombstone) message to Kafka.",
						"The tombstone is published whether or not the key was resident here: residency is a fact about",
						"this process's view — an ingress filter that excludes the key, a load still running, an earlier",
						"local removal — not about the log. Returns whether the local cache held the key; the tombstone is",
						"published either way, to the partition the record is stored on when it is resident, otherwise where",
						"the producer's partitioner sends it.");
					w.Line($"public static bool RemoveAndProduce(this {cacheFullName} cache, {enrichInfo.KeyTypeName} key) => RemoveAndProduce(cache, Prague.Core.PersistenceInfo.UnknownPartition, key);");

					w.Line();
					w.Summary("Removes a document from the cache and produces a delete (tombstone) message to Kafka partition <paramref name=\"partition\"/>.",
						"The partition is checked before the local cache is written, so a rejected call changes nothing.",
						"Returns whether the local cache held the key; the tombstone is published either way.",
						"<exception cref=\"System.ArgumentOutOfRangeException\">The topic has no such partition.</exception>",
						"<exception cref=\"System.InvalidOperationException\">The key is stored on a different partition.</exception>");
					w.Method($"public static bool RemoveAndProduce(this {cacheFullName} cache, int partition, {enrichInfo.KeyTypeName} key)", (ref CodeWriter w) => {
						w.Line("var target = ResolvePartition(cache, partition, key);");
						w.Line("var removed = cache.Cache.Remove(key, out _);");
						w.Line($"{namespaceName}.CacheMarshall.Delete(cache, target, key);");
						w.Line("return removed;");
					});

					w.Line();
					w.Method($"private static int ResolvePartition({cacheFullName} cache, int partition, {enrichInfo.KeyTypeName} key)", (ref CodeWriter w) => {
						w.Line("var stored = cache.Cache.TryGet(key, out var resident)");
						w.Line("	? ((Prague.Core.IPragueMetadataSettable)resident).__PragueMetadata__.Partition");
						w.Line("	: Prague.Core.PersistenceInfo.UnknownPartition;");
						w.Line("return Prague.Kafka.Generated.PartitionRouting.Resolve(partition, stored, cache._partitionCount, cache.Topic);");
					});

					// ForceProduceAll: re-emit every resident record onto the topic. A repair tool, not an operation:
					// the snapshot takes every store lock, and the produce is one record per resident key. It reuses
					// the same full-scan the generated CreateDump takes (Query().ExecutePooled()), so Core gains no
					// new surface and the per-record produce is the ordinary CacheMarshall.Produce.
					w.Line();
					w.Summary("Produces every record currently resident in this cache to Kafka, unconditionally.",
						"<para>",
						"This is a repair operation, not part of normal writing: it snapshots the whole store (taking every",
						"store lock for the duration of the snapshot) and then produces one record per resident key, whether",
						"or not anything changed. Use it to re-seed a topic — after a retention or compaction mishap, to",
						"bootstrap a new downstream consumer, or to re-publish state produced by an older schema. Every",
						"consumer receives the records through its ordinary equality gate, so a consumer that already holds",
						"the same state sees no change; this process's own consumer skips them as self-produced.",
						"</para>",
						"<para>",
						"The snapshot is taken once, before the first produce; records written after it are not included.",
						"The method does not block on delivery. Returns the number of records produced.",
						"</para>");
					w.Method($"public static int ForceProduceAll(this {cacheFullName} cache)", (ref CodeWriter w) => {
						w.If("cache._producer == null || cache._topicName == null", (ref CodeWriter w) => {
							w.Line("throw new System.InvalidOperationException(\"Producer not configured. Ensure this cache is registered with Kafka.\");");
						});
						w.Line("using var all = cache.Query().ExecutePooled();");
						w.For("var i = 0; i < all.Count; i++", (ref CodeWriter w) => {
							w.Line("var document = all[i];");
							// Each record goes back to the partition it is stored on; one written here without a
							// partition goes where the partitioner sends it, as its first produce did.
							w.Line("var partition = ((Prague.Core.IPragueMetadataSettable)document).__PragueMetadata__.Partition;");
							w.Line($"{namespaceName}.CacheMarshall.Produce(cache, partition, {keyExpression}, document);");
						});
						w.Line("return all.Count;");
					});

					GenerateConfigureProducerExtension(ref w, cacheFullName);
				}
			});
		});
		w.Line();
	}

	private static void GenerateConfigureProducerExtension(ref CodeWriter w, string cacheFullName) {
		w.Line();
		w.Summary("Configures the Kafka producer for this cache instance (internal use only).");
		w.Method($"internal static void ConfigureProducer(this {cacheFullName} cache, IO.KafkaCacheProducer producer, string topicName)", (ref CodeWriter w) => {
			w.Line("cache._producer = producer;");
			w.Line("cache._topicName = topicName;");
		});
	}

	private static void ExecuteKafkaExtensions(Compilation compilation, ImmutableArray<TypeDeclarationSyntax> types,
		SourceProductionContext context) {
		if (types.IsDefaultOrEmpty)
			return;

		var ctx = new CompilationContext(compilation);

		// Check if Prague.Kafka assembly is referenced
		if (!ctx.HasKafkaAssembly)
			return; // Kafka assembly not referenced, skip generation

		// Get the KafkaCacheHandlersBuilder type for method introspection
		var kafkaHandlersBuilderType =
			compilation.GetTypeByMetadataName("Prague.Kafka.KafkaCacheHandlersBuilder")!;

		var processedTypes = new HashSet<string>();
		var cacheInfoList = new List<CacheInfo>();
		var enrichInfoList = new List<EnrichInfo>();

		// Collect all cache types
		foreach (var typeDeclaration in types) {
			context.CancellationToken.ThrowIfCancellationRequested();

			var semanticModel = compilation.GetSemanticModel(typeDeclaration.SyntaxTree);
			if (semanticModel.GetDeclaredSymbol(typeDeclaration) is not INamedTypeSymbol classSymbol)
				continue;

			var typeId = $"{classSymbol.ContainingNamespace.ToDisplayString()}.{classSymbol.Name}";
			if (!processedTypes.Add(typeId))
				continue;

			// Skip generated classes
			var members = classSymbol.GetMembers();
			var hasInMemoryCacheField = members
				.OfType<IFieldSymbol>()
				.Any(f => f.Name == "Cache" && f.Type.Name.StartsWith("InMemoryCache"));
			if (hasInMemoryCacheField)
				continue;

			var attribute = FindAttribute(classSymbol, AttributeNames.DataCache);

			if (attribute == null)
				continue;

			// Skip non-sealed classes with inheritors (abstract or non-sealed base classes)
			// Only generate Kafka extensions for leaf classes (sealed or classes with no inheritors)
			if (!classSymbol.IsSealed) {
				var derivedTypes = FindAllDerivedTypes(classSymbol, compilation);
				if (derivedTypes.Count > 0)
					continue; // Skip base classes, only generate for leaf classes
			}

			// Get cache class name
			var cacheClassName = GetCacheClassNameFromAttribute(attribute) ?? $"{classSymbol.Name}Cache";

			// Get key type using helper
			var (keyProperty, keyTypeName, keyPropertyName) = ExtractKeyInfo(classSymbol);

			var cacheInfo = new CacheInfo {
				Namespace = classSymbol.ContainingNamespace.ToDisplayString(),
				CacheClassName = cacheClassName,
				DocumentClassName = classSymbol.Name,
				DocumentTypeName = classSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
				KeyTypeName = keyTypeName,
				KeyPropertyName = keyPropertyName
			};

			cacheInfoList.Add(cacheInfo);

			// Also collect properties with [DataCacheFromTimestamp] for Enrich methods
			// Always generate Enrich method (even if no timestamp properties) to make it a no-op
			var timestampProperties = classSymbol.GetMembers()
				.OfType<IPropertySymbol>()
				.Where(p => FindAttribute(p, "Prague.Core.DataCacheFromTimestampAttribute") != null)
				.ToList();

			// Collect properties with [DataCacheHeader] attribute
			var headerProperties = classSymbol.GetMembers()
				.OfType<IPropertySymbol>()
				.Select(p => new {
					Property = p,
					HeaderAttribute = FindAttribute(p, "Prague.Core.DataCacheHeaderAttribute")
				})
				.Where(x => x.HeaderAttribute != null)
				.Select(x => {
					// Get header name from attribute constructor arg, or use property name
					var headerName = x.HeaderAttribute!.ConstructorArguments.FirstOrDefault().Value as string
					                 ?? x.Property.Name;
					return new HeaderPropertyInfo {
						PropertyName = x.Property.Name,
						PropertyType = x.Property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
						HeaderName = headerName
					};
				})
				.ToList();

			var enrichInfo = new EnrichInfo {
				Namespace = classSymbol.ContainingNamespace.ToDisplayString(),
				DocumentTypeName = classSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
				CacheClassName = cacheClassName,
				KeyTypeName = keyTypeName,
				KeyPropertyName = keyProperty?.Name ?? "",
				TimestampProperties = timestampProperties.Select(p => new TimestampPropertyInfo {
					PropertyName = p.Name,
					PropertyType = p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
				}).ToList(),
				HeaderProperties = headerProperties,
				IsReadOnly = FindAttribute(classSymbol, AttributeNames.PragueReadOnly) != null
			};

			enrichInfoList.Add(enrichInfo);
		}

		if (cacheInfoList.Count == 0)
			return;

		// Generate the extension methods file
		var source = GenerateKafkaExtensions(cacheInfoList, kafkaHandlersBuilderType);
		context.AddSource("Prague.Kafka.Extensions.g.cs", SourceText.From(source, Encoding.UTF8));

		// Generate the Enrich extension methods file (always generate, even if no timestamp properties for no-op methods)
		if (enrichInfoList.Count > 0) {
			var enrichSource = GenerateKafkaEnrichExtensions(enrichInfoList);
			context.AddSource("Prague.Kafka.EnrichExtensions.g.cs", SourceText.From(enrichSource, Encoding.UTF8));
		}
	}

	private static string GenerateKafkaExtensions(List<CacheInfo> cacheInfoList,
		INamedTypeSymbol kafkaHandlersBuilderType) {
		var w = new CodeWriter(stackalloc char[4096]);
		w.Line("// <auto-generated/>");
		w.Line("// This file was generated by Prague.Codegen. DO NOT EDIT!");
		w.Line("#nullable enable");
		w.Pragma("warning disable CS1591, CS8601, CS8625, CS8619");
		w.Line();
		w.Namespace("Prague.Kafka");
		w.Using("System");
		w.Using("Prague.Core");

		// Add unique namespaces
		var uniqueNamespaces = cacheInfoList.Select(c => c.Namespace).Distinct().OrderBy(n => n);
		foreach (var ns in uniqueNamespaces)
			w.Using(ns);

		w.Line();
		w.Summary("Generated extension methods for KafkaCacheHandlersBuilder to add cache handlers with type safety.");
		w.Class("public static class KafkaCacheHandlersBuilderExtensions", (ref CodeWriter w) => {
			// Generate extension methods for each cache
			foreach (var cacheInfo in cacheInfoList)
				GenerateExtensionMethodsForCache(ref w, cacheInfo, kafkaHandlersBuilderType);
		});
		return w.ToString();
	}

	private static void GenerateExtensionMethodsForCache(ref CodeWriter w, CacheInfo cacheInfo,
		INamedTypeSymbol kafkaHandlersBuilderType) {
		var methodName = $"Add{cacheInfo.CacheClassName}";
		var cacheFullName = $"{cacheInfo.Namespace}.{cacheInfo.CacheClassName}";

		// Find all public AddCache methods on KafkaCacheHandlersBuilder
		var addCacheMethods = kafkaHandlersBuilderType.GetMembers("AddCache")
			.OfType<IMethodSymbol>()
			.Where(m => m.IsGenericMethod
			            && m.TypeParameters.Length == 3 // TCacheEntity, TKey, TValue
			            && m.DeclaredAccessibility == Accessibility.Public)
			.ToList();

		// Track generated signatures to avoid duplicates
		var generatedSignatures = new HashSet<string>();

		foreach (var addCacheMethod in addCacheMethods) {
			// Get the return type and substitute generic parameters
			var returnTypeStr =
				$"KafkaCacheHandlerBuilder<{cacheFullName}, {cacheInfo.KeyTypeName}, {cacheInfo.DocumentTypeName}>";

			// Get the method parameters (excluding the generic type parameters)
			var parameters = addCacheMethod.Parameters;

			// Determine if this method has a topicName parameter
			var hasTopicNameParam = parameters.Any(p => p.Type.SpecialType == SpecialType.System_String);

			// Build parameter list for the extension method
			var extensionParams = new List<string>();
			var callParams = new List<string>();

			foreach (var param in parameters) {
				var paramType = param.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
				var paramName = param.Name;
				var hasDefault = param.HasExplicitDefaultValue;

				// Skip the topicName parameter if we're creating a version without it
				if (param.Type.SpecialType == SpecialType.System_String && paramName == "topicName") {
					// For the call, use the Topic constant
					callParams.Add($"{cacheFullName}.Topic");
					continue;
				}

				// Skip the isInternal parameter - internal caches have a dedicated AddInternal{CacheName}() method
				if (paramName == "isInternal") {
					callParams.Add("false");
					continue;
				}

				// Add parameter to extension method signature
				var paramDeclaration = hasDefault
					? $"{paramType} {paramName} = default"
					: $"{paramType} {paramName}";
				extensionParams.Add(paramDeclaration);
				callParams.Add(paramName);
			}

			// Generate the extension method
			var extensionParamsStr = extensionParams.Count > 0 ? ", " + string.Join(", ", extensionParams) : "";
			var signature = $"{methodName}({string.Join(",", extensionParams.Select(p => p.Split(' ')[0]))})";

			if (!generatedSignatures.Contains(signature)) {
				generatedSignatures.Add(signature);

				w.Line();
				w.Summary($"Adds {cacheInfo.CacheClassName} to the Kafka cache handlers.");
				w.Method($"public static {returnTypeStr} {methodName}(this KafkaCacheHandlersBuilder builder{extensionParamsStr})", (ref CodeWriter w) => {
					var callParamsStr = string.Join(", ", callParams);
					w.Line($"return builder.AddCache<{cacheFullName}, {cacheInfo.KeyTypeName}, {cacheInfo.DocumentTypeName}>({callParamsStr});");
				});
			}

			// If this method has a topicName parameter, also generate an overload WITH topicName
			if (hasTopicNameParam) {
				var extensionParamsWithTopic = new List<string> { "string topicName" };
				var callParamsWithTopic = new List<string> { "topicName" };

				foreach (var param in parameters) {
					if (param.Type.SpecialType == SpecialType.System_String &&
					    param.Name == "topicName") continue; // Already added

					var paramType = param.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
					var paramName = param.Name;
					var hasDefault = param.HasExplicitDefaultValue;

					// Skip the isInternal parameter - internal caches have a dedicated AddInternal{CacheName}() method
					if (paramName == "isInternal") {
						callParamsWithTopic.Add("false");
						continue;
					}

					var paramDeclaration = hasDefault
						? $"{paramType} {paramName} = default"
						: $"{paramType} {paramName}";
					extensionParamsWithTopic.Add(paramDeclaration);
					callParamsWithTopic.Add(paramName);
				}

				var extensionParamsWithTopicStr = string.Join(", ", extensionParamsWithTopic);
				var signatureWithTopic =
					$"{methodName}({string.Join(",", extensionParamsWithTopic.Select(p => p.Split(' ')[0]))})";

				if (!generatedSignatures.Contains(signatureWithTopic)) {
					generatedSignatures.Add(signatureWithTopic);

					w.Line();
					w.Summary($"Adds {cacheInfo.CacheClassName} to the Kafka cache handlers with custom topic name.");
					w.Method($"public static {returnTypeStr} {methodName}(this KafkaCacheHandlersBuilder builder, {extensionParamsWithTopicStr})", (ref CodeWriter w) => {
						var callParamsWithTopicStr = string.Join(", ", callParamsWithTopic);
						w.Line($"return builder.AddCache<{cacheFullName}, {cacheInfo.KeyTypeName}, {cacheInfo.DocumentTypeName}>({callParamsWithTopicStr});");
					});
				}
			}
		}

		// Generate AddInternal{CacheName} method - cache is registered but not connected to Kafka consumer
		var internalMethodName = $"AddInternal{cacheInfo.CacheClassName}";
		var internalTopicName = $"Prague.{cacheInfo.TopicNameTemplate}.Internal";
		w.Line();
		w.Summary($"Adds {cacheInfo.CacheClassName} as an internal cache (not connected to Kafka consumer). User manages its data manually.");
		w.Method($"public static {$"KafkaCacheHandlerBuilder<{cacheFullName}, {cacheInfo.KeyTypeName}, {cacheInfo.DocumentTypeName}>"} {internalMethodName}(this KafkaCacheHandlersBuilder builder)", (ref CodeWriter w) => {
			w.Line($"return builder.AddInternalCache<{cacheFullName}, {cacheInfo.KeyTypeName}, {cacheInfo.DocumentTypeName}>(\"{internalTopicName}\");");
		});
	}

	private static string GenerateKafkaEnrichExtensions(List<EnrichInfo> enrichInfoList) {
		var w = new CodeWriter(stackalloc char[4096]);
		w.Line("// <auto-generated/>");
		w.Line("// This file was generated by Prague.Codegen. DO NOT EDIT!");
		w.Line("#nullable enable");
		w.Pragma("warning disable CS1591, CS8601, CS8625, CS8619");
		w.Line();

		// Generate concrete enricher classes in Prague.Kafka.Generated namespace
		w.NamespaceBlock("Prague.Kafka.Generated", (ref CodeWriter w) => {
			w.Using("System");
			w.Using("Nanov.Kafka");
			w.Using("Prague.Core");

			// Add unique namespaces
			var uniqueNamespaces = enrichInfoList.Select(e => e.Namespace).Distinct().OrderBy(n => n);
			foreach (var ns in uniqueNamespaces)
				w.Using(ns);

			w.Line();

			// Generate concrete enricher classes (if entity has timestamp or header properties)
			foreach (var enrichInfo in enrichInfoList)
				if (enrichInfo.TimestampProperties.Count > 0 || enrichInfo.HeaderProperties.Count > 0)
					GenerateConcreteEnricher(ref w, enrichInfo);

			// Generate concrete dericher classes (always generate, even if no header properties for no-op)
			foreach (var enrichInfo in enrichInfoList)
				GenerateConcreteDericher(ref w, enrichInfo);

			// Generate producer helper classes for each cache
			foreach (var enrichInfo in enrichInfoList)
				GenerateProducerHelper(ref w, enrichInfo);
		});

		w.Line();

		// Generate IEnrichable implementations for each entity in their own namespace
		foreach (var enrichInfo in enrichInfoList)
			GenerateIEnrichableImplementation(ref w, enrichInfo);

		// Generate producer extension methods in Prague.Kafka namespace
		GenerateProducerExtensions(ref w, enrichInfoList);

		return w.ToString();
	}

	private static void GenerateConcreteEnricher(ref CodeWriter w, EnrichInfo enrichInfo) {
		var typeName = enrichInfo.DocumentTypeName;
		var simpleTypeName = typeName.Split('.').Last();
		var enricherClassName = $"{simpleTypeName}ItemEnricher";

		w.Summary($"Enricher for {simpleTypeName} with timestamp and/or header properties.");
		w.Class($"internal sealed class {enricherClassName} : Enricher<{typeName}>", (ref CodeWriter w) => {
			w.Line($"public static readonly {enricherClassName} Instance = new();").Line();
			w.Line($"private {enricherClassName}() {{ }}").Line();
			// Zero-allocation raw-header overload — the only consume path is RawConsumer.
			var info = enrichInfo;
			w.Method($"public override void Enrich({typeName} entity, in RawHeaders headers, Timestamp timestamp)", (ref CodeWriter w) => {
				EmitEnrichBody(ref w, info, raw: true);
			});
		});
		w.Line();
	}

	/// <summary>
	///   Emits the shared body of both <c>Enrich</c> overloads. The only differences between the
	///   managed-<c>Headers</c> path and the zero-alloc raw path are the header iteration, the
	///   header-name comparison, and how the value bytes are accessed.
	/// </summary>
	private static void EmitEnrichBody(ref CodeWriter w, EnrichInfo enrichInfo, bool raw) {
		// Value accessor: raw yields a `ReadOnlySpan<byte> value` per header; managed yields a byte[].
		var valueExpr = raw ? "value" : "header.GetValueBytes()";

		// Generate header enrichment
		if (enrichInfo.HeaderProperties.Count > 0) {
			void EmitProperties(ref CodeWriter w) {
				// Generate if-else chain with Ascii.Equals instead of switch
				var isFirst = true;
				foreach (var prop in enrichInfo.HeaderProperties) {
					var ifKeyword = isFirst ? "if" : "else if";
					// raw compares the UTF-8 name span to a u8 literal; managed compares to header.Key.
					var nameCmp = raw
						? $"System.Text.Ascii.Equals(name, \"{prop.HeaderName}\"u8)"
						: $"System.Text.Ascii.Equals(\"{prop.HeaderName}\", header.Key)";
					w.Line($"{ifKeyword} ({nameCmp})");
					w.OpenBrace();

					// Generate conversion based on property type
					if (prop.PropertyType == "int" || prop.PropertyType == "int?") {
						// Raw format (exactly 4 bytes, BitConverter legacy) checked first via length — unambiguous.
						// MessagePackExact fallback covers the canonical post-Task-1 format (variable length).
						// Braces scope `headerBytes`, `intValue`, `intValueMp` so multiple int properties don't collide.
						w.Line("{");
						w.IncreaseIndent();
						w.Line($"var headerBytes = {valueExpr};");
						w.If("Prague.Kafka.SerDe.HeadersSerDe.TryDeserializeInt(headerBytes, out var intValue)");
						w.Line($"entity.{prop.PropertyName} = intValue;");
						w.ElseIf("Prague.Kafka.SerDe.HeadersSerDe.TryDeserializeMessagePackExact<int>(headerBytes, out var intValueMp)");
						w.Line($"entity.{prop.PropertyName} = intValueMp;");
						w.CloseBrace();
						w.DecreaseIndent();
						w.Line("}");
					}
					else if (prop.PropertyType == "long" || prop.PropertyType == "long?") {
						// Raw format (exactly 8 bytes, BitConverter legacy) checked first via length — unambiguous.
						// MessagePackExact fallback covers the canonical post-Task-1 format (variable length).
						// Braces scope `headerBytes`, `longValue`, `longValueMp` so multiple long properties don't collide.
						w.Line("{");
						w.IncreaseIndent();
						w.Line($"var headerBytes = {valueExpr};");
						w.If("Prague.Kafka.SerDe.HeadersSerDe.TryDeserializeLong(headerBytes, out var longValue)");
						w.Line($"entity.{prop.PropertyName} = longValue;");
						w.ElseIf("Prague.Kafka.SerDe.HeadersSerDe.TryDeserializeMessagePackExact<long>(headerBytes, out var longValueMp)");
						w.Line($"entity.{prop.PropertyName} = longValueMp;");
						w.CloseBrace();
						w.DecreaseIndent();
						w.Line("}");
					}
					else if (IsType(prop.PropertyType, "string")) {
						w.Line($"entity.{prop.PropertyName} = Prague.Kafka.SerDe.HeadersSerDe.DeserializeString({valueExpr});");
					}
					else if (IsType(prop.PropertyType, "System.Guid")) {
						w.If($"Prague.Kafka.SerDe.HeadersSerDe.TryDeserializeGuid({valueExpr}, out var guidValue)", (ref CodeWriter w) => {
							w.Line($"entity.{prop.PropertyName} = guidValue;");
						});
					}
					else {
						// For other types, use MessagePack deserializer
						// PropertyType is already FQF (with "global::" prefix).
						w.If($"Prague.Kafka.SerDe.HeadersSerDe.TryDeserializeMessagePack<{prop.PropertyType}>({valueExpr}, out var msgPackValue)", (ref CodeWriter w) => {
							w.Line($"entity.{prop.PropertyName} = msgPackValue;");
						});
					}

					w.CloseBrace();
					isFirst = false;
				}
			}

			if (raw) {
				w.ForEach("var (name, value) in headers", EmitProperties);
			} else {
				w.Line("// Enrich from headers - optimized with CollectionsMarshal.AsSpan and Ascii.Equals");
				w.Line("var headersSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(");
				w.Indent((ref CodeWriter w) => {
					w.Line("System.Runtime.CompilerServices.Unsafe.As<System.Collections.Generic.List<Nanov.Kafka.IHeader>>(headers.BackingList));");
				});
				w.ForEach("ref readonly var header in headersSpan", EmitProperties);
			}
		}

		// Generate timestamp enrichment
		foreach (var prop in enrichInfo.TimestampProperties) {
			w.Line($"// Set {prop.PropertyName} from Kafka timestamp");

			// Determine conversion based on property type
			if (IsType(prop.PropertyType, "long"))
				w.Line($"entity.{prop.PropertyName} = timestamp.UnixTimestampMs;");
			else if (IsType(prop.PropertyType, "System.DateTime"))
				w.Line($"entity.{prop.PropertyName} = timestamp.UtcDateTime;");
			else if (IsType(prop.PropertyType, "System.DateTimeOffset"))
				w.Line($"entity.{prop.PropertyName} = new System.DateTimeOffset(timestamp.UtcDateTime, System.TimeSpan.Zero);");
		}
	}

	private static void GenerateConcreteDericher(ref CodeWriter w, EnrichInfo enrichInfo) {
		var typeName = enrichInfo.DocumentTypeName;
		var simpleTypeName = typeName.Split('.').Last();
		var dericherClassName = $"{simpleTypeName}Dericher";

		w.Summary($"Dericher for {simpleTypeName} - extracts values from entity and adds them to Kafka headers.");
		var info = enrichInfo;
		w.Class($"internal static class {dericherClassName}", (ref CodeWriter w) => {
			// Managed Headers overload — used by dump/restore.
			w.Attribute("System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)");
			w.Method($"public static void Derich({typeName} entity, Headers headers)", (ref CodeWriter w) => {
				EmitDerichBody(ref w, info);
			});
			w.Line();
			// Inline KafkaHeaders overload — used by the raw produce path. The header-value byte[]s
			// convert implicitly to ReadOnlyMemory<byte>, so the body is identical.
			w.Attribute("System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)");
			w.Method($"public static void Derich({typeName} entity, ref Nanov.Kafka.KafkaHeaders headers)", (ref CodeWriter w) => {
				EmitDerichBody(ref w, info);
			});
		});
		w.Line();
	}

	/// <summary>
	///   Emits the shared body of both <c>Derich</c> overloads: appends each <c>[DataCacheHeader]</c>
	///   property's serialized bytes to <c>headers</c>. <c>byte[]</c> binds to both
	///   <c>Headers.Add(string, byte[])</c> and <c>KafkaHeaders.Add(string, ReadOnlyMemory&lt;byte&gt;)</c>.
	/// </summary>
	private static void EmitDerichBody(ref CodeWriter w, EnrichInfo enrichInfo) {
		// Generate header deriching - extract values from entity and add to headers
		if (enrichInfo.HeaderProperties.Count > 0) {
			foreach (var prop in enrichInfo.HeaderProperties) {
				w.Line($"// Add {prop.HeaderName} header from {prop.PropertyName} property");

				// Generate serialization based on property type
				if (prop.PropertyType == "int") {
					w.Line($"headers.Add(\"{prop.HeaderName}\", Prague.Kafka.SerDe.HeadersSerDe.SerializeMessagePack(entity.{prop.PropertyName}));");
				}
				else if (prop.PropertyType == "int?") {
					w.If($"entity.{prop.PropertyName}.HasValue", (ref CodeWriter w) => {
						w.Line($"headers.Add(\"{prop.HeaderName}\", Prague.Kafka.SerDe.HeadersSerDe.SerializeMessagePack(entity.{prop.PropertyName}.Value));");
					});
				}
				else if (prop.PropertyType == "long") {
					w.Line($"headers.Add(\"{prop.HeaderName}\", Prague.Kafka.SerDe.HeadersSerDe.SerializeMessagePack(entity.{prop.PropertyName}));");
				}
				else if (prop.PropertyType == "long?") {
					w.If($"entity.{prop.PropertyName}.HasValue", (ref CodeWriter w) => {
						w.Line($"headers.Add(\"{prop.HeaderName}\", Prague.Kafka.SerDe.HeadersSerDe.SerializeMessagePack(entity.{prop.PropertyName}.Value));");
					});
				}
				else if (IsType(prop.PropertyType, "string")) {
					w.If($"entity.{prop.PropertyName} != null", (ref CodeWriter w) => {
						w.Line($"headers.Add(\"{prop.HeaderName}\", Prague.Kafka.SerDe.HeadersSerDe.SerializeString(entity.{prop.PropertyName}));");
					});
				}
				else if (prop.PropertyType == "System.Guid" || prop.PropertyType == "global::System.Guid") {
					w.Line($"headers.Add(\"{prop.HeaderName}\", Prague.Kafka.SerDe.HeadersSerDe.SerializeGuid(entity.{prop.PropertyName}));");
				}
				else if (prop.PropertyType == "System.Guid?" || prop.PropertyType == "global::System.Guid?") {
					w.If($"entity.{prop.PropertyName}.HasValue", (ref CodeWriter w) => {
						w.Line($"headers.Add(\"{prop.HeaderName}\", Prague.Kafka.SerDe.HeadersSerDe.SerializeGuid(entity.{prop.PropertyName}.Value));");
					});
				}
				else {
					// For other types, use MessagePack serializer
					w.If($"entity.{prop.PropertyName} != null", (ref CodeWriter w) => {
						w.Line($"headers.Add(\"{prop.HeaderName}\", Prague.Kafka.SerDe.HeadersSerDe.SerializeMessagePack(entity.{prop.PropertyName}));");
					});
				}
			}
		}
		else {
			// No-op dericher - no header properties to add
			w.Line("// No header properties to derich");
		}
	}

	private static void GenerateIEnrichableImplementation(ref CodeWriter w, EnrichInfo enrichInfo) {
		var typeName = enrichInfo.DocumentTypeName;
		var simpleTypeName = typeName.Split('.').Last();
		var namespaceName = enrichInfo.Namespace;
		var cacheClassName = enrichInfo.CacheClassName;
		var cacheFullName = $"{namespaceName}.{cacheClassName}";

		string enricherInstance;
		if (enrichInfo.TimestampProperties.Count > 0 || enrichInfo.HeaderProperties.Count > 0) {
			var enricherClassName = $"{simpleTypeName}ItemEnricher";
			enricherInstance = $"Prague.Kafka.Generated.{enricherClassName}.Instance";
		}
		else {
			enricherInstance = $"Prague.Kafka.Generated.NoOpEnricher<{typeName}>.Instance";
		}

		w.NamespaceBlock(namespaceName, (ref CodeWriter w) => {
			w.Class($"public partial class {simpleTypeName} : Prague.Kafka.IEnrichable<{typeName}>", (ref CodeWriter w) => {
				w.Summary("Gets the enricher for this entity type.");
				w.Method($"public static Prague.Kafka.Generated.Enricher<{typeName}> GetEnricher()", (ref CodeWriter w) => {
					w.Line($"return {enricherInstance};");
				});
				w.Line();
				w.Summary("Extracts values from entity and adds them to Kafka headers (dericher).");
				w.Attribute("System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)");
				w.Method($"public static void Derich({typeName} entity, Nanov.Kafka.Headers headers)", (ref CodeWriter w) => {
					w.Line($"Prague.Kafka.Generated.{simpleTypeName}Dericher.Derich(entity, headers);");
				});
				w.Line();
				w.Summary("Allocation-free dericher for the raw produce path.");
				w.Attribute("System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)");
				w.Method($"public static void Derich({typeName} entity, ref Nanov.Kafka.KafkaHeaders headers)", (ref CodeWriter w) => {
					w.Line($"Prague.Kafka.Generated.{simpleTypeName}Dericher.Derich(entity, ref headers);");
				});
			});
		});
		w.Line();

		// Generate cache partial class with internal producer and topic properties
		w.NamespaceBlock(namespaceName, (ref CodeWriter w) => {
			w.Using("Prague.Core");
			w.Class($"public partial class {cacheClassName} : Prague.Kafka.IKafkaCache, Prague.Kafka.IKafkaProducerConfigurable<{cacheFullName}>, Prague.Kafka.IKafkaConfigurable<{cacheFullName}>", (ref CodeWriter w) => {
				w.Line("internal Prague.Kafka.IO.KafkaCacheProducer? _producer;");
				w.Line("internal string? _topicName;");
				w.Line("internal int _partitionCount;").Line();
				w.Summary("Gets the configured Kafka topic name.");
				w.Line("public string Topic => _topicName ?? TopicNameTemplate;").Line();
				w.Summary("Partition count of the Kafka topic, read from topic metadata when the consumer starts; 0 until then or when unknown.");
				w.Line("public int PartitionCount => _partitionCount;").Line();
				w.Summary("Configures the partition count of the Kafka topic for a cache instance.");
				w.Method($"public static void ConfigurePartitionCount({cacheFullName} cache, int partitionCount)", (ref CodeWriter w) => {
					w.Line("cache._partitionCount = partitionCount;");
				});
				w.Line();
				w.Summary("Configures the Kafka topic for a cache instance.");
				w.Method($"public static void ConfigureTopic({cacheFullName} cache, string topicName)", (ref CodeWriter w) => {
					w.Line("cache._topicName = topicName;");
				});
				w.Line();
				w.Summary("Configures the Kafka producer for a cache instance.");
				w.Method($"public static void ConfigureProducer({cacheFullName} cache, Prague.Kafka.IO.KafkaCacheProducer producer)", (ref CodeWriter w) => {
					w.Line("cache._producer = producer;");
				});
				w.Line();
				GenerateCreateDumpMethod(ref w, enrichInfo);
			});
		});
		w.Line();
	}

	private static void GenerateCreateDumpMethod(ref CodeWriter w, EnrichInfo enrichInfo) {
		var keyType = enrichInfo.KeyTypeName;
		var docType = enrichInfo.DocumentTypeName;
		var keyAccessor = string.IsNullOrEmpty(enrichInfo.KeyPropertyName) ? "GetKey()" : enrichInfo.KeyPropertyName;

		w.Summary("Creates a dump of all cache entries as serialized Kafka-compatible records.");
		w.Method("public void CreateDump(string path)", (ref CodeWriter w) => {
			w.Line("var topic = _topicName ?? TopicNameTemplate;");
			w.Line("using var allValues = Cache.Query().ExecutePooled();");
			w.Line();
			w.Line("var results = new System.Collections.Generic.List<Prague.Kafka.Dump.PragueConsumeResult>(allValues.Count);");
			w.Line();
			w.For("var i = 0; i < allValues.Count; i++", (ref CodeWriter w) => {
				w.Line("var item = allValues[i];");
				w.Line($"var metadata = ((Prague.Core.IPragueMetadataSettable)(object)item).__PragueMetadata__;");
				w.Line();
				w.Line($"var keyBytes = Prague.Kafka.Generated.CacheSerde<{keyType}>.Serialize(item.{keyAccessor});");
				w.Line($"var valueBytes = Prague.Kafka.Generated.CacheSerde<{docType}>.Serialize(item);");
				w.Line();
				w.Line("var headers = new Nanov.Kafka.Headers();");
				w.Line($"{docType}.Derich(item, headers);");
				w.Line();
				w.Line("var pragueHeaders = new System.Collections.Generic.List<Prague.Kafka.Dump.PragueHeader>(headers.Count);");
				w.For("var h = 0; h < headers.Count; h++", (ref CodeWriter w) => {
					w.Line("var hdr = headers[h];");
					w.Line("pragueHeaders.Add(new Prague.Kafka.Dump.PragueHeader { Key = hdr.Key, Value = hdr.GetValueBytes() });");
				});
				w.Line();
				w.Line("results.Add(new Prague.Kafka.Dump.PragueConsumeResult");
				w.OpenBrace();
				w.Line("Topic = topic,");
				w.Line("Partition = metadata.Partition,");
				w.Line("Offset = metadata.Offset,");
				w.Line("TimestampMs = metadata.Timestamp,");
				w.Line("Key = keyBytes,");
				w.Line("Value = valueBytes,");
				w.Line("Headers = pragueHeaders");
				w.CloseBrace(");");
			});
			w.Line();
			w.Line("var bytes = MessagePack.MessagePackSerializer.Serialize(results, Prague.Kafka.PragueMessagePack.Options);");
			w.Line("var dir = System.IO.Path.GetDirectoryName(path);");
			w.Line("if (dir is not null) System.IO.Directory.CreateDirectory(dir);");
			w.Line("System.IO.File.WriteAllBytes(path, bytes);");
		});
	}

	/// <summary>
	///   Gets the CacheClassName from a DataCacheAttribute, checking both constructor arguments and named arguments.
	/// </summary>
	private static string? GetCacheClassNameFromAttribute(AttributeData attribute) {
		// First check constructor arguments (e.g., [DataCache("MyCache")])
		if (attribute.ConstructorArguments.Length > 0) {
			var constructorArg = attribute.ConstructorArguments[0];
			if (constructorArg.Value is string constructorValue && !string.IsNullOrEmpty(constructorValue))
				return constructorValue;
		}

		// Then check named arguments (e.g., [DataCache(CacheClassName = "MyCache")])
		if (attribute.NamedArguments.Length > 0) {
			var cacheClassNameArg = attribute.NamedArguments
				.FirstOrDefault(kvp => kvp.Key == "CacheClassName");
			if (cacheClassNameArg.Value.Value is string namedValue && !string.IsNullOrEmpty(namedValue))
				return namedValue;
		}

		return null;
	}
}
