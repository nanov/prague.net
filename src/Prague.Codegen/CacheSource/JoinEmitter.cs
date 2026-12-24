namespace Prague.Codegen;

using System.Text;
using Microsoft.CodeAnalysis;

/// <summary>
///   The named joins of a cache. A join method is written twice for each kind of query, for a query without joins and for one
///   that has some, and each calls Core's first-join method of its kind (<c>PragueJoins</c>): the rest of the join runs the
///   same code as one written by hand.
/// </summary>
internal sealed class JoinEmitter {
	private const string Builder = "CacheQueryBuilderCombined<#D, #E, $Key, $Row, #C, #T>";
	private const string LiveRight = "CacheQueryBuilderCombined<$TS.NonExecutableQuery<$RCache>, PairedCacheQueryBuilderCoreCombined<$Left, $RKey, $RRow>, $RKey, $RRow, Resolvers<BaseResolver<$RKey, $RRow>>, $RRow>";
	private const string RecordRight = "CacheQueryBuilderCombined<$TS.PreparedConditionalBranch<$RCache>, PreparedNarrowers<$RKey, $RRow, TArgs, $N>, $RKey, $RRow, Resolvers<BaseResolver<$RKey, $RRow>>, $RRow>";
	private const string NestedSeed = "CacheQueryBuilderCombined<$TS.ExecutableQuery<$RCache>, CacheQueryBuilderCoreCombined<$RKey, $RRow>, $RKey, $RRow, Resolvers<BaseResolver<$RKey, $RRow>>, $RRow>";
	private const string NestedResult = "CacheQueryBuilderCombined<TInnerQuery, TInnerExecutor, $RKey, $RRow, TInnerChain, TInnerResult>";
	private const string NestedChain = "JoinManyNestedResolver<$Key, $Row, $RCache, $RKey, $RRow, TInnerQuery, TInnerExecutor, TInnerChain, TInnerResult>";
	private const string NestedLimits = """

	            where TInnerQuery : struct
	            where TInnerExecutor : struct, ICandidatesExecutor<$RKey, $RRow>
	            where TInnerChain : struct, IResolvers
	            where TInnerResult : struct, IJoinResult
	""";

	private readonly StringBuilder _b;
	private readonly SourceCache _cache;

	private JoinEmitter(StringBuilder b, SourceCache cache) {
		_b = b;
		_cache = cache;
	}

	public static void Emit(StringBuilder b, SourceCache cache) {
		if (cache.Joins.Count > 0)
			new JoinEmitter(b, cache).Write();
	}

	/// <summary>A kind of query a join can continue: an extension block of its own, because the receiver or its constraints differ.</summary>
	private sealed class Phase {
		public string Parameters = "", Query = "", Executor = "", Where = "", Cache = ".Cache";
	}

	private static readonly Phase s_any = new() {
		Parameters = "TDiscriminator, TExecutor, TResolverChain", Query = "TDiscriminator", Executor = "TExecutor",
		Where = """

		        where TDiscriminator : struct, $TS.IBaseJoinable, $TS.ICacheCarrier<$Cache>
		        where TExecutor : struct, ICandidatesExecutor<$Key, $Row>
		        where TResolverChain : struct, IResolvers
		"""
	};

	private static readonly Phase s_live = new() {
		Parameters = s_any.Parameters, Query = s_any.Query, Executor = s_any.Executor,
		Where = s_any.Where.Replace("$TS.IBaseJoinable,", "$TS.IBaseJoinable, $TS.ILiveQuery,")
	};

	private static readonly Phase s_sorted = new() {
		Parameters = "TInner, TExecutor, TResolverChain", Query = "$TS.SortedQuery<TInner>", Executor = "TExecutor",
		Where = s_any.Where.Replace("TDiscriminator", "TInner"), Cache = ".Inner.Cache"
	};

	private static readonly Phase s_prepared = new() {
		Parameters = "TArgs, TChain, TResolverChain", Query = "$TS.PreparedQueryDiscriminator<$Cache>", Executor = "PreparedNarrowers<$Key, $Row, TArgs, TChain>",
		Where = """

		        where TArgs : struct
		        where TChain : struct, INarrowerChain<$Key, $Row, TArgs>
		        where TResolverChain : struct, IResolvers
		"""
	};

	/// <summary>What a join adds to a query: the resolver that reads it, the type of its slot, and Core's method behind the name.</summary>
	private sealed class Slot {
		public string Prefix = "", Resolver = "", Result = "", Call = "";
	}

