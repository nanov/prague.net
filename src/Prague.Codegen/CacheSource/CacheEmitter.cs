namespace Prague.Codegen;

using System.Text;
using Microsoft.CodeAnalysis;

/// <summary>Writes the cache of one row: the store with its writes and indexes, its registration, its filters and its joins.</summary>
internal sealed class CacheEmitter {
	private const string Hidden = "    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]\n";
	private const string Inlined = "        [MethodImpl(MethodImplOptions.AggressiveInlining)]\n";
	private const string KafkaInterfaces = ",\n    global::Prague.Kafka.IKafkaCache,\n    global::Prague.Kafka.IKafkaConfigurable<$Cache>,\n    global::Prague.Kafka.IKafkaProducerConfigurable<$Cache>";

	private readonly StringBuilder _b = new();
	private readonly SourceCache _cache;
	private readonly CacheSourceContext _context;
	private readonly List<CacheFilter> _filters;

	private CacheEmitter(SourceCache cache, CacheSourceContext context, List<CacheFilter> filters) {
		_cache = cache;
		_context = context;
		_filters = filters;
	}

	public static string Emit(SourceCache cache, CacheSourceContext context, List<CacheFilter> filters) {
		var emitter = new CacheEmitter(cache, context, filters);
		RowEmitter.FileHead(emitter._b, cache.Row.Type);
		var start = emitter._b.Length;
		emitter.Write();
		foreach (var (token, value) in emitter.Tokens())
			emitter._b.Replace(token, value, start, emitter._b.Length - start);
		return emitter._b.ToString();
	}

	private IEnumerable<(string Token, string Value)> Tokens() => new[] {
		("$Access", _cache.Row.Access),
		("$Cache", _cache.Reference.CacheName),
		("$Row", _cache.Row.FullName),
		("$Name", _cache.Row.Name),
		("$Update", _cache.Row.UpdateFullName ?? _cache.Row.FullName),
		("$Key", _cache.Reference.KeyName),
		("$key", _cache.Key.Escaped),
		("$Topic", _cache.Topic.Replace("\\", "\\\\").Replace("\"", "\\\"")),
		("$Parsable", IsKeyParsable ? "true" : "false")
	};

	/// <summary>Whether Prague.Api can read the key from a route.</summary>
	private bool IsKeyParsable => _cache.Reference.KeyType.SpecialType == SpecialType.System_String || IsParsed(_cache.Reference.KeyType);

	private static bool IsParsed(ITypeSymbol type)
		=> type.IsValueType && type.AllInterfaces.Any(static i => i.OriginalDefinition.ToDisplayString() == "System.ISpanParsable<TSelf>")
		   && type.AllInterfaces.Any(static i => i.OriginalDefinition.ToDisplayString() == "System.IComparable<T>");

	private void Write() {
		var edits = _cache is { IsProducible: true, Row.UpdateName: not null };
		var head = CacheSourceText.Head
			.Replace("$Producible", _cache.IsProducible ? "" : "(Producible = false)")
			.Replace("$Interfaces", _context.HasKafka ? KafkaInterfaces : "");
		var cut = head.IndexOf("$Indexes", StringComparison.Ordinal);
		_b.Append(head, 0, cut);
		foreach (var filter in _filters.Where(static f => f.IsExplicit))
			_b.Append($"        {filter.Name}Index = {filter.Create()};\n        DataCacheStatisticsMarshall.AddIndex(_statistics, \"{filter.Name}Index\", DataCacheIndexType.{filter.Kind}, {filter.Name}Index);\n");
		_b.Append(head, cut + "$Indexes".Length, head.Length - cut - "$Indexes".Length).Append('\n');
		WriteIndexes();
		WriteJoinedCaches();
		if (!_cache.IsProducible)
			_b.AppendLine(CacheSourceText.InterfaceWrites);
		else
			_b.AppendLine(CacheSourceText.Writes.Replace("$Taken", TakenBody));
		if (edits)
			_b.AppendLine(CacheSourceText.WriteCallbacks);
		if (_context.HasKafka) {
			_b.AppendLine(CacheSourceText.Kafka);
			_b.AppendLine(_cache.IsProducible ? CacheSourceText.Produce : CacheSourceText.NoProduce);
			if (edits)
				_b.AppendLine(CacheSourceText.ProduceCallbacks);
		}
		_b.AppendLine(CacheSourceText.Reads.Replace("$Joins", Wiring()));
		WriteQueryParser();
		_b.AppendLine("}");
		WriteFilters();
		if (_context.HasKafka)
			WriteRegistration();
	}

