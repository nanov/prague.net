namespace Prague.Core;

using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using TypeSystem;

/// <summary>
///   A prepared join's filter callback, recorded: the callback ran once, when the join was added, against the right
///   cache's prepared builder, and left a narrower chain — the right side is a nested prepared query. Each execution
///   replays that chain into the join's paired core with the execution's arguments, exactly as the main chain
///   replays into the main core. The join resolvers see a plain <c>Func&lt;TBuilder, TBuilder&gt;</c>; nothing
///   below the generated <c>JoinWith{T}</c> twins knows the difference.
///   <para>
///   The arguments come from <see cref="PreparedJoinArgs{TArgs}" />, which every joined prepared execution binds for
///   its duration. Outside one (the frozen planner's build probe) a chain that reads no argument replays with
///   <c>default</c> — its values are constants — and one that does throws, which the probe reads as "not fusable".
///   </para>
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class PreparedJoinFilter<TRightCache, TRightKey, TRightValue, TArgs, TFilterChain> : IPreparedJoinRelease, IPreparedFusable<TRightKey, TRightValue>
	where TRightKey : notnull, IEquatable<TRightKey>
	where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue>
	where TRightCache : IDataCache<TRightCache, TRightKey, TRightValue>
	where TFilterChain : struct, INarrowerChain<TRightKey, TRightValue, TArgs>
	where TArgs : struct {
	private readonly TFilterChain _chain;
	// The right cache, for compiling a fused argument filter at build.
	private readonly InMemoryDataCache<TRightKey, TRightValue> _cache;
	private readonly bool _readsArgs;
	private readonly bool _rentsPredicates;

	internal PreparedJoinFilter(InMemoryDataCache<TRightKey, TRightValue> cache, in TFilterChain chain) {
		_cache = cache;
		_chain = chain;
		var plan = new List<NarrowerDescriptor>();
		chain.Describe(plan);
		Scan(plan, ref _readsArgs, ref _rentsPredicates);
	}

	/// <summary>Replays the recorded chain into the join's paired core; the resolver calls it once per execution.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public CacheQueryBuilderCombined<NonExecutableQuery<TRightCache>, PairedCacheQueryBuilderCoreCombined<TLeft, TRightKey, TRightValue>, TRightKey, TRightValue,
			Resolvers<BaseResolver<TRightKey, TRightValue>>, TRightValue>
		Apply<TLeft>(CacheQueryBuilderCombined<NonExecutableQuery<TRightCache>, PairedCacheQueryBuilderCoreCombined<TLeft, TRightKey, TRightValue>, TRightKey,
			TRightValue, Resolvers<BaseResolver<TRightKey, TRightValue>>, TRightValue> builder)
		where TLeft : notnull {
		// The frozen planner's probe runs this at build, possibly inside another execution: never with its arguments.
		if (PreparedJoinProbe.Active || !PreparedJoinArgs<TArgs>.TryGet(out var args)) {
			if (_readsArgs)
				ThrowUnbound();
			args = default;
		} else if (_rentsPredicates) {
			// An argument Where rents a predicate box valid until the execution ends; the scope resets it then.
			PreparedJoinArgs<TArgs>.Defer(this, ArgPredicatePool<TRightValue, TArgs>.Mark());
		}
		_chain.Replay(ref builder._leftQuery, in args);
		return builder;
	}

	bool IPreparedJoinRelease.NeedsArgs => _readsArgs || _rentsPredicates;

	bool IPreparedFusable<TRightKey, TRightValue>.NeedsArgs => _readsArgs || _rentsPredicates;

	void IPreparedJoinRelease.Release(int mark) => ArgPredicatePool<TRightValue, TArgs>.Reset(mark);

	bool IPreparedFusable<TRightKey, TRightValue>.TryCompileFused(out FusedRightFilter<TRightKey, TRightValue>? filter) {
		var plan = new List<NarrowerDescriptor>();
		_chain.Describe(plan);
		var checks = FusedArgChecks<TRightKey, TRightValue, TArgs>.TryCreate(_cache, plan);
		filter = checks is null ? null : FusedRightFilter<TRightKey, TRightValue>.ForArgs(checks);
		return checks is not null;
	}

	private static void Scan(IReadOnlyList<NarrowerDescriptor> plan, ref bool readsArgs, ref bool rentsPredicates) {
		foreach (var narrower in plan) {
			readsArgs |= narrower.IsParameterized;
			rentsPredicates |= narrower.Kind == NarrowerKind.FilterArg;
			foreach (var branch in narrower.Children)
				Scan(branch, ref readsArgs, ref rentsPredicates);
		}
	}

	[DoesNotReturn]
	private static void ThrowUnbound()
		=> throw new InvalidOperationException("A prepared join filter that reads the query arguments ran outside a prepared execution.");
}