	/// <summary>The resolvers' type arguments as Core declares them; <c>$F</c> is the filter's type.</summary>
	private static List<Slot> SlotsOf(SourceJoin join) {
		const string head = "<$Key, $Row, $RCache, $RKey, ";
		const string one = "$RRow?", many = "QueryResults<$RRow>";
		static List<Slot> Pair(string resolver, string result, string call) => new() {
			new Slot { Prefix = "JoinWith", Resolver = resolver, Result = result, Call = call },
			new Slot { Prefix = "InnerJoinWith", Resolver = resolver, Result = result, Call = "Inner" + call }
		};
		static List<Slot> Counted(List<Slot> slots, string buckets, string call) {
			var resolver = $"JoinCountResolver{head}$RRow, {buckets}, $F>";
			slots.Add(new Slot { Prefix = "CountJoinWith", Resolver = resolver, Result = "JoinCount<$RRow>", Call = "CountJoin" + call });
			slots.Add(new Slot { Prefix = "InnerCountJoinWith", Resolver = resolver, Result = "JoinCount<$RRow>", Call = "InnerCountJoin" + call });
			return slots;
		}
		return (join.Key, join.IsReverse) switch {
			({ IsList: true }, true) => Counted(Pair($"JoinManyCollectionResolver{head}$RRow, $RRow, $F>", many, "JoinManyCollection"), "JoinManyCollectionBuckets<$Key, $RKey, $RRow>", "Collection"),
			({ IsList: true }, false) => Counted(Pair($"JoinManyCollectionResolver{head}$RRow, $Row, $F>", many, "JoinManyCollectionForward"), "JoinManyCollectionForwardBuckets<$Key, $RKey, $Row>", "CollectionForward"),
			({ IsWholeKey: true }, _) => Pair($"JoinOneResolver{head}$RRow, $F, IdentitySelector<$Key>>", one, "JoinOne"),
			({ IsUnique: true }, true) => Pair($"JoinOneRightUniqueIndexResolver{head}$Key, $RRow, $F, IdentitySelector<$Key>>", one, "JoinOne"),
			({ IsUnique: true }, false) => Pair($"JoinOneLeftUniqueIndexResolver{head}$RKey, $RRow, $F, IdentitySelector<$RKey>>", one, "JoinOne"),
			(_, true) => Counted(Pair($"JoinManyRightListIndexResolver{head}$Key, $RRow, $F, IdentitySelector<$Key>>", many, "JoinMany"), "JoinManyRightListBuckets<$Key, $RKey, $RRow, $Key, IdentitySelector<$Key>>", ""),
			_ => Pair($"JoinOneLeftSymResolver{head}$RKey, $RKey, $RRow, $F, IdentitySelector<$RKey>>", one, "JoinOne")
		};
	}

	private void Write() {
		foreach (var later in new[] { false, true }) {
			Block(s_any, later, (join, slot) => {
				Method(s_any, later, join, slot, "", "", "", $"NoFilter<{LiveRight}>", "", "");
				// The rows of a one-to-many join can be joined themselves.
				if (join is { IsReverse: true, Key: { IsList: false, IsUnique: false } } && !slot.Prefix.Contains("Count"))
					Method(s_any, later, join, new Slot { Prefix = slot.Prefix, Resolver = NestedChain, Result = "QueryResults<TInnerResult>", Call = slot.Call },
						"<TInnerQuery, TInnerExecutor, TInnerChain, TInnerResult>", $"Func<{NestedSeed}, {NestedResult}> nested", NestedLimits, "", ", nested",
						" Each row is joined as <paramref name=\"nested\"/> says.");
			});
			Block(s_live, later, (join, slot) => {
				Method(s_live, later, join, slot, "", $"Func<{LiveRight}, {LiveRight}> filter", "", $"JoinFilter<{LiveRight}>", ", filter",
					" Joins only rows <paramref name=\"filter\"/> keeps.");
				Method(s_live, later, join, slot, "<TArg>", $"Func<{LiveRight}, TArg, {LiveRight}> filter, TArg arg", "", $"JoinFilterWithArg<{LiveRight}, TArg>", ", filter, arg",
					" Joins only rows <paramref name=\"filter\"/> keeps, given <paramref name=\"arg\"/>.");
			});
			Block(s_prepared, later, (join, slot) => {
				var seed = RecordRight.Replace("$N", "EmptyNarrowers<$RKey, $RRow, TArgs>");
				Method(s_prepared, later, join, slot, "<TFilterChain>", $"Func<{seed}, {RecordRight.Replace("$N", "TFilterChain")}> filter",
					"\n            where TFilterChain : struct, INarrowerChain<$RKey, $RRow, TArgs>", $"JoinFilter<{LiveRight}>",
					$", PreparedJoinFilters.Record(cache.{join.Other.FieldName}!, filter).Apply",
					" Joins only rows <paramref name=\"filter\"/> keeps; it runs once, now, and can use the arguments of an execution.");
			});
			Block(s_sorted, later, (join, slot) => {
				if (!slot.Prefix.StartsWith("Inner", StringComparison.Ordinal)) // it would drop rows a sort has counted
					Method(s_sorted, later, join, slot, "", "", "", $"NoFilter<{LiveRight}>", "", " The query keeps its order.");
			});
		}
	}