	/// <summary>
	///   A row of a class others derive from is stored and produced as a plain row: MessagePack picks a union's tag by the exact
	///   class, and writes nil for one it does not know, such as an update's.
	/// </summary>
	private string TakenBody
		=> _cache.Row.Subclasses.Any(static s => s.TakesEdits) ? "        => document.__AsRow();\n"
			: _cache.Row.TakesEdits ? "    {\n        document.__TakeEdits();\n        return document;\n    }\n"
			: "        => document;\n";

	// ---- indexes --------------------------------------------------------------------------------------------------------

	private void WriteIndexes() {
		foreach (var filter in _filters) {
			var name = filter.Name;
			if (filter.ForeignKey is not null) {
				var (type, create) = filter.ForeignKeyIndex();
				_b.AppendLine($$"""

				    /// <summary>The rows by their {{name}}, which joins and filters use and the executable registers.</summary>
				{{Hidden}}    public {{type}} {{name}}Index
				        => field ??= Cache.GetDerivedIndex<{{type}}>("{{name}}", DerivedIndexUse.ForeignKey, "$Cache");

				    /// <summary>Builds the {{name}} index.</summary>
				{{Hidden}}    public static object CreateDerivedForeignKeyIndex{{name}}(InMemoryDataCache<$Key, $Row> cache)
				        => cache.{{create}};
				""");
				continue;
			}
			if (filter.IsExplicit) {
				_b.AppendLine($"\n    /// <summary>The rows by their {name}.</summary>\n    public {filter.IndexType(filter.IsOrdered ? "Range" : "Equality")} {name}Index {{ get; }}");
				continue;
			}
			void Derived(string suffix, string use) => _b.AppendLine($$"""

			    /// <summary>The index With{{name}} and Without{{name}} use, which the executable registers.</summary>
			{{Hidden}}    public {{filter.IndexType(use)}} {{name}}{{suffix}}
			        => field ??= Cache.GetDerivedIndex<{{filter.IndexType(use)}}>("{{name}}", DerivedIndexUse.{{use}}, "$Cache");
			""");
			Derived("DerivedIndex", "Equality");
			if (filter.IsOrdered) {
				Derived("DerivedRangeIndex", "Range");
				// Fixed bounds: the key set registered for exactly those bounds if there is one, else the range index. A prepared
				// query is given both, because its bounds may change between executions.
				_b.AppendLine($$"""

				    /// <summary>The index With{{name}} uses for the bounds <paramref name="bounds"/> gives.</summary>
				{{Hidden}}    public DerivedRangeIndex<$Key, $Row, {{filter.Key}}> {{name}}DerivedRangeIndexFor<TBounds>(Func<RangeQueryBuilder<{{filter.Key}}>, TBounds> bounds)
				        where TBounds : struct, IRangeQueryBuilder<{{filter.Key}}>
				        => Cache.FindDerivedWindow("{{name}}", bounds) is { } window
				            ? new(window, Cache.HasDerivedIndex("{{name}}", DerivedIndexUse.Range) ? {{name}}DerivedRangeIndex : null)
				            : new(null, {{name}}DerivedRangeIndex);
				""");
			}
			if (filter.HasConstants)
				_b.AppendLine($$"""

				    /// <summary>The index Without{{name}} uses for <paramref name="value"/>.</summary>
				{{Hidden}}    public CacheKeySetIndex<$Key, $Row> {{name}}DerivedNotEqualIndexFor({{filter.Key}} value)
				        => Cache.GetDerivedNotEqual("{{name}}", value, "$Cache");
				""");
			if (filter is { IsOptional: true, IsList: false }) {
				Derived("DerivedHasValueIndex", "HasValue");
				Derived("DerivedNoValueIndex", "NoValue");
			}
		}
	}

	// ---- joins' caches --------------------------------------------------------------------------------------------------