/// <summary>Records a prepared join's filter callback: runs it once on the right cache's empty prepared builder.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class PreparedJoinFilters {
	public static PreparedJoinFilter<TRightCache, TRightKey, TRightValue, TArgs, TFilterChain> Record<TRightCache, TRightKey, TRightValue, TArgs, TFilterChain>(
		TRightCache cache,
		Func<
			CacheQueryBuilderCombined<PreparedConditionalBranch<TRightCache>,
				PreparedNarrowers<TRightKey, TRightValue, TArgs, EmptyNarrowers<TRightKey, TRightValue, TArgs>>, TRightKey, TRightValue,
				Resolvers<BaseResolver<TRightKey, TRightValue>>, TRightValue>,
			CacheQueryBuilderCombined<PreparedConditionalBranch<TRightCache>,
				PreparedNarrowers<TRightKey, TRightValue, TArgs, TFilterChain>, TRightKey, TRightValue,
				Resolvers<BaseResolver<TRightKey, TRightValue>>, TRightValue>> filter)
		where TRightKey : notnull, IEquatable<TRightKey>
		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue>
		where TRightCache : IDataCache<TRightCache, TRightKey, TRightValue>
		where TFilterChain : struct, INarrowerChain<TRightKey, TRightValue, TArgs>
		where TArgs : struct {
		ArgumentNullException.ThrowIfNull(filter);
		var recorded = filter(PreparedBranchSeeds.Conditional<TRightCache, TRightKey, TRightValue, TArgs>(cache, cache.Cache));
		return new(cache.Cache, in recorded._leftQuery._chain);
	}
}

/// <summary>
///   A recorded prepared join filter the frozen planner can fuse although it reads the arguments: it compiles its
///   chain into checks bound per execution (<see cref="FusedArgChecks{TKey,TValue,TArgs}" />) instead of being probed.
/// </summary>
internal interface IPreparedFusable<TRightKey, TRightValue>
	where TRightKey : notnull, IEquatable<TRightKey>
	where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
	bool NeedsArgs { get; }

	bool TryCompileFused(out FusedRightFilter<TRightKey, TRightValue>? filter);
}

internal interface IPreparedJoinRelease {
	/// <summary>Does the recorded chain read the arguments? A constant one replays with <c>default</c> and binds nothing.</summary>
	bool NeedsArgs { get; }

	void Release(int mark);
}

/// <summary>Set while the frozen planner probes a join filter at build: a recorded filter then runs with no arguments.</summary>
internal static class PreparedJoinProbe {
	[ThreadStatic] private static int _depth;

	internal static bool Active => _depth != 0;

	internal static void Enter() => _depth++;

	internal static void Exit() => _depth--;
}

/// <summary>
///   Decided at build: does a resolver chain hold a recorded (prepared) join filter that reads the arguments, or a
///   fused filter bound through the pipeline (whose pooled frame the scope hands back)? Only then does an execution
///   bind a scope for the joins; a plan without one pays nothing.
/// </summary>
internal static class PreparedJoinPlan {
	/// <param name="resolvers">The chain the executor runs: compiled for the pipeline, as recorded for a replay.</param>
	/// <param name="fusedMask">
	///   The positions the pipeline fuses; a pipeline-bound filter elsewhere is replayed, and needs no scope unless it
	///   reads the arguments. Every position for an executor that fuses nothing it compiled.
	/// </param>
	internal static bool BindsArgs<TResolverChain>(in TResolverChain resolvers, int fusedMask = -1) where TResolverChain : struct, IResolvers {
		var scan = new Scan { FusedMask = fusedMask };
		var copy = resolvers;
		copy.Execute(ref scan);
		return scan.Found;
	}

	private struct Scan : IResolverExecutor {
		public bool Found;
		public int FusedMask;

		public void Process<TResolver>(int position, ref TResolver resolver) where TResolver : struct, IJoinResolver
			=> Found |= resolver.FilterTarget is IPreparedJoinRelease { NeedsArgs: true } || ((FusedMask >> position & 1) != 0 && resolver.HoldsFusedFrame);
	}
}

/// <summary>
///   The arguments of the prepared execution running on this thread, for its recorded join filters. A joined
///   execution <see cref="Enter" />s a scope and <see cref="Exit" />s it in its <c>finally</c>; scopes nest (a
///   predicate that executes another prepared query on the same thread), each restoring the one it replaced. Thread
///   static, like <see cref="ArgPredicatePool{TValue,TArgs}" />: concurrent executions of one query bind their own.
/// </summary>
internal static class PreparedJoinArgs<TArgs>
	where TArgs : struct {
	[ThreadStatic] private static TArgs _args;
	[ThreadStatic] private static bool _bound;
	[ThreadStatic] private static IPreparedJoinRelease?[]? _pending;
	[ThreadStatic] private static int[]? _marks;
	[ThreadStatic] private static int _pendingCount;

	internal readonly struct Scope {
		internal readonly TArgs Previous;
		internal readonly bool WasBound;
		internal readonly int Pending;

		internal Scope(in TArgs previous, bool wasBound, int pending) {
			Previous = previous;
			WasBound = wasBound;
			Pending = pending;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static Scope Enter(in TArgs args) {
		var scope = new Scope(in _args, _bound, _pendingCount);
		_args = args;
		_bound = true;
		return scope;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static void Exit(in Scope scope) {
		if (_pendingCount != scope.Pending)
			ReleasePending(scope.Pending);
		_args = scope.Previous;
		_bound = scope.WasBound;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static bool TryGet(out TArgs args) {
		args = _args;
		return _bound;
	}

	internal static void Defer(IPreparedJoinRelease release, int mark) {
		var count = _pendingCount;
		if (_pending is null || count == _pending.Length) {
			Array.Resize(ref _pending, Math.Max(4, count * 2));
			Array.Resize(ref _marks, _pending.Length);
		}
		_pending[count] = release;
		_marks![count] = mark;
		_pendingCount = count + 1;
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void ReleasePending(int until) {
		var pending = _pending!;
		var marks = _marks!;
		for (var i = _pendingCount - 1; i >= until; i--) {
			pending[i]!.Release(marks[i]);
			pending[i] = null;
		}
		_pendingCount = until;
	}
}