	private static string Receiver(Phase phase, bool later)
		=> Builder.Replace("#D", phase.Query).Replace("#E", phase.Executor).Replace("#C", "TResolverChain").Replace("#T", later ? "TRow" : "$Row");

	private void Block(Phase phase, bool later, Action<SourceJoin, Slot> methods) {
		var start = _b.Length;
		_b.AppendLine($"\n    extension<{phase.Parameters}{(later ? ", TRow" : "")}>(\n        in {Receiver(phase, later)} builder){phase.Where}{(later ? "\n        where TRow : struct, IJoinResult" : "")}\n    {{");
		foreach (var join in _cache.Joins)
			foreach (var slot in SlotsOf(join))
				methods(join, slot);
		_b.AppendLine("    }");
		_b.Replace("$TS", "global::Prague.Core.TypeSystem", start, _b.Length - start);
	}

	private static string Summary(SourceJoin join, string prefix) {
		var (other, member) = (join.Other.Row.Name, join.Key.Member.Name);
		var inner = prefix.StartsWith("Inner", StringComparison.Ordinal) ? ", and drops rows without one" : prefix == "JoinWith" ? ", if any" : "";
		return (prefix.Contains("Count"), join.IsReverse) switch {
			(false, false) => $"Adds the {other} this row's {member} names{inner}.",
			(false, true) => $"Adds the {other} whose {member} names this row{inner}.",
			(true, false) => $"Adds how many {other} rows this row's {member} names{inner}.",
			(true, true) => $"Adds how many {other} rows have a {member} that names this row{inner}."
		};
	}

	/// <summary>The relation, read from the rows that hold the key whichever way the join goes.</summary>
	private static string Relation(SourceJoin join)
		=> (join.Key.IsList ? "ManyToMany" : join.Key.IsUnique ? "OneToOne" : "ManyToOne") + (join.IsReverse ? ", Reverse = true" : "");

	/// <summary>What Core's method takes: the joined cache and the index, in the order each family has them.</summary>
	private static string Arguments(SourceJoin join) {
		var right = $"cache.{join.Other.FieldName}!";
		var index = join.Key.Member.Name + "Index";
		return join.Key.IsWholeKey ? right // key to key, through the store itself
			: join.IsReverse ? $"{right}, {right}.{index}"
			: join.Key.IsList ? $"{right}, cache.{index}"
			: $"cache.{index}, {right}";
	}

	private void Method(Phase phase, bool later, SourceJoin join, Slot slot, string generics, string parameter, string where, string filter, string argument, string doc) {
		var row = (join.Link, later) switch {
			(null, false) => $"JoinResult<$Row, {slot.Result}>",
			(null, true) => $"Joined<TRow, {slot.Result}>",
			({ } link, false) => $"Joined<JoinRoot<$Row>, {slot.Result}, {link}>",
			({ } link, true) => $"Joined<TRow, {slot.Result}, {link}>"
		};
		var access = join.Other.Row.DeclaredAccessibility == Accessibility.Public ? "public" : "internal";
		var returns = Builder.Replace("#D", phase.Query).Replace("#E", phase.Executor)
			.Replace("#C", $"Resolvers<TResolverChain, {slot.Resolver.Replace("$F", filter)}>").Replace("#T", row);
		var call = $"{(later ? "builder.BeforeJoin()" : "Unsafe.AsRef(in builder)")}.{slot.Call}({Arguments(join)}{argument})"
			+ (join.Link, later) switch {
				(null, false) => "",
				(null, true) => ".AfterJoin(builder)",
				({ } link, false) => $".AfterFirstJoin(default({link}))",
				({ } link, true) => $".AfterJoin(builder, default({link}))"
			};
		// The attribute tells CacheGenerator.PragueCacheIndexes.cs which foreign key a call uses, and what its slot holds.
		var text = $$"""
		        /// <summary>{{Summary(join, slot.Prefix)}}{{doc}}</summary>
		        [PragueGeneratedJoin(typeof({{join.Key.Holder.Reference.FullName}}), "{{join.Key.Member.Name}}", PragueRelation.{{Relation(join)}})]
		        [MethodImpl(MethodImplOptions.AggressiveInlining)]
		        {{access}} {{returns}} {{slot.Prefix}}{{join.Name}}{{generics}}({{parameter}}){{where}}
		        {
		            var cache = {{Receiver(phase, later)}}.GetDiscriminator(ref Unsafe.AsRef(in builder)){{phase.Cache}};
		            return {{call}};
		        }

		""";
		// A many-to-one join looks the right rows up once per set of equal keys.
		var left = join is { IsReverse: false, Key: { IsList: false, IsUnique: false } } ? "LeftKeySetView<$Key>" : "$Key";
		_b.Append(text.Replace("$Left", left).Replace("$RCache", join.Other.FullName).Replace("$RKey", join.Other.KeyName).Replace("$RRow", join.Other.RowName));
	}
}