	private IEnumerable<CacheReference> JoinedCaches() => _cache.Joins.Select(static j => j.Other).GroupBy(static o => o.FullName).Select(static g => g.First());

	private void WriteJoinedCaches() {
		foreach (var other in JoinedCaches())
			_b.AppendLine($"\n    /// <summary>The cache the joins with {other.Row.Name} read, set when a registry builds this one.</summary>\n    internal {other.FullName}? {other.FieldName};");
		foreach (var reverse in new[] { false, true }) {
			var links = _cache.ForeignKeys.Where(k => k.NeedsLink || reverse && k.NeedsReverseLink).ToList();
			if (links.Count == 0)
				continue;
			_b.AppendLine(reverse
				? "\n    /// <summary>Which foreign key a join from the other side went through: the row it starts from is the one the key names.</summary>\n    public static class ReverseLinks\n    {"
				: "\n    /// <summary>Which foreign key a join went through, for the ones the joined table's name does not tell apart. A row's type names them; there is nothing to create.</summary>\n    public static class Links\n    {");
			foreach (var key in links)
				_b.AppendLine($"        /// <summary>{key.Member.Name}.</summary>\n        public readonly struct {CacheSourceNames.Escape(key.LinkName)};");
			_b.AppendLine("    }");
		}
	}

	/// <summary>The end of Register. This cache is in the context by then, so caches that join each other in a circle find it there.</summary>
	private string Wiring() {
		var b = new StringBuilder();
		foreach (var other in JoinedCaches())
			b.Append($"        context.RegisterDependency<{other.FullName}>();\n");
		foreach (var other in JoinedCaches())
			b.Append($"        context.TryGetCache(out cache.{other.FieldName});\n");
		return b.ToString();
	}

	// ---- the query-string parser ----------------------------------------------------------------------------------------

	private void WriteQueryParser() {
		_b.AppendLine("""

		    private sealed class RowQueryParser($Cache cache) : IQueryParser<$Row>
		    {
		        private static readonly QueryableFieldInfo[] Fields =
		        [
		""");
		foreach (var member in _cache.Row.Members) {
			var type = CacheSourceNames.Unwrap(member.Type);
			var ordered = !CacheSourceNames.IsOptional(member.Type) && type.SpecialType != SpecialType.System_Boolean && (type.SpecialType == SpecialType.System_String || IsParsed(type));
			var indexed = _filters.Any(f => f.Name == member.Name && !f.IsDerived && !f.IsList);
			var held = member.Type.IsValueType ? CacheSourceNames.Full(member.Type) : CacheSourceNames.Full(type);
			var display = member.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
			_b.AppendLine($"            new(\"{member.Name}\", typeof({held}), \"{display}\", {(indexed ? "true" : "false")}, QueryOperations.Equals{(ordered ? " | QueryOperations.Range" : "")}),");
		}
		_b.AppendLine("        ];\n");
		_b.AppendLine(CacheSourceText.ParserRun);
		var used = new HashSet<string>(StringComparer.Ordinal);
		foreach (var member in _cache.Row.Members) {
			var type = CacheSourceNames.Unwrap(member.Type);
			var (helper, argument) = type.SpecialType == SpecialType.System_String ? (CacheSourceText.ParserText, "Text")
				: type.TypeKind == TypeKind.Enum ? (CacheSourceText.ParserArm, $"Arm<{CacheSourceNames.Full(type)}>")
				: IsParsed(type) ? (CacheSourceText.ParserCompare, $"Compare<{CacheSourceNames.Full(type)}>")
				: (null, "");
			if (helper is null)
				continue;
			used.Add(helper);
			_b.AppendLine($"            if (Named(param, \"{member.Name}\"))\n                return {argument}(param, static row => row.{member.Escaped});");
		}
		_b.AppendLine("""
		            return null;
		        }

		        private static bool Named(in QueryParam param, string name)
		            => param.Field.Equals(name, global::System.StringComparison.OrdinalIgnoreCase);
		""");
		foreach (var helper in new[] { CacheSourceText.ParserCompare, CacheSourceText.ParserText, CacheSourceText.ParserArm })
			if (used.Contains(helper))
				_b.AppendLine(helper);
		_b.AppendLine("    }");
	}

	// ---- filters --------------------------------------------------------------------------------------------------------

	private void WriteFilters() {
		// A member named Key that is not the key takes the name WithKey.
		var keys = new List<string>();
		if (!_cache.Row.Members.Any(m => m.Name == "Key" && m != _cache.Key))
			keys.Add("Key");
		if (_cache.Key.Name != "Key")
			keys.Add(_cache.Key.Name);

		void Own(FilterMethods to) {
			foreach (var key in keys)
				// A range index on the key takes WithId for its bounds as well; both overloads fit.
				to.Equality(key, "Cache.KeyIndex", _cache.Reference.KeyName, unique: true);
			foreach (var filter in _filters.Where(static f => !f.IsDerived))
				if (filter.IsOrdered)
					to.Range(filter, filter.Name + "Index", window: false);
				else
					to.Equality(filter.Name, filter.Lookup(filter.Name + "Index"), filter.Key, filter.IsUnique);
		}
		Class("QueryExtensions", "The filters of a $Cache query, over its key and its own indexes, and its joins.", prepared: false, Own, joins: true);
		Class("PreparedQueryExtensions", "The filters of a prepared $Cache query, over its key and its own indexes.", prepared: true, Own);
		if (!_filters.Any(static f => f.IsDerived))
			return;

		void Rest(FilterMethods to) {
			foreach (var filter in _filters.Where(static f => f.IsDerived)) {
				var name = filter.Name;
				to.Equality(name, filter.Lookup(name + "DerivedIndex"), filter.Key, filter.IsUnique);
				if (filter.IsOrdered)
					to.Range(filter, name + "DerivedRangeIndex", window: true);
				if (filter is { IsOptional: true, IsList: false }) {
					to.KeySet("With" + name, "", name + "DerivedHasValueIndex", $"Keeps the rows that have a {name}.");
					to.KeySet("Without" + name, "", name + "DerivedNoValueIndex", $"Keeps the rows that have no {name}.");
				}
				if (filter.HasConstants)
					to.KeySet("Without" + name, filter.Key + " value", name + "DerivedNotEqualIndexFor(value)", $"Keeps the rows whose {name} is not <paramref name=\"value\"/>, which must be a constant.");
			}
		}
		Class("DerivedQueryExtensions", "The filters of a $Cache query over the indexes the executable registers.", prepared: false, Rest);
		Class("DerivedPreparedQueryExtensions", "The filters of a prepared $Cache query over the indexes the executable registers.", prepared: true, Rest);
	}

	private void Class(string suffix, string doc, bool prepared, Action<FilterMethods> body, bool joins = false) {
		_b.AppendLine($"\n/// <summary>{doc}</summary>\n$Access static class $Cache{suffix}\n{{");
		_b.AppendLine(prepared ? CacheSourceText.PreparedHead : CacheSourceText.EagerHead);
		body(new FilterMethods(_b, prepared));
		_b.AppendLine("    }");
		if (joins)
			JoinEmitter.Emit(_b, _cache);
		_b.AppendLine(CacheSourceText.CacheOf);
		_b.AppendLine("}");
	}

	/// <summary>Writes the filters of one extension block: a <c>Query()</c>'s, or a <c>Prepare()</c>'s.</summary>
	private sealed class FilterMethods {
		private const string Eager = "CacheQueryBuilderCombined<TDiscriminator, TExecutor, $Key, $Row, TResolverChain, TResult>";

		// WithX([a, b]) could be a span, a list or a collection: it is the span.
		private const string AfterSpan = "        [OverloadResolutionPriority(-1)]\n";
		private const string LastResort = "        [OverloadResolutionPriority(-2)]\n";

		private readonly StringBuilder _b;
		private readonly bool _prepared;

		public FilterMethods(StringBuilder b, bool prepared) {
			_b = b;
			_prepared = prepared;
		}

		/// <summary>A prepared query with one more narrower.</summary>
		private static string Prepared(string narrower)
			=> $"CacheQueryBuilderCombined<TDiscriminator, PreparedNarrowers<$Key, $Row, TArgs, NarrowerLink<TChain, {narrower}, $Key, $Row, TArgs>>, $Key, $Row, TResolverChain, TResult>";

		private void Method(string doc, string attributes, string returns, string signature, string body)
			=> _b.AppendLine($"        /// <summary>{doc}</summary>\n{attributes}{Inlined}        public {returns} {signature}\n            => {body};\n");

		public void Equality(string name, string index, string key, bool unique) {
			var at = "CacheOf(in builder)." + index;
			var with = "With" + name;
			if (!_prepared) {
				void Any(string doc, string attributes, string parameter, string some, string argument)
					=> Method(doc, attributes, Eager, $"{with}({parameter})", $"{some} ? Unsafe.AsRef(in builder).UseIndex({at}, {argument}) : builder");
				Any($"Keeps the rows whose {name} is <paramref name=\"value\"/>; null keeps every row.", "", key + "? value", "value is { } some", "some");
				Any($"Keeps the rows whose {name} is one of <paramref name=\"values\"/>; none keeps every row.", "", $"ReadOnlySpan<{key}> values", "values.Length > 0", "values");
				Any($"Keeps the rows whose {name} is one of <paramref name=\"values\"/>; null or none keeps every row.", AfterSpan, $"List<{key}>? values", "values?.Count > 0", "global::System.Runtime.InteropServices.CollectionsMarshal.AsSpan(values)");
				Any($"Keeps the rows whose {name} is one of <paramref name=\"values\"/>, read once, now; null or none keeps every row.", LastResort, $"IReadOnlyCollection<{key}>? values", "values?.Count > 0", "values");
				return;
			}
			var (family, empty) = unique ? ("UniqueIndex", "keeps no row") : ("ListIndex", "keeps every row");
			string Narrowed(string kind) => Prepared($"{family}{kind}<$Key, $Row, {key}, TArgs>");
			var doc = $"Keeps the rows whose {name} is ";
			Method(doc + "<paramref name=\"value\"/>.", "", Narrowed("Eq"), $"{with}({key} value)", $"builder.UseIndex({at}, value)");
			Method(doc + "the value <paramref name=\"selector\"/> takes from the arguments of an execution.", "", Narrowed("EqArg"), $"{with}(Func<TArgs, {key}> selector)", $"builder.UseIndex({at}, selector)");
			Method(doc + "one of <paramref name=\"values\"/>; an empty set keeps no row.", "", Narrowed("In"), $"{with}(ReadOnlyMemory<{key}> values)", $"builder.UseIndex({at}, values)");
			Method(doc + "one of <paramref name=\"values\"/>; an empty array keeps no row.", "", Narrowed("In"), $"{with}({key}[] values)", $"builder.UseIndex({at}, values)");
			Method(doc + "one of the values <paramref name=\"selector\"/> takes from the arguments of an execution.", "", Narrowed("InArg"), $"{with}(Func<TArgs, ReadOnlyMemory<{key}>> selector)", $"builder.UseIndex({at}, selector)");
			Method(doc + $"one of <paramref name=\"values\"/>, copied now; an empty collection {empty}.", LastResort, Narrowed("In"), $"{with}(IReadOnlyCollection<{key}> values)", $"builder.UseIndex({at}, values)");
		}

		/// <summary>Bounds. A derived range with fixed bounds may have a key set of its own, a window, in place of the range index.</summary>
		public void Range(CacheFilter filter, string index, bool window) {
			var (key, with, at) = (filter.Key, "With" + filter.Name, "CacheOf(in builder)." + index);
			var limit = $"\n            where TBounds : struct, IRangeQueryBuilder<{key}>";
			var doc = $"Keeps the rows whose {filter.Name} is within ";
			const string fixedBounds = "<paramref name=\"bounds\"/>, <c>bounds =&gt; bounds.Gte(from).Lt(to)</c>.";
			if (!_prepared) {
				if (window)
					_b.AppendLine($$"""
					        /// <summary>{{doc}}{{fixedBounds}}</summary>
					{{Inlined}}        public {{Eager}} {{with}}<TBounds>(Func<RangeQueryBuilder<{{key}}>, TBounds> bounds){{limit}}
					        {
					            var index = {{at}}For(bounds);
					            return index.Window is { } window ? Unsafe.AsRef(in builder).UseIndex(window) : Unsafe.AsRef(in builder).UseIndex(index.Range!, bounds);
					        }

					""");
				else
					Method(doc + fixedBounds, "", Eager, $"{with}<TBounds>(Func<RangeQueryBuilder<{key}>, TBounds> bounds){limit}", $"Unsafe.AsRef(in builder).UseIndex({at}, bounds)");
				Method(doc + "the bounds <paramref name=\"bounds\"/> makes from <paramref name=\"args\"/>.", "", Eager,
					$"{with}<TBounds, TArgs>(Func<RangeQueryBuilder<{key}>, TArgs, TBounds> bounds, TArgs args){limit}", $"Unsafe.AsRef(in builder).UseIndex({at}, bounds, args)");
				return;
			}
			var (narrower, indexAt) = window ? ("DerivedRangeNarrower", at + "For(bounds)") : ("RangeNarrower", at);
			var optional = filter.IsText ? "RangeOptionalRefArgNarrower" : "RangeOptionalArgNarrower";
			const string either = "A null bound is open; two keep every row.";
			Method(doc + fixedBounds, "", Prepared($"{narrower}<$Key, $Row, {key}, TBounds, TArgs>"), $"{with}<TBounds>(Func<RangeQueryBuilder<{key}>, TBounds> bounds){limit}", $"builder.UseIndex({indexAt}, bounds)");
			Method(doc + "the bounds <paramref name=\"bounds\"/> makes from the arguments of an execution.", "", Prepared($"RangeArgNarrower<$Key, $Row, {key}, TBounds, TArgs>"),
				$"{with}<TBounds>(Func<RangeQueryBuilder<{key}>, TArgs, TBounds> bounds){limit}", $"builder.UseIndex({at}, bounds)");
			Method(doc + "two bounds taken from the arguments of an execution. " + either, "", Prepared($"{optional}<$Key, $Row, {key}, TArgs>"),
				$"{with}(Func<TArgs, {key}?> from, Func<TArgs, {key}?> to, bool fromInclusive = true, bool toInclusive = true)", $"builder.UseIndex({at}, from, to, fromInclusive, toInclusive)");
			Method(doc + "two bounds. " + either, "", Prepared($"RangeOptionalNarrower<$Key, $Row, {key}, TArgs>"),
				$"{with}({key}? from, {key}? to, bool fromInclusive = true, bool toInclusive = true)", $"builder.UseIndex({at}, from, to, fromInclusive, toInclusive)");
		}

		public void KeySet(string name, string parameter, string index, string doc)
			=> Method(doc, "", _prepared ? Prepared("KeySetNarrower<$Key, $Row, TArgs>") : Eager, $"{name}({parameter})",
				(_prepared ? "builder" : "Unsafe.AsRef(in builder)") + $".UseIndex(CacheOf(in builder).{index})");
	}

	// ---- Kafka registration ---------------------------------------------------------------------------------------------

	private void WriteRegistration() {
		const string types = "$Cache, $Key, $Row";
		const string returns = $"global::Prague.Kafka.KafkaCacheHandlerBuilder<{types}>";
		_b.AppendLine($$"""

		/// <summary>Registers $Cache with a cluster's Kafka consumer.</summary>
		$Access static class $CacheKafkaExtensions
		{
		    /// <summary>Feeds the cache from its topic, <see cref="$Cache.TopicNameTemplate"/>.</summary>
		    public static {{returns}} Add$Cache(this global::Prague.Kafka.KafkaCacheHandlersBuilder builder)
		        => builder.AddCache<{{types}}>();

		    /// <summary>Feeds the cache from <paramref name="topicName"/>.</summary>
		    public static {{returns}} Add$Cache(this global::Prague.Kafka.KafkaCacheHandlersBuilder builder, string topicName)
		        => builder.AddCache<{{types}}>(topicName);

		    /// <summary>Feeds the cache from the topic <paramref name="topicNameResolver"/> gives.</summary>
		    public static {{returns}} Add$Cache(this global::Prague.Kafka.KafkaCacheHandlersBuilder builder, Func<IServiceProvider, string> topicNameResolver)
		        => builder.AddCache<{{types}}>(topicNameResolver);

		    /// <summary>Registers the cache without a topic: the service fills it itself.</summary>
		    public static {{returns}} AddInternal$Cache(this global::Prague.Kafka.KafkaCacheHandlersBuilder builder)
		        => builder.AddInternalCache<{{types}}>();
		}
		""");
	}
}
