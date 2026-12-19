namespace Prague.Core;

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Prague.Core.Collections;
using TypeSystem;
using Utils;

// ── Filter strategy interface and structs ────────────────────────────────────

/// <summary>
/// Zero-virtual-dispatch filter strategy for <see cref="JoinOneResolver{TLeftKey,TLeftValue,TRightCache,TRightKey,TRightValue,TFilter,TSelector}"/>.
/// The JIT devirtualizes <see cref="Apply"/> per closed generic — no virtual dispatch overhead.
/// </summary>
public interface IJoinFilter<TBuilder> {
	/// <summary>
	/// <c>true</c> for the identity filter only: a resolver carrying it can answer a join with one point
	/// read per left (the frozen pipeline's fused <c>JoinOne</c>, design §7.1) instead of a paired walk.
	/// JIT-folded per closed generic; a filter callback is a builder lambda over the paired core and
	/// cannot be turned into a point probe.
	/// </summary>
	static virtual bool IsNoOp => false;

	TBuilder Apply(TBuilder q);

	/// <summary>The filter delegate's target, for the build-time check; null for the identity filter.</summary>
	object? Target => null;
}

/// <summary>
/// Identity filter — no narrowing applied. <see cref="Apply"/> returns its argument unchanged;
/// the JIT elides the call entirely in release builds.
/// </summary>
public readonly struct NoFilter<TBuilder> : IJoinFilter<TBuilder> {
	public static bool IsNoOp => true;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public TBuilder Apply(TBuilder q) => q;

	public object? Target => null;
}

/// <summary>
/// Filter strategy that wraps a <see cref="Func{TBuilder,TBuilder}"/> and applies it at execute time.
/// </summary>
public readonly struct JoinFilter<TBuilder> : IJoinFilter<TBuilder> {
	private readonly Func<TBuilder, TBuilder> _filter;

	public JoinFilter(Func<TBuilder, TBuilder> filter) => _filter = filter;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public TBuilder Apply(TBuilder q) => _filter(q);

	public object? Target => _filter?.Target;
}

/// <summary>
/// Filter strategy that holds a <typeparamref name="TArg"/> user-state value alongside the filter
/// delegate. Pass a <c>static</c> lambda to guarantee zero closure allocation:
/// <code>.JoinOne(_bCache, arg, static (q, a) => q.WithStatus(a))</code>
/// </summary>
public readonly struct JoinFilterWithArg<TBuilder, TArg> : IJoinFilter<TBuilder> {
	private readonly Func<TBuilder, TArg, TBuilder> _filter;
	private readonly TArg _arg;

	public JoinFilterWithArg(Func<TBuilder, TArg, TBuilder> filter, TArg arg) {
		_filter = filter;
		_arg = arg;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public TBuilder Apply(TBuilder q) => _filter(q, _arg);

	public object? Target => _filter?.Target;
}

// ── Key-selector strategy interface and structs ──────────────────────────────

/// <summary>
/// Zero-virtual-dispatch key-selector strategy. Each <c>JoinOne</c> resolver carries a
/// <c>TSelector : struct, IKeySelector&lt;TIn, TOut&gt;</c> generic parameter that determines
/// how the "left side" key is transformed into the "right side" key (or intermediate index
/// key) for the join. The static-abstract <see cref="IsIdentity"/> flag lets the JIT fold
/// away the selector call in the identity case — old non-selector overloads pay zero cost.
/// </summary>
public interface IKeySelector<TIn, TOut> {
	/// <summary>
	/// <c>true</c> if this selector is the identity function (input == output, no transformation).
	/// JIT-specialized per closed generic — the resolver branches on this and the dead path is folded.
	/// </summary>
	static abstract bool IsIdentity { get; }

	/// <summary>Apply the selector to an input key.</summary>
	TOut Select(TIn input);
}

/// <summary>
/// Identity selector — <see cref="Select"/> returns its input unchanged.
/// Only legal when <typeparamref name="T"/> is both input AND output; the extension call site
/// enforces the type-equality. Used as the default selector for all <c>JoinOne</c> overloads
/// that don't take an explicit selector. The JIT elides <see cref="Select"/> entirely.
/// </summary>
public readonly struct IdentitySelector<T> : IKeySelector<T, T> {
	public static bool IsIdentity => true;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public T Select(T input) => input;
}

/// <summary>
/// Selector strategy that wraps a <see cref="Func{TIn, TOut}"/> and applies it per key.
/// </summary>
public readonly struct KeySelector<TIn, TOut> : IKeySelector<TIn, TOut> {
	private readonly Func<TIn, TOut> _selector;

	public KeySelector(Func<TIn, TOut> selector) => _selector = selector;

	public static bool IsIdentity => false;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public TOut Select(TIn input) => _selector(input);
}

/// <summary>
/// Selector strategy that holds a <typeparamref name="TArg"/> user-state value alongside the
/// selector delegate. Pass a <c>static</c> lambda to guarantee zero closure allocation:
/// <code>.JoinOne(static (lk, a) => lk + a, offset, rightCache)</code>
/// </summary>
public readonly struct KeySelectorWithArg<TIn, TArg, TOut> : IKeySelector<TIn, TOut> {
	private readonly Func<TIn, TArg, TOut> _selector;
	private readonly TArg _arg;

	public KeySelectorWithArg(Func<TIn, TArg, TOut> selector, TArg arg) {
		_selector = selector;
		_arg = arg;
	}

	public static bool IsIdentity => false;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public TOut Select(TIn input) => _selector(input, _arg);
}

// ── Unified resolver ─────────────────────────────────────────────────────────

/// <summary>
/// Resolver for PK-to-PK outer-joins: left.PK == right.PK, with an optional lazily-applied
/// filter strategy struct on the right cache. The cache wrapper is stored directly; the filter
/// is called at execute time, after the left-keys restriction has been applied.
/// <para>
/// Three strategy structs are available for <typeparamref name="TFilter"/>:
/// <list type="bullet">
///   <item><see cref="NoFilter{TBuilder}"/> — identity, no narrowing.</item>
///   <item><see cref="JoinFilter{TBuilder}"/> — wraps <c>Func&lt;TBuilder, TBuilder&gt;</c>.</item>
///   <item><see cref="JoinFilterWithArg{TBuilder, TArg}"/> — wraps func + arg (zero-alloc with static lambdas).</item>
/// </list>
/// Each strategy is a <c>struct</c> constrained to <see cref="IJoinFilter{TBuilder}"/>;
/// the JIT devirtualizes <see cref="IJoinFilter{TBuilder}.Apply"/> per closed generic.
/// </para>
/// Indexed-inner semantics are Phase 2 and throw <see cref="NotSupportedException"/> if reached.
/// </summary>
public struct JoinOneResolver<TLeftKey, TLeftValue, TRightCache, TRightKey, TRightValue, TFilter, TSelector>
	: IJoinResolver<TLeftKey, TLeftValue, TRightValue>
	where TLeftKey : notnull, IEquatable<TLeftKey>
	where TRightKey : notnull, IEquatable<TRightKey>
	where TLeftValue : ICacheEquatable<TLeftValue>, ICacheClonable<TLeftValue>
	where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue>
	where TRightCache : IDataCache<TRightCache, TRightKey, TRightValue>
	where TFilter : struct, IJoinFilter<
		CacheQueryBuilderCombined<NonExecutableQuery<TRightCache>, PairedCacheQueryBuilderCoreCombined<TLeftKey, TRightKey, TRightValue>, TRightKey, TRightValue, Resolvers<BaseResolver<TRightKey, TRightValue>>, TRightValue>>
	where TSelector : struct, IKeySelector<TLeftKey, TRightKey> {

	// ── Fields ───────────────────────────────────────────────────────────────

	internal readonly TRightCache Cache;
	// The right store, read once here: the fused per-left lookup runs per row and must not pay the
	// Cache.Cache interface call (TRightCache is a reference type parameter — shared code) each time.
	private readonly InMemoryDataCache<TRightKey, TRightValue> _rightStore;
	internal TFilter Filter;

	object? IJoinResolver.FilterTarget => Filter.Target;
	internal TSelector Selector;
	private readonly bool _isInner;
	private ValueDictionary<TLeftKey, TRightValue, DefaultKeyComparer<TLeftKey>> _narrowedValues;

	internal JoinOneResolver(TRightCache cache, TFilter filter, TSelector selector, bool isInner = false) {
		Cache = cache;
		_rightStore = cache.Cache;
		Filter = filter;
		Selector = selector;
		_isInner = isInner;
	}

	// ── Static / property values ─────────────────────────────────────────────

	public static bool IsSorter { get; } = false;
	public bool Inner => _isInner;

	// ── Fused per-left lookup (frozen pipeline, design §7.1) ─────────────────

	static bool IJoinResolver.SupportsFusedLookup => true;

	// A filter callback fuses when the build probe turned it into a per-right check (FusedJoinFilterProbe):
	// a pure value predicate is the paired read's own filter, applied to the right the lookup just fetched.
	bool IJoinResolver.CanFuse => TFilter.IsNoOp || _fusedFilterOk;

	// ── Fused filter: the callback compiled to a per-right check at build (design §7.1) ─────

	// Set once by CompileFusedFilter (frozen build only, never an execution). _fusedFilterOk says the callback
	// fuses: it composed only Wheres, now one predicate per right (null when it narrowed nothing).
	private Predicate<TRightValue>? _fusedPredicate;
	private bool _fusedFilterOk;
	// A recorded prepared Where-only callback that reads the arguments: _fusedPredicate is bound from it per
	// execution, on the executor's own copy of the chain (BindFusedArgs), never on the shared one.
	private FusedArgChecks<TRightKey, TRightValue>? _fusedArgs;

	void IJoinResolver.BindFusedArgs() {
		if (_fusedArgs is not null)
			_fusedPredicate = _fusedArgs.BindPredicate();
	}

	void IJoinResolver.CompileFusedFilter() {
		if (TFilter.IsNoOp || _fusedFilterOk)
			return;
		var compiled = FusedJoinFilterProbe.TryCompile<TLeftKey, TRightCache, TRightKey, TRightValue, TFilter>(Cache, Filter, out var filter);
		(_fusedPredicate, filter) = FusedRightFilter<TRightKey, TRightValue>.Split(filter);
		if (compiled && filter is { CheckCount: 0, Args: { } args }) {
			_fusedArgs = args;
			filter = null;
		}
		// A callback that narrows by an index keeps its paired read, measured ahead of a per-right test of the
		// index: an outer join runs the intersection after the pass, over the rows the pass formed, whether the
		// rights pass or not; an inner one replays, whose narrowing drops the lefts before the walk reads them
		// where the fill would read every one first. (A JoinMany or count join fuses the test: ahead there.)
		_fusedFilterOk = compiled && filter is null;
	}

	/// <summary>The right key, the store read, then the fused predicate; it folds away to the bare read for an unfiltered join.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool LookupRight(TLeftKey leftKey, [MaybeNullWhen(false)] out TRightValue right) {
		if (!RightKeyOf(leftKey, out var rightKey)) {
			right = default;
			return false;
		}

		if (!_rightStore.TryGet(rightKey, out right))
			return false;
		// TFilter.IsNoOp is JIT-folded: an unfiltered join keeps the bare read with no test per row.
		if (TFilter.IsNoOp || _fusedPredicate is null || _fusedPredicate(right))
			return true;
		right = default;
		return false;
	}

	// PK to PK: the selector (elided for the identity) gives the right key — the paired core's own read without its store read.
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool RightKeyOf(TLeftKey leftKey, out TRightKey rightKey) {
		rightKey = TSelector.IsIdentity ? Unsafe.As<TLeftKey, TRightKey>(ref leftKey) : Selector.Select(leftKey);
		return true;
	}

	bool IJoinResolver.UnsafeFillFusedRows<TAccessor>(ref TAccessor accessor, bool cloneOnAdd, bool shouldPool, ref QueryResultsDisposer disposer, ref int sizeHint) {
		// A struct right has no null slot to prune an inner join's misses by (JIT constant): prune them by key.
		if (typeof(TRightValue).IsValueType && _isInner)
			return FillRowsPruningMisses(ref accessor, cloneOnAdd);
		var misses = FillRows(ref accessor, cloneOnAdd);
		if (!_isInner || misses == 0)
			return false;
		accessor.PruneNullSlots<TRightValue>();
		return true;
	}

	/// <summary>
	/// The inner fused fill for a struct right value: <see cref="FillRows{TAccessor}"/> recording the lefts it
	/// missed, then dropping their rows by key — a default struct slot is not null, so
	/// <c>PruneNullSlots</c> would keep them.
	/// </summary>
	/// <returns>True when rows were dropped.</returns>
	private bool FillRowsPruningMisses<TAccessor>(ref TAccessor accessor, bool cloneOnAdd)
		where TAccessor : struct, IUnsafeValueAccessor, allows ref struct {
		var keys = accessor.GetKeys<TLeftKey>();
		var missed = default(ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>>);
		try {
			for (var i = 0; i < keys.Length; i++) {
				ref var slot = ref accessor.GetSlotAt<TRightValue>(i);
				if (LookupRight(keys[i], out var right)) {
					slot = cloneOnAdd ? right.Clone() : right;
					continue;
				}

				slot = default!;
				if (!missed.IsInitlized)
					missed = new ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>>(keys.Length);
				missed.Add(keys[i]);
			}

			if (!missed.IsInitlized)
				return false;
			accessor.PruneRows<TLeftKey, DropRowsInSet<TLeftKey>>(new DropRowsInSet<TLeftKey>(missed));
			return true;
		} finally {
			if (missed.IsInitlized)
				missed.Dispose();
		}
	}

	/// <summary>
	/// One right lookup per row the accessor holds, written straight into this resolver's slot; a left without
	/// a right gets the slot's default. The frozen fused fill and the eager outer walk of an unfiltered join
	/// share it. Each left is answered on its own, so lefts sharing a right all get it.
	/// </summary>
	/// <returns>The number of rows that got no right.</returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private int FillRows<TAccessor>(ref TAccessor accessor, bool cloneOnAdd)
		where TAccessor : struct, IUnsafeValueAccessor, allows ref struct {
		var keys = accessor.GetKeys<TLeftKey>();
		var misses = 0;
		for (var i = 0; i < keys.Length; i++) {
			ref var slot = ref accessor.GetSlotAt<TRightValue>(i);
			if (LookupRight(keys[i], out var right)) {
				slot = cloneOnAdd ? right.Clone() : right;
			} else {
				slot = default!;
				misses++;
			}
		}

		return misses;
	}

	int IJoinResolver.UnsafeNarrowFused<TKey, TValue>(Span<TKey> keys, Span<TValue> values) {
		var n = 0;
		for (var i = 0; i < keys.Length; i++) {
			if (!LookupRight(Unsafe.As<TKey, TLeftKey>(ref keys[i]), out _))
				continue;
			keys[n] = keys[i];
			if (values.Length != 0)
				values[n] = values[i];
			n++;
		}

		return n;
	}

	// ── Clone / CloneValue ───────────────────────────────────────────────────

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static void Clone<TFullResult>(int index, ref TFullResult value) where TFullResult : struct, IJoinResult {
		ref var item = ref value.TUnsafeGetValAt<TRightValue>(index);
		// An outer join leaves a left without a right at its default: nothing to clone there.
		if (item is not null)
			item = item.Clone();
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static void CloneValue(ref TRightValue value) => Cloner<TRightValue>.Clone(ref value);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Clone(ref TRightValue value) => CloneValue(ref value);

	// ── Container bridges ─────────────────────────────────────────────────────

	private ref struct UnsafeResolverContainer<TAccessor> : IJoinedResultContainer<TLeftKey, TRightValue>
		where TAccessor : struct, IUnsafeValueAccessor, allows ref struct {
		private readonly bool _cloneOnAdd;
		private TAccessor _accessor;
		public int TotalCount => 1;

		public UnsafeResolverContainer(TAccessor accessor, bool cloneOnAdd) {
			_accessor = accessor;
			_cloneOnAdd = cloneOnAdd;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public int Add(TLeftKey foreignKey, TRightValue result) {
			// GetValueRefOrAddDefault: outer path always finds an existing slot (slot was created by
			// the outer base execute via rc.Add); inner path creates the slot here (outer base execute
			// runs AFTER the inner resolver and fills in the Left side for the survivor set).
			ref var valueRef = ref _accessor.GetValueRefOrAddDefault<TLeftKey, TRightValue>(foreignKey, out _);
			valueRef = _cloneOnAdd ? result.Clone() : result;
			return 0;
		}
	}

	// ── Core execution loop ──────────────────────────────────────────────────

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void ExecuteReverse<TContainer>(ref TContainer container, ReadOnlySpan<TLeftKey> leftKeys, ref JoinOneSharedRights<TLeftKey> shared)
		where TContainer : struct, IJoinedResultContainer<TLeftKey, TRightValue>, allows ref struct {

		if (leftKeys.IsEmpty)
			return;

		// ── Build paired candidates: (leftKey, rightKey = Selector.Select(leftKey)) ─
		// Identity path: TLeftKey == TRightKey enforced by call-site signature; the cast is
		// zero-cost, and `IsIdentity` is JIT-folded so the selector-call branch disappears.
		// Selector path: per-key delegate invocation.
		var pairs = new ValueSet<JoinedKeyPair<TLeftKey, TRightKey>, DefaultKeyComparer<JoinedKeyPair<TLeftKey, TRightKey>>>(leftKeys.Length);
		var handedOff = false;
		try {
			if (TSelector.IsIdentity) {
				foreach (var lk in leftKeys) {
					ref var leftKeyRef = ref Unsafe.AsRef(in lk);
					var rightKey = Unsafe.As<TLeftKey, TRightKey>(ref leftKeyRef);
					pairs.Add(new JoinedKeyPair<TLeftKey, TRightKey>(lk, rightKey));
				}
			}
			else {
				// A selector may fold several lefts onto one right key: the set keeps one pair per right,
				// the others are recorded against it.
				foreach (var lk in leftKeys)
					shared.Add(ref pairs, lk, Selector.Select(lk));
			}

			if (!pairs.IsInitlized || pairs.Count == 0)
				return;

			// ── Wrap in paired core + combined builder ──────────────────────────────
			var dataCache = Cache.Cache;
			var pairedCore = new PairedCacheQueryBuilderCoreCombined<TLeftKey, TRightKey, TRightValue>(dataCache, pairs);
			var builder = new CacheQueryBuilderCombined<
				NonExecutableQuery<TRightCache>,
				PairedCacheQueryBuilderCoreCombined<TLeftKey, TRightKey, TRightValue>,
				TRightKey, TRightValue,
				Resolvers<BaseResolver<TRightKey, TRightValue>>,
				TRightValue>(
				new NonExecutableQuery<TRightCache>(Cache),
				pairedCore,
				new Resolvers<BaseResolver<TRightKey, TRightValue>>(new BaseResolver<TRightKey, TRightValue>()),
				0);

			// ── Apply filter (executor-agnostic) and execute paired ────────────────
			builder = Filter.Apply(builder);
			handedOff = true;
			// Lefts share a right: each surviving right goes to every left chained to its pair. Only a selector can
			// fold two lefts onto one right, so the identity instantiation folds the delivery away (JIT constant).
			if (!TSelector.IsIdentity && shared.Any) {
				var delivery = shared.Deliver<TRightValue, TContainer>(container);
				Unsafe.AsRef(in builder._leftQuery).ExecutePairedJoined(ref delivery);
			} else {
				Unsafe.AsRef(in builder._leftQuery).ExecutePaired(ref container);
			}
		}
		finally {
			if (!handedOff && pairs.IsInitlized)
				pairs.Dispose();
		}
	}

	void IJoinResolver.UnsafeExecuteWithAccessor<TAccessor>(
		ref TAccessor accessor, bool cloneOnAdd, bool shouldPool, ref QueryResultsDisposer disposer) {
		// Unfiltered outer join: nothing narrows the right side, so the rows are filled one lookup each, as
		// the frozen fused fill does. The pair set below is keyed by the right key alone and keeps one left
		// per right, so when several lefts reach one right (a non-injective selector, a repeated value in
		// a unique left index) only the first of them got it.
		// TFilter.IsNoOp is JIT-folded: a filtered join compiles to the paired read alone.
		if (TFilter.IsNoOp && !_isInner) {
			FillRows(ref accessor, cloneOnAdd);
			return;
		}

		var shared = new JoinOneSharedRights<TLeftKey>();
		try {
			var container = new UnsafeResolverContainer<TAccessor>(accessor, cloneOnAdd);
			ExecuteReverse(ref container, accessor.GetKeys<TLeftKey>(), ref shared);
		} finally {
			shared.Dispose();
		}
	}

	void IJoinResolver.UnsafeFillNarrowedInner<TAccessor>(
		ref TAccessor accessor, bool cloneOnAdd, bool shouldPool, ref QueryResultsDisposer disposer) {
		var container = new UnsafeResolverContainer<TAccessor>(accessor, cloneOnAdd);
		// Use the actual value that passed the filter, just as the classic single-pass plan does.
		// Re-reading the cache here could attach a replacement that never passed the predicate.
		foreach (var key in accessor.GetKeys<TLeftKey>()) {
			if (_narrowedValues.IsInitialized && _narrowedValues.TryGetValue(key, out var value))
				container.Add(key, value);
		}
	}

	void IJoinResolver.ReleaseNarrowedInner() {
		if (_narrowedValues.IsInitialized)
			_narrowedValues.Dispose(withValues: true);
		_narrowedValues = default;
	}

	// ── IndexedInner: single-pass right-attach + narrow ──────────────────────

	/// <summary>
	/// Ensures the outer-query's left candidate set is initialized before the chain's
	/// <c>Init(candidates.Count)</c> sizes <c>_results</c>. Calling <c>GetCandidates</c>
	/// triggers the executor's auto-populate-from-leftCache when no prior <c>UseIndex</c>
	/// narrowed the set; subsequent narrowing happens in <see cref="IJoinResolver.UnsafeExecuteIndexedInner{TAccessor, TExecutor}"/>
	/// once we know which lefts actually have a right match.
	/// </summary>
	void IJoinResolver.PrepareIndexedInner<TExecutor>(
		ref TExecutor leftQuery,
		bool cloneOnAdd,
		bool shouldPool,
		ref QueryResultsDisposer disposer) {
		_ = leftQuery.GetCandidates<TLeftKey>();
	}

	/// <summary>
	/// Inner-join attach path. <c>_results</c> is empty on entry (the outer base execute
	/// hasn't run yet). For each candidate, builds a <c>JoinedKeyPair</c>, runs the paired
	/// core which looks up <c>rightCache</c> and calls <c>container.Add</c> only on matches.
	/// Container's <c>Add</c> uses <c>GetValueRefOrAddDefault</c> to create the slot in
	/// <c>_results</c> with the right value written; the <c>Left</c> slot stays default until
	/// the outer base execute fills it after this method returns. Finally we narrow
	/// <c>leftQuery.Candidates</c> to the keys that produced a match — so the outer base
	/// execute only walks the survivor set.
	/// </summary>
	void IJoinResolver.UnsafeExecuteIndexedInner<TAccessor, TExecutor>(
		ref TAccessor accessor,
		ref TExecutor leftQuery,
		bool cloneOnAdd,
		bool isFirst,
		ref QueryResultsDisposer disposer) {
		ref var candidates = ref leftQuery.GetCandidates<TLeftKey>();
		if (!candidates.IsInitlized || candidates.Count == 0)
			return;

		// ── 1. Seed paired set ──
		// Identity: reinterpret candidates as ValueSet<TRightKey, DefaultKeyComparer<TRightKey>> + pairs as
		// ValueSet<JoinedKeyPair<TRightKey,TRightKey>, DefaultKeyComparer<JoinedKeyPair<TRightKey,TRightKey>>> via Unsafe.As (TLeftKey == TRightKey
		// enforced by call-site signature). Single bulk call walks the cache's hash table
		// once per candidate, emitting pairs only for matches; the identity is injective, so no left
		// shares a right. Selector: SeedSelectedPairs, which records the lefts sharing a right.
		var pairs = new ValueSet<JoinedKeyPair<TLeftKey, TRightKey>, DefaultKeyComparer<JoinedKeyPair<TLeftKey, TRightKey>>>(candidates.Count);
		var shared = new JoinOneSharedRights<TLeftKey>();
		var handedOff = false;
		try {
			var keyIndex = Cache.Cache.KeyIndex;
			if (TSelector.IsIdentity) {
				ref var candidatesAsRight = ref Unsafe.As<ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>>, ValueSet<TRightKey, DefaultKeyComparer<TRightKey>>>(ref candidates);
				ref var pairsAsRight = ref Unsafe.As<
					ValueSet<JoinedKeyPair<TLeftKey, TRightKey>, DefaultKeyComparer<JoinedKeyPair<TLeftKey, TRightKey>>>,
					ValueSet<JoinedKeyPair<TRightKey, TRightKey>, DefaultKeyComparer<JoinedKeyPair<TRightKey, TRightKey>>>>(ref pairs);
				keyIndex.IntersectValues(ref candidatesAsRight, ref pairsAsRight, add: true);
			}
			else {
				SeedSelectedPairs(ref candidates, keyIndex, ref pairs, ref shared);
			}

			if (!pairs.IsInitlized || pairs.Count == 0) {
				// Empty intersect: no left has a right match. The same post-walk as a non-empty one with no
				// hits: drop the rows an earlier chained inner resolver created (their slot here stays null —
				// left in place they would be rows without a left) and narrow the candidates to nothing.
				JoinOneSharedRows.RetainNoRows<TAccessor, TLeftKey, TRightValue>(ref accessor, ref candidates);
				return;
			}

			// ── 2. Wrap pairs in paired core + combined builder ───────────────────
			var dataCache = Cache.Cache;
			var pairedCore = new PairedCacheQueryBuilderCoreCombined<TLeftKey, TRightKey, TRightValue>(dataCache, pairs);
			var builder = new CacheQueryBuilderCombined<
				NonExecutableQuery<TRightCache>,
				PairedCacheQueryBuilderCoreCombined<TLeftKey, TRightKey, TRightValue>,
				TRightKey, TRightValue,
				Resolvers<BaseResolver<TRightKey, TRightValue>>,
				TRightValue>(
				new NonExecutableQuery<TRightCache>(Cache),
				pairedCore,
				new Resolvers<BaseResolver<TRightKey, TRightValue>>(new BaseResolver<TRightKey, TRightValue>()),
				0);

			// ── 3. Apply filter strategy (executor-agnostic — works on paired core) ─
			builder = Filter.Apply(builder);

			// ── 4. Paired execute writes (leftKey, rightValue) directly into _results
			// for matched-and-filter-passed lefts. Misses (right-cache or predicate)
			// don't touch _results — slot stays default.
			// The match map is needed when lefts share a right (the delivery records them) or when a struct right
			// meets rows an earlier inner join created (no null slot tells a miss there). The FIRST inner join
			// without shared rights creates a row per match only, so it writes straight into the rows whatever
			// the right type is.
			if ((!TSelector.IsIdentity && shared.Any) || (typeof(TRightValue).IsValueType && !isFirst)) {
				JoinOneSharedRows.ExecuteInner(ref accessor, ref candidates, ref Unsafe.AsRef(in builder._leftQuery), ref shared, cloneOnAdd, isFirst, ref handedOff);
				return;
			}

			var container = new UnsafeResolverContainer<TAccessor>(accessor, cloneOnAdd);
			handedOff = true;
			Unsafe.AsRef(in builder._leftQuery).ExecutePaired(ref container);

			// ── 5. Post-walk: drop _results entries where THIS resolver's slot is
			// null (= miss or stale-from-prior-chained-resolver), then narrow
			// candidates to surviving keys. Single struct-dispatched pass. ──
			if (isFirst)
				accessor.NarrowCandidatesToRows(ref candidates);
			else
				accessor.RetainNonNullSlots<TLeftKey, TRightValue>(ref candidates);
		}
		finally {
			shared.Dispose();
			if (!handedOff && pairs.IsInitlized)
				pairs.Dispose();
		}
	}

	// ── Narrow-only inner execution (bounded top-K path) ─────────────────────

	static bool IJoinResolver.SupportsNarrowOnly => true;

	// Retain checked values separately from the page-sized joined result map.
	private ref struct RetainedValuesContainer : IJoinedResultContainer<TLeftKey, TRightValue> {
		private ref ValueDictionary<TLeftKey, TRightValue, DefaultKeyComparer<TLeftKey>> _values;
		public int TotalCount => 1;

		public RetainedValuesContainer(ref ValueDictionary<TLeftKey, TRightValue, DefaultKeyComparer<TLeftKey>> values) {
			_values = ref values;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public int Add(TLeftKey foreignKey, TRightValue result) {
			_values.GetValueRefOrAddDefault(foreignKey, out _) = result;
			return 0;
		}
	}

	/// <summary>
	/// Narrow-only twin of <see cref="IJoinResolver.UnsafeExecuteIndexedInner{TAccessor, TExecutor}"/>: phases 1-3 (pair seeding via
	/// KeyIndex, empty-intersect early-out, filter application) are identical; the terminal phase
	/// collects surviving left keys and retains the checked values in a pooled map. Fill copies
	/// those values to page rows without a second cache lookup, selector call or predicate call.
	/// </summary>
	void IJoinResolver.UnsafeNarrowIndexedInner<TExecutor>(ref TExecutor leftQuery) {
		ref var candidates = ref leftQuery.GetCandidates<TLeftKey>();
		if (!candidates.IsInitlized || candidates.Count == 0)
			return;

		var pairs = new ValueSet<JoinedKeyPair<TLeftKey, TRightKey>, DefaultKeyComparer<JoinedKeyPair<TLeftKey, TRightKey>>>(candidates.Count);
		var shared = new JoinOneSharedRights<TLeftKey>();
		var handedOff = false;
		try {
			var keyIndex = Cache.Cache.KeyIndex;
			if (TSelector.IsIdentity) {
				ref var candidatesAsRight = ref Unsafe.As<ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>>, ValueSet<TRightKey, DefaultKeyComparer<TRightKey>>>(ref candidates);
				ref var pairsAsRight = ref Unsafe.As<
					ValueSet<JoinedKeyPair<TLeftKey, TRightKey>, DefaultKeyComparer<JoinedKeyPair<TLeftKey, TRightKey>>>,
					ValueSet<JoinedKeyPair<TRightKey, TRightKey>, DefaultKeyComparer<JoinedKeyPair<TRightKey, TRightKey>>>>(ref pairs);
				keyIndex.IntersectValues(ref candidatesAsRight, ref pairsAsRight, add: true);
			} else {
				SeedSelectedPairs(ref candidates, keyIndex, ref pairs, ref shared);
			}

			if (!pairs.IsInitlized || pairs.Count == 0) {
				// Empty intersect: no left has a right match — narrow candidates to empty so
				// the outer base-execute drops everything (Inner semantic).
				candidates.IntersectWith(ReadOnlySpan<TLeftKey>.Empty);
				return;
			}

			var dataCache = Cache.Cache;
			var pairedCore = new PairedCacheQueryBuilderCoreCombined<TLeftKey, TRightKey, TRightValue>(dataCache, pairs);
			var builder = new CacheQueryBuilderCombined<
				NonExecutableQuery<TRightCache>,
				PairedCacheQueryBuilderCoreCombined<TLeftKey, TRightKey, TRightValue>,
				TRightKey, TRightValue,
				Resolvers<BaseResolver<TRightKey, TRightValue>>,
				TRightValue>(
				new NonExecutableQuery<TRightCache>(Cache),
				pairedCore,
				new Resolvers<BaseResolver<TRightKey, TRightValue>>(new BaseResolver<TRightKey, TRightValue>()),
				0);

			builder = Filter.Apply(builder);

			// Lefts sharing a right get an entry each: the delivery hands the pair's right to all of them.
			var anyShared = !TSelector.IsIdentity && shared.Any;
			_narrowedValues = new ValueDictionary<TLeftKey, TRightValue, DefaultKeyComparer<TLeftKey>>(true, anyShared ? candidates.Count : pairs.Count);
			var container = new RetainedValuesContainer(ref _narrowedValues);
			handedOff = true;
			if (anyShared) {
				var delivery = shared.Deliver<TRightValue, RetainedValuesContainer>(container);
				Unsafe.AsRef(in builder._leftQuery).ExecutePairedJoined(ref delivery);
			} else {
				Unsafe.AsRef(in builder._leftQuery).ExecutePaired(ref container);
			}
			candidates.IntersectWith(_narrowedValues.Keys);
		} finally {
			shared.Dispose();
			if (!handedOff && pairs.IsInitlized)
				pairs.Dispose();
		}
	}

	// The selector's pair seeding from a candidate set: a resident right key per left, as the bulk
	// KeyIndex intersect did, but through the shared-right record — a selector may fold several left keys
	// onto one right key, and the pair set keeps one left per right.
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void SeedSelectedPairs(
		ref ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>> candidates,
		CachePrimaryKeyIndex<TRightKey, TRightValue> keyIndex,
		ref ValueSet<JoinedKeyPair<TLeftKey, TRightKey>, DefaultKeyComparer<JoinedKeyPair<TLeftKey, TRightKey>>> pairs,
		ref JoinOneSharedRights<TLeftKey> shared) {
		foreach (var lk in candidates) {
			if (keyIndex.TryGetValue(Selector.Select(lk), out var rightKey))
				shared.Add(ref pairs, lk, rightKey);
		}
	}

}

// ── Left-symmetric-index resolver ────────────────────────────────────────────

/// <summary>
/// Resolver for outer joins driven by a symmetric list index on the LEFT side.
/// <para>
/// <b>Shape A (no explicit right index — uses KeyIndex):</b>
/// <c>.JoinOne(leftIndex, rightCache, [filter], [arg])</c> —
/// <c>TLookupKey == TRightKey</c>; the left-index value IS the right primary key.
/// </para>
/// <para>
/// <b>Shape B (explicit right index):</b>
/// <c>.JoinOne(leftIndex, rightCache, rightIndex, [filter], [arg])</c> —
/// <c>rightIndex</c> must be unique (1:1 semantics).
/// </para>
/// Each left entity's index value (<typeparamref name="TLookupKey"/>) is used to look up
/// the right entity; multiple left entities sharing the same <typeparamref name="TLookupKey"/>
/// all receive the same right value (or <c>null</c> on miss/filter-out).
/// </summary>
public struct JoinOneLeftSymResolver<TLeftKey, TLeftValue, TRightCache, TLookupKey, TRightIndexKey, TRightKey, TRightValue, TFilter, TSelector>
	: IJoinResolver<TLeftKey, TLeftValue, TRightValue>
	where TLeftKey : notnull, IEquatable<TLeftKey>
	where TRightKey : notnull, IEquatable<TRightKey>
	where TLookupKey : notnull, IEquatable<TLookupKey>
	where TRightIndexKey : notnull, IEquatable<TRightIndexKey>
	where TLeftValue : ICacheEquatable<TLeftValue>, ICacheClonable<TLeftValue>
	where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue>
	where TRightCache : IDataCache<TRightCache, TRightKey, TRightValue>
	where TFilter : struct, IJoinFilter<
		CacheQueryBuilderCombined<NonExecutableQuery<TRightCache>, PairedCacheQueryBuilderCoreCombined<LeftKeySetView<TLeftKey>, TRightKey, TRightValue>, TRightKey, TRightValue, Resolvers<BaseResolver<TRightKey, TRightValue>>, TRightValue>>
	where TSelector : struct, IKeySelector<TLookupKey, TRightIndexKey> {

	// ── Fields ───────────────────────────────────────────────────────────────

	internal readonly CacheSymmetricKeyValueListIndex<TLeftKey, TLeftValue, TLookupKey> LeftIndex;
	internal readonly TRightCache RightCache;

	/// <summary>
	/// Null for Shape A (TRightIndexKey == TRightKey via call site; selector emits TRightKey directly).
	/// Non-null for Shape B (unique right-side index translating TRightIndexKey → TRightKey).
	/// </summary>
	[SuppressMessage("Design", "CA1051")]
	internal readonly CacheKeyValueIndex<TRightKey, TRightValue, TRightIndexKey>? RightIndex;

	// The right store, read once here (see JoinOneResolver._rightStore).
	private readonly InMemoryDataCache<TRightKey, TRightValue> _rightStore;
	internal TFilter Filter;

	object? IJoinResolver.FilterTarget => Filter.Target;
	internal TSelector Selector;
	private readonly bool _isInner;

	internal JoinOneLeftSymResolver(
		CacheSymmetricKeyValueListIndex<TLeftKey, TLeftValue, TLookupKey> leftIndex,
		TRightCache rightCache,
		CacheKeyValueIndex<TRightKey, TRightValue, TRightIndexKey>? rightIndex,
		TFilter filter,
		TSelector selector,
		bool isInner = false) {
		LeftIndex = leftIndex;
		RightCache = rightCache;
		_rightStore = rightCache.Cache;
		RightIndex = rightIndex;
		Filter = filter;
		Selector = selector;
		_isInner = isInner;
	}

	// ── Static / property values ─────────────────────────────────────────────

	public static bool IsSorter { get; } = false;
	public bool Inner => _isInner;

	// ── Fused per-left lookup (frozen pipeline, design §7.1) ─────────────────

	static bool IJoinResolver.SupportsFusedLookup => true;

	// The inner fan-out creates the rows grouped by right key, which the per-left fill cannot reproduce:
	// an inner join of this family replays under FrozenOptions.PreserveEagerOrder and fuses otherwise.
	static bool IJoinResolver.FusedInnerRegroups => true;

	// A filter callback fuses when the build probe turned it into a per-right check (FusedJoinFilterProbe):
	// a pure value predicate is the paired read's own filter, applied to the right the lookup just fetched.
	bool IJoinResolver.CanFuse => TFilter.IsNoOp || _fusedFilterOk;

	// ── Fused filter: the callback compiled to a per-right check at build (design §7.1) ─────

	// Set once by CompileFusedFilter (frozen build only, never an execution). _fusedFilterOk says the callback
	// fuses: it composed only Wheres, now one predicate per right (null when it narrowed nothing).
	private Predicate<TRightValue>? _fusedPredicate;
	private bool _fusedFilterOk;
	// A recorded prepared Where-only callback that reads the arguments: _fusedPredicate is bound from it per
	// execution, on the executor's own copy of the chain (BindFusedArgs), never on the shared one.
	private FusedArgChecks<TRightKey, TRightValue>? _fusedArgs;

	void IJoinResolver.BindFusedArgs() {
		if (_fusedArgs is not null)
			_fusedPredicate = _fusedArgs.BindPredicate();
	}

	void IJoinResolver.CompileFusedFilter() {
		if (TFilter.IsNoOp || _fusedFilterOk)
			return;
		var compiled = FusedJoinFilterProbe.TryCompile<LeftKeySetView<TLeftKey>, TRightCache, TRightKey, TRightValue, TFilter>(RightCache, Filter, out var filter);
		(_fusedPredicate, filter) = FusedRightFilter<TRightKey, TRightValue>.Split(filter);
		if (compiled && filter is { CheckCount: 0, Args: { } args }) {
			_fusedArgs = args;
			filter = null;
		}
		// A callback that narrows by an index keeps its paired read, measured ahead of a per-right test of the
		// index: an outer join runs the intersection after the pass, over the rows the pass formed, whether the
		// rights pass or not; an inner one replays, whose narrowing drops the lefts before the walk reads them
		// where the fill would read every one first. (A JoinMany or count join fuses the test: ahead there.)
		_fusedFilterOk = compiled && filter is null;
	}

	/// <summary>The right key, the store read, then the fused predicate; it folds away to the bare read for an unfiltered join.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool LookupRight(TLeftKey leftKey, [MaybeNullWhen(false)] out TRightValue right) {
		if (!RightKeyOf(leftKey, out var rightKey)) {
			right = default;
			return false;
		}

		if (!_rightStore.TryGet(rightKey, out right))
			return false;
		// TFilter.IsNoOp is JIT-folded: an unfiltered join keeps the bare read with no test per row.
		if (TFilter.IsNoOp || _fusedPredicate is null || _fusedPredicate(right))
			return true;
		right = default;
		return false;
	}

	// The right store read for one left, through TryRightKey.
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool RightKeyOf(TLeftKey leftKey, [MaybeNullWhen(false)] out TRightKey rightKey) => TryRightKey(leftKey, out rightKey);

	// The right key of one left: the index's reverse map (left key → lookup key), then for shape A the
	// selector (elided for the identity) gives the right primary key, for shape B the right index translates
	// the selected key.
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool TryRightKey(TLeftKey leftKey, [MaybeNullWhen(false)] out TRightKey rightKey) {
		if (!LeftIndex.Reverse.TryGetValue(leftKey, out var lookup)) {
			rightKey = default;
			return false;
		}

		if (RightIndex is null) {
			if (TSelector.IsIdentity) {
				rightKey = Unsafe.As<TLookupKey, TRightKey>(ref lookup);
			} else {
				var selected = Selector.Select(lookup);
				rightKey = Unsafe.As<TRightIndexKey, TRightKey>(ref selected);
			}

			return true;
		}

		return RightIndex.TryGetValue(TSelector.IsIdentity ? Unsafe.As<TLookupKey, TRightIndexKey>(ref lookup) : Selector.Select(lookup), out rightKey!);
	}

	bool IJoinResolver.UnsafeFillFusedRows<TAccessor>(ref TAccessor accessor, bool cloneOnAdd, bool shouldPool, ref QueryResultsDisposer disposer, ref int sizeHint) {
		// A struct right has no null slot to prune an inner join's misses by (JIT constant): prune them by key.
		if (typeof(TRightValue).IsValueType && _isInner)
			return FillRowsPruningMisses(ref accessor, cloneOnAdd);
		var misses = FillRows(ref accessor, cloneOnAdd);
		if (!_isInner || misses == 0)
			return false;
		accessor.PruneNullSlots<TRightValue>();
		return true;
	}

	/// <summary>
	/// The inner fused fill for a struct right value: <see cref="FillRows{TAccessor}"/> recording the lefts it
	/// missed, then dropping their rows by key — a default struct slot is not null, so
	/// <c>PruneNullSlots</c> would keep them.
	/// </summary>
	/// <returns>True when rows were dropped.</returns>
	private bool FillRowsPruningMisses<TAccessor>(ref TAccessor accessor, bool cloneOnAdd)
		where TAccessor : struct, IUnsafeValueAccessor, allows ref struct {
		var keys = accessor.GetKeys<TLeftKey>();
		var missed = default(ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>>);
		try {
			for (var i = 0; i < keys.Length; i++) {
				ref var slot = ref accessor.GetSlotAt<TRightValue>(i);
				if (LookupRight(keys[i], out var right)) {
					slot = cloneOnAdd ? right.Clone() : right;
					continue;
				}

				slot = default!;
				if (!missed.IsInitlized)
					missed = new ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>>(keys.Length);
				missed.Add(keys[i]);
			}

			if (!missed.IsInitlized)
				return false;
			accessor.PruneRows<TLeftKey, DropRowsInSet<TLeftKey>>(new DropRowsInSet<TLeftKey>(missed));
			return true;
		} finally {
			if (missed.IsInitlized)
				missed.Dispose();
		}
	}

	/// <summary>
	/// One right lookup per row the accessor holds, written straight into this resolver's slot; a left without
	/// a right gets the slot's default. The frozen fused fill and the eager outer walk of an unfiltered join
	/// share it. Each left is answered on its own, so lefts sharing a right all get it.
	/// </summary>
	/// <returns>The number of rows that got no right.</returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private int FillRows<TAccessor>(ref TAccessor accessor, bool cloneOnAdd)
		where TAccessor : struct, IUnsafeValueAccessor, allows ref struct {
		var keys = accessor.GetKeys<TLeftKey>();
		var misses = 0;
		for (var i = 0; i < keys.Length; i++) {
			ref var slot = ref accessor.GetSlotAt<TRightValue>(i);
			if (LookupRight(keys[i], out var right)) {
				slot = cloneOnAdd ? right.Clone() : right;
			} else {
				slot = default!;
				misses++;
			}
		}

		return misses;
	}

	int IJoinResolver.UnsafeNarrowFused<TKey, TValue>(Span<TKey> keys, Span<TValue> values) {
		var n = 0;
		for (var i = 0; i < keys.Length; i++) {
			if (!LookupRight(Unsafe.As<TKey, TLeftKey>(ref keys[i]), out _))
				continue;
			keys[n] = keys[i];
			if (values.Length != 0)
				values[n] = values[i];
			n++;
		}

		return n;
	}

	// ── Clone / CloneValue ───────────────────────────────────────────────────

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static void Clone<TFullResult>(int index, ref TFullResult value) where TFullResult : struct, IJoinResult {
		ref var item = ref value.TUnsafeGetValAt<TRightValue>(index);
		// An outer join leaves a left without a right at its default: nothing to clone there.
		if (item is not null)
			item = item.Clone();
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static void CloneValue(ref TRightValue value) => Cloner<TRightValue>.Clone(ref value);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Clone(ref TRightValue value) => CloneValue(ref value);

	// ── Container bridges ─────────────────────────────────────────────────────

	private const int NoSlot = -1;

	/// <summary>
	/// The filtered outer join's delivery: each surviving right parked in the slot of its pair, for the rows
	/// that recorded that slot to read back. Holds the pooled arrays only; the resolver owns and returns them.
	/// </summary>
	private readonly ref struct SlotValueContainer : IJoinedSlotResultContainer<LeftKeySetView<TLeftKey>, TRightValue> {
		private readonly TRightValue[] _values;
		private readonly bool[] _delivered;

		public SlotValueContainer(TRightValue[] values, bool[] delivered) {
			_values = values;
			_delivered = delivered;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public void Add(LeftKeySetView<TLeftKey> foreignKey, int slot, TRightValue result) {
			if ((uint)slot >= (uint)_values.Length)
				return;
			_values[slot] = result;
			_delivered[slot] = true;
		}
	}

	/// <summary>
	/// Inner fan-out: receives <c>(set-of-lefts, rightValue)</c>, filters by the outer
	/// query's candidate set (so we only emit lefts that are still in scope), and creates
	/// new slots in <c>_results</c> for survivors via <c>GetValueRefOrAddDefault</c>.
	/// The outer base-execute runs AFTER us and fills in the Left side for the slots we
	/// created; lefts dropped here are absent from <c>_results</c> and from the narrowed
	/// candidate set, satisfying the inner-join semantic.
	/// </summary>
	private ref struct InnerFanOutContainer<TAccessor>
		: IJoinedResultContainer<LeftKeySetView<TLeftKey>, TRightValue>
		where TAccessor : struct, IUnsafeValueAccessor, allows ref struct {
		private TAccessor _accessor;
		private ref ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>> _candidates;
		private readonly bool _cloneOnAdd;
		public int TotalCount => 1;

		public InnerFanOutContainer(TAccessor accessor, ref ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>> candidates, bool cloneOnAdd) {
			_accessor = accessor;
			_candidates = ref candidates;
			_cloneOnAdd = cloneOnAdd;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public int Add(LeftKeySetView<TLeftKey> lefts, TRightValue result) {
			var pooled = Unsafe.As<LeftKeySetView<TLeftKey>, PooledSet<TLeftKey, DefaultKeyComparer<TLeftKey>>>(ref lefts);
			foreach (var lk in pooled) {
				if (!_candidates.Contains(lk))
					continue;
				ref var slot = ref _accessor.GetValueRefOrAddDefault<TLeftKey, TRightValue>(lk, out _);
				slot = _cloneOnAdd ? result.Clone() : result;
			}
			return 0;
		}
	}

	/// <summary>
	/// Inner fan-out into a match map instead of the rows: a struct right value's inner join (no null slot to
	/// tell a miss by) records each candidate left the delivery reached, and the rows are made from the map.
	/// </summary>
	private ref struct InnerFanOutMapContainer
		: IJoinedResultContainer<LeftKeySetView<TLeftKey>, TRightValue> {
		private ref ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>> _candidates;
		private ref ValueDictionary<TLeftKey, TRightValue, DefaultKeyComparer<TLeftKey>> _values;
		public int TotalCount => 1;

		public InnerFanOutMapContainer(ref ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>> candidates, ref ValueDictionary<TLeftKey, TRightValue, DefaultKeyComparer<TLeftKey>> values) {
			_candidates = ref candidates;
			_values = ref values;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public int Add(LeftKeySetView<TLeftKey> lefts, TRightValue result) {
			foreach (var lk in lefts.Set) {
				if (_candidates.Contains(lk))
					_values.GetValueRefOrAddDefault(lk, out _) = result;
			}
			return 0;
		}
	}

	// The inner phase for a struct right value: the fan-out delivers into a match map (through the shared-right
	// chain when buckets share a right), the matched lefts get their rows in candidate order, and the post-walk
	// keeps exactly those rows. handedOff flips immediately before the execute, as in the row path.
	private void ExecuteInnerByMap<TAccessor>(
		ref TAccessor accessor,
		ref ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>> candidates,
		ref PairedCacheQueryBuilderCoreCombined<LeftKeySetView<TLeftKey>, TRightKey, TRightValue> core,
		ref JoinOneSharedRights<LeftKeySetView<TLeftKey>> shared,
		bool cloneOnAdd,
		ref bool handedOff)
		where TAccessor : struct, IUnsafeValueAccessor, allows ref struct {
		var values = new ValueDictionary<TLeftKey, TRightValue, DefaultKeyComparer<TLeftKey>>(true, candidates.Count);
		try {
			var container = new InnerFanOutMapContainer(ref candidates, ref values);
			handedOff = true;
			if (!TSelector.IsIdentity && shared.Any) {
				var delivery = shared.Deliver<TRightValue, InnerFanOutMapContainer>(container);
				core.ExecutePairedJoined(ref delivery);
			} else {
				core.ExecutePaired(ref container);
			}

			JoinOneSharedRows.FillRowsInCandidateOrder(ref accessor, ref candidates, ref values, cloneOnAdd);
			accessor.RetainRows<TLeftKey, KeepRowsInMap<TLeftKey, TRightValue>>(new KeepRowsInMap<TLeftKey, TRightValue>(values), ref candidates);
		} finally {
			values.Dispose(withValues: true);
		}
	}

	// ── Pair seeding (dispatch by shape × identity/selector) ──────────────────
	//
	// The inner phase's seeding emits JoinedKeyPair<LeftKeySetView<TLeftKey>, TRightKey>. The pair's JoinedKey
	// is a borrowed reference to the index's internal PooledSet<TLeftKey, DefaultKeyComparer<TLeftKey>>, so
	// multiple lefts sharing the same lookupKey collapse into a single pair naturally (ValueSet dedups on .Key).
	// At emission, InnerFanOutContainer iterates the borrowed set against the candidates. (The filtered outer
	// join seeds its own pairs, one per page row, in UnsafeExecuteWithAccessor.) The identity shapes use the index's bulk primitives: distinct lookup
	// keys reach distinct rights. A selector can fold several lookup keys onto one right, i.e. two buckets
	// onto one pair, so the selector shapes seed through SeedSelectedSetPair, which chains the refused bucket
	// to the pair (JoinOneSharedRights) instead of dropping it.

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void SeedPairsFromSet(
		ref ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>> input,
		ref ValueSet<JoinedKeyPair<LeftKeySetView<TLeftKey>, TRightKey>, DefaultKeyComparer<JoinedKeyPair<LeftKeySetView<TLeftKey>, TRightKey>>> pairs,
		ref JoinOneSharedRights<LeftKeySetView<TLeftKey>> shared) {
		if (!TSelector.IsIdentity) {
			SeedSelectedSetPairs(ref input, ref pairs, ref shared);
			return;
		}

		if (RightIndex is null) {
			if (TSelector.IsIdentity) {
				ref var pairsAsLookup = ref Unsafe.As<
					ValueSet<JoinedKeyPair<LeftKeySetView<TLeftKey>, TRightKey>, DefaultKeyComparer<JoinedKeyPair<LeftKeySetView<TLeftKey>, TRightKey>>>,
					ValueSet<JoinedKeyPair<LeftKeySetView<TLeftKey>, TLookupKey>, DefaultKeyComparer<JoinedKeyPair<LeftKeySetView<TLeftKey>, TLookupKey>>>>(ref pairs);
				LeftIndex.IntersectValues(ref input, ref pairsAsLookup, add: true);
			}
			else {
				ref var pairsAsRight = ref Unsafe.As<
					ValueSet<JoinedKeyPair<LeftKeySetView<TLeftKey>, TRightKey>, DefaultKeyComparer<JoinedKeyPair<LeftKeySetView<TLeftKey>, TRightKey>>>,
					ValueSet<JoinedKeyPair<LeftKeySetView<TLeftKey>, TRightIndexKey>, DefaultKeyComparer<JoinedKeyPair<LeftKeySetView<TLeftKey>, TRightIndexKey>>>>(ref pairs);
				LeftIndex.IntersectValues<TRightIndexKey, TSelector>(ref input, Selector, ref pairsAsRight, add: true);
			}
		}
		else {
			if (TSelector.IsIdentity) {
				var rightIndexAsLookup = Unsafe.As<CacheKeyValueIndex<TRightKey, TRightValue, TLookupKey>>(RightIndex);
				LeftIndex.IntersectValuesVia<TRightKey, TRightValue>(ref input, rightIndexAsLookup, ref pairs, add: true);
			}
			else {
				LeftIndex.IntersectValuesVia<TRightIndexKey, TSelector, TRightKey, TRightValue>(
					ref input, Selector, RightIndex, ref pairs, add: true);
			}
		}
	}

	// The selector shapes' inner seeding. A pair carries a lookup key's whole bucket, and a bucket is met once
	// per left of it, so each lookup key is seeded once (the seen set; the identity shapes get the same from
	// the pair set, keyed by the lookup key itself). A bucket whose right another bucket already paired is
	// chained to that pair: one O(1) record per bucket, however many buckets share the right.
	private void SeedSelectedSetPairs(
		ref ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>> input,
		ref ValueSet<JoinedKeyPair<LeftKeySetView<TLeftKey>, TRightKey>, DefaultKeyComparer<JoinedKeyPair<LeftKeySetView<TLeftKey>, TRightKey>>> pairs,
		ref JoinOneSharedRights<LeftKeySetView<TLeftKey>> shared) {
		var seen = new ValueSet<TLookupKey, DefaultKeyComparer<TLookupKey>>(input.Count);
		try {
			foreach (var lk in input)
				SeedSelectedSetPair(ref pairs, ref shared, ref seen, lk);
		} finally {
			seen.Dispose();
		}
	}

	// One left: Reverse, then the lookup key (skipped when already seeded), the selector and (shape B) the right
	// index: the key chain of RightKeyOf.
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void SeedSelectedSetPair(
		ref ValueSet<JoinedKeyPair<LeftKeySetView<TLeftKey>, TRightKey>, DefaultKeyComparer<JoinedKeyPair<LeftKeySetView<TLeftKey>, TRightKey>>> pairs,
		ref JoinOneSharedRights<LeftKeySetView<TLeftKey>> shared,
		ref ValueSet<TLookupKey, DefaultKeyComparer<TLookupKey>> seen,
		TLeftKey leftKey) {
		if (!LeftIndex.Reverse.TryGetValue(leftKey, out var lookup) || !seen.Add(lookup))
			return;
		var selected = Selector.Select(lookup);
		TRightKey rightKey;
		if (RightIndex is null)
			rightKey = Unsafe.As<TRightIndexKey, TRightKey>(ref selected);
		else if (!RightIndex.TryGetValue(selected, out rightKey!))
			return;
		shared.Add(ref pairs, new LeftKeySetView<TLeftKey>(LeftIndex.GetValuesUnsafe(lookup)), rightKey);
	}

	// ── Core execution loop ──────────────────────────────────────────────────

	void IJoinResolver.UnsafeExecuteWithAccessor<TAccessor>(
		ref TAccessor accessor, bool cloneOnAdd, bool shouldPool, ref QueryResultsDisposer disposer) {
		// Unfiltered outer join: one reverse-map lookup per row, as the frozen fused fill does. TFilter.IsNoOp
		// is JIT-folded.
		if (TFilter.IsNoOp && !_isInner) {
			FillRows(ref accessor, cloneOnAdd);
			return;
		}

		var leftKeys = accessor.GetKeys<TLeftKey>();
		if (leftKeys.IsEmpty)
			return;

		// Filtered outer join. The filter callback narrows a pair set, so the rows still seed one — one pair per
		// distinct right — but every row remembers the slot of its pair: the delivery parks each surviving
		// right in its slot and the rows read it back. That is the rows plus one store read and one predicate
		// call per distinct right; nothing walks a right's index bucket (the former fan-out visited every left
		// of the bucket to find the page's few). Rows whose lookup keys a selector folds onto one right share
		// the slot, so a shared right needs no chain here.
		var pairs = new ValueSet<JoinedKeyPair<LeftKeySetView<TLeftKey>, TRightKey>, DefaultKeyComparer<JoinedKeyPair<LeftKeySetView<TLeftKey>, TRightKey>>>(leftKeys.Length);
		var rowSlots = PragueArrayPool<int>.Pool.Rent(leftKeys.Length);
		TRightValue[]? slotValues = null;
		bool[]? delivered = null;
		var handedOff = false;
		try {
			for (var i = 0; i < leftKeys.Length; i++) {
				if (TryRightKey(leftKeys[i], out var rightKey)) {
					// The pair's JoinedKey is never read on this path: the slot is the join.
					pairs.AddOrFind(new JoinedKeyPair<LeftKeySetView<TLeftKey>, TRightKey>(default, rightKey), out var slot);
					rowSlots[i] = slot;
				} else {
					rowSlots[i] = NoSlot;
				}
			}

			if (pairs.Count == 0)
				return;

			// Slots are dense while the seeding only adds, so the pair count bounds them.
			slotValues = PragueArrayPool<TRightValue>.Pool.Rent(pairs.Count);
			delivered = PragueArrayPool<bool>.Pool.Rent(pairs.Count);
			Array.Clear(delivered, 0, pairs.Count);

			var pairedCore = new PairedCacheQueryBuilderCoreCombined<LeftKeySetView<TLeftKey>, TRightKey, TRightValue>(RightCache.Cache, pairs);
			var builder = new CacheQueryBuilderCombined<
				NonExecutableQuery<TRightCache>,
				PairedCacheQueryBuilderCoreCombined<LeftKeySetView<TLeftKey>, TRightKey, TRightValue>,
				TRightKey, TRightValue,
				Resolvers<BaseResolver<TRightKey, TRightValue>>,
				TRightValue>(
				new NonExecutableQuery<TRightCache>(RightCache),
				pairedCore,
				new Resolvers<BaseResolver<TRightKey, TRightValue>>(new BaseResolver<TRightKey, TRightValue>()),
				0);

			builder = Filter.Apply(builder);

			var container = new SlotValueContainer(slotValues, delivered);
			handedOff = true;
			Unsafe.AsRef(in builder._leftQuery).ExecutePairedJoined(ref container);

			// A row whose right was missing or rejected keeps the default slot the outer base execute gave it.
			for (var i = 0; i < leftKeys.Length; i++) {
				var slot = rowSlots[i];
				if ((uint)slot < (uint)pairs.Count && delivered[slot])
					accessor.GetSlotAt<TRightValue>(i) = cloneOnAdd ? slotValues[slot].Clone() : slotValues[slot];
			}
		}
		finally {
			if (slotValues is not null)
				PragueArrayPool<TRightValue>.Pool.Return(slotValues, RuntimeHelpers.IsReferenceOrContainsReferences<TRightValue>());
			if (delivered is not null)
				PragueArrayPool<bool>.Pool.Return(delivered);
			PragueArrayPool<int>.Pool.Return(rowSlots);
			if (!handedOff && pairs.IsInitlized)
				pairs.Dispose();
		}
	}

	// ── IndexedInner ────────────────────────────────────────────────────────

	void IJoinResolver.PrepareIndexedInner<TExecutor>(
		ref TExecutor leftQuery,
		bool cloneOnAdd,
		bool shouldPool,
		ref QueryResultsDisposer disposer) {
		_ = leftQuery.GetCandidates<TLeftKey>();
	}

	void IJoinResolver.UnsafeExecuteIndexedInner<TAccessor, TExecutor>(
		ref TAccessor accessor,
		ref TExecutor leftQuery,
		bool cloneOnAdd,
		bool isFirst,
		ref QueryResultsDisposer disposer) {
		ref var candidates = ref leftQuery.GetCandidates<TLeftKey>();
		if (!candidates.IsInitlized || candidates.Count == 0)
			return;

		var pairs = new ValueSet<JoinedKeyPair<LeftKeySetView<TLeftKey>, TRightKey>, DefaultKeyComparer<JoinedKeyPair<LeftKeySetView<TLeftKey>, TRightKey>>>(candidates.Count);
		var shared = new JoinOneSharedRights<LeftKeySetView<TLeftKey>>();
		var handedOff = false;
		try {
			SeedPairsFromSet(ref candidates, ref pairs, ref shared);
			if (pairs.Count == 0) {
				// No left has a right: the post-walk of a walk with no hits (see JoinOneResolver).
				JoinOneSharedRows.RetainNoRows<TAccessor, TLeftKey, TRightValue>(ref accessor, ref candidates);
				return;
			}

			var pairedCore = new PairedCacheQueryBuilderCoreCombined<LeftKeySetView<TLeftKey>, TRightKey, TRightValue>(RightCache.Cache, pairs);
			var builder = new CacheQueryBuilderCombined<
				NonExecutableQuery<TRightCache>,
				PairedCacheQueryBuilderCoreCombined<LeftKeySetView<TLeftKey>, TRightKey, TRightValue>,
				TRightKey, TRightValue,
				Resolvers<BaseResolver<TRightKey, TRightValue>>,
				TRightValue>(
				new NonExecutableQuery<TRightCache>(RightCache),
				pairedCore,
				new Resolvers<BaseResolver<TRightKey, TRightValue>>(new BaseResolver<TRightKey, TRightValue>()),
				0);

			builder = Filter.Apply(builder);

			if (typeof(TRightValue).IsValueType && !isFirst) {
				// A struct right meeting rows an earlier inner join created: no null slot tells a miss, so match
				// into a map and keep exactly those rows. The first inner join creates rows on delivery only.
				ExecuteInnerByMap(ref accessor, ref candidates, ref Unsafe.AsRef(in builder._leftQuery), ref shared, cloneOnAdd, ref handedOff);
				return;
			}

			var wrapper = new InnerFanOutContainer<TAccessor>(accessor, ref candidates, cloneOnAdd);
			handedOff = true;
			// Buckets share a right: each surviving right goes to every bucket chained to its pair. The rows come
			// out grouped by right, as this family's inner rows always do (FusedInnerRegroups). Only a selector
			// can fold two buckets onto one right, so the identity instantiation folds the delivery away.
			if (!TSelector.IsIdentity && shared.Any) {
				var delivery = shared.Deliver<TRightValue, InnerFanOutContainer<TAccessor>>(wrapper);
				Unsafe.AsRef(in builder._leftQuery).ExecutePairedJoined(ref delivery);
			} else {
				Unsafe.AsRef(in builder._leftQuery).ExecutePaired(ref wrapper);
			}
		}
		finally {
			shared.Dispose();
			if (!handedOff && pairs.IsInitlized)
				pairs.Dispose();
		}

		// Post-walk: drop _results entries where THIS resolver's slot is null
		// (stale slots from prior chained resolvers — fan-out container's Add
		// touched only the lefts that matched here) and narrow candidates to the
		// surviving keys. Single struct-dispatched pass; zero per-pair miss
		// callback needed (which would be expensive for fan-out — one pair maps
		// to many lefts). The first inner join created rows for its matches only:
		// nothing to filter, the candidates just narrow to the rows.
		if (isFirst)
			accessor.NarrowCandidatesToRows(ref candidates);
		else
			accessor.RetainNonNullSlots<TLeftKey, TRightValue>(ref candidates);
	}

}

// ── Right-unique-index resolver ───────────────────────────────────────────────

/// <summary>
/// Resolver for outer joins driven by a <b>unique index on the RIGHT side</b>.
/// <para>
/// Call shape: <c>.JoinOne(rightCache, rightUniqueIndex, [filter], [arg])</c>
/// </para>
/// <para>
/// Each left entity's primary key is used to look up the right entity via
/// <see cref="_rightIndex"/> — a <see cref="CacheKeyValueIndex{TKey,TValue,TIndexKey}"/>
/// keyed by <typeparamref name="TLeftKey"/> that returns the corresponding
/// <typeparamref name="TRightKey"/>.  This is the natural Book → BookInfo pattern where
/// <c>BookInfo.BookId</c> has a <c>[DataCacheIndex(DataCacheIndexType.Unique)]</c> attribute.
/// </para>
/// Indexed-inner semantics are Phase 2 and throw <see cref="NotSupportedException"/> if reached.
/// </summary>
public struct JoinOneRightUniqueIndexResolver<TLeftKey, TLeftValue, TRightCache, TRightKey, TIndexKey, TRightValue, TFilter, TSelector>
	: IJoinResolver<TLeftKey, TLeftValue, TRightValue>
	where TLeftKey : notnull, IEquatable<TLeftKey>
	where TRightKey : notnull, IEquatable<TRightKey>
	where TIndexKey : notnull, IEquatable<TIndexKey>
	where TLeftValue : ICacheEquatable<TLeftValue>, ICacheClonable<TLeftValue>
	where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue>
	where TRightCache : IDataCache<TRightCache, TRightKey, TRightValue>
	where TFilter : struct, IJoinFilter<
		CacheQueryBuilderCombined<NonExecutableQuery<TRightCache>, PairedCacheQueryBuilderCoreCombined<TLeftKey, TRightKey, TRightValue>, TRightKey, TRightValue, Resolvers<BaseResolver<TRightKey, TRightValue>>, TRightValue>>
	where TSelector : struct, IKeySelector<TLeftKey, TIndexKey> {

	// ── Fields ───────────────────────────────────────────────────────────────

	private readonly TRightCache _rightCache;

	/// <summary>
	/// A unique index on the right side keyed by <typeparamref name="TIndexKey"/>.
	/// With identity selector, <typeparamref name="TIndexKey"/> == <typeparamref name="TLeftKey"/>
	/// and the index acts as a direct leftKey → rightKey map. With explicit selector, the selector
	/// maps leftKey → indexKey before lookup.
	/// </summary>
	private readonly CacheKeyValueIndex<TRightKey, TRightValue, TIndexKey> _rightIndex;

	// The right store, read once here (see JoinOneResolver._rightStore).
	private readonly InMemoryDataCache<TRightKey, TRightValue> _rightStore;
	private TFilter _filter;

	object? IJoinResolver.FilterTarget => _filter.Target;
	private TSelector _selector;
	private readonly bool _isInner;

	internal JoinOneRightUniqueIndexResolver(
		TRightCache rightCache,
		CacheKeyValueIndex<TRightKey, TRightValue, TIndexKey> rightIndex,
		TFilter filter,
		TSelector selector,
		bool isInner = false) {
		_rightCache = rightCache;
		_rightStore = rightCache.Cache;
		_rightIndex = rightIndex;
		_filter = filter;
		_selector = selector;
		_isInner = isInner;
	}

	// ── Static / property values ─────────────────────────────────────────────

	public static bool IsSorter { get; } = false;
	public bool Inner => _isInner;

	// ── Fused per-left lookup (frozen pipeline, design §7.1) ─────────────────

	static bool IJoinResolver.SupportsFusedLookup => true;

	// A filter callback fuses when the build probe turned it into a per-right check (FusedJoinFilterProbe):
	// a pure value predicate is the paired read's own filter, applied to the right the lookup just fetched.
	bool IJoinResolver.CanFuse => TFilter.IsNoOp || _fusedFilterOk;

	// ── Fused filter: the callback compiled to a per-right check at build (design §7.1) ─────

	// Set once by CompileFusedFilter (frozen build only, never an execution). _fusedFilterOk says the callback
	// fuses: it composed only Wheres, now one predicate per right (null when it narrowed nothing).
	private Predicate<TRightValue>? _fusedPredicate;
	private bool _fusedFilterOk;
	// A recorded prepared Where-only callback that reads the arguments: _fusedPredicate is bound from it per
	// execution, on the executor's own copy of the chain (BindFusedArgs), never on the shared one.
	private FusedArgChecks<TRightKey, TRightValue>? _fusedArgs;

	void IJoinResolver.BindFusedArgs() {
		if (_fusedArgs is not null)
			_fusedPredicate = _fusedArgs.BindPredicate();
	}

	void IJoinResolver.CompileFusedFilter() {
		if (TFilter.IsNoOp || _fusedFilterOk)
			return;
		var compiled = FusedJoinFilterProbe.TryCompile<TLeftKey, TRightCache, TRightKey, TRightValue, TFilter>(_rightCache, _filter, out var filter);
		(_fusedPredicate, filter) = FusedRightFilter<TRightKey, TRightValue>.Split(filter);
		if (compiled && filter is { CheckCount: 0, Args: { } args }) {
			_fusedArgs = args;
			filter = null;
		}
		// A callback that narrows by an index keeps its paired read, measured ahead of a per-right test of the
		// index: an outer join runs the intersection after the pass, over the rows the pass formed, whether the
		// rights pass or not; an inner one replays, whose narrowing drops the lefts before the walk reads them
		// where the fill would read every one first. (A JoinMany or count join fuses the test: ahead there.)
		_fusedFilterOk = compiled && filter is null;
	}

	/// <summary>The right key, the store read, then the fused predicate; it folds away to the bare read for an unfiltered join.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool LookupRight(TLeftKey leftKey, [MaybeNullWhen(false)] out TRightValue right) {
		if (!RightKeyOf(leftKey, out var rightKey)) {
			right = default;
			return false;
		}

		if (!_rightStore.TryGet(rightKey, out right))
			return false;
		// TFilter.IsNoOp is JIT-folded: an unfiltered join keeps the bare read with no test per row.
		if (TFilter.IsNoOp || _fusedPredicate is null || _fusedPredicate(right))
			return true;
		right = default;
		return false;
	}

	// The right unique index (keyed by the selected left key; the identity is elided) then the right store.
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool RightKeyOf(TLeftKey leftKey, [MaybeNullWhen(false)] out TRightKey rightKey)
		=> _rightIndex.TryGetValue(TSelector.IsIdentity ? Unsafe.As<TLeftKey, TIndexKey>(ref leftKey) : _selector.Select(leftKey), out rightKey);

	bool IJoinResolver.UnsafeFillFusedRows<TAccessor>(ref TAccessor accessor, bool cloneOnAdd, bool shouldPool, ref QueryResultsDisposer disposer, ref int sizeHint) {
		// A struct right has no null slot to prune an inner join's misses by (JIT constant): prune them by key.
		if (typeof(TRightValue).IsValueType && _isInner)
			return FillRowsPruningMisses(ref accessor, cloneOnAdd);
		var misses = FillRows(ref accessor, cloneOnAdd);
		if (!_isInner || misses == 0)
			return false;
		accessor.PruneNullSlots<TRightValue>();
		return true;
	}

	/// <summary>
	/// The inner fused fill for a struct right value: <see cref="FillRows{TAccessor}"/> recording the lefts it
	/// missed, then dropping their rows by key — a default struct slot is not null, so
	/// <c>PruneNullSlots</c> would keep them.
	/// </summary>
	/// <returns>True when rows were dropped.</returns>
	private bool FillRowsPruningMisses<TAccessor>(ref TAccessor accessor, bool cloneOnAdd)
		where TAccessor : struct, IUnsafeValueAccessor, allows ref struct {
		var keys = accessor.GetKeys<TLeftKey>();
		var missed = default(ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>>);
		try {
			for (var i = 0; i < keys.Length; i++) {
				ref var slot = ref accessor.GetSlotAt<TRightValue>(i);
				if (LookupRight(keys[i], out var right)) {
					slot = cloneOnAdd ? right.Clone() : right;
					continue;
				}

				slot = default!;
				if (!missed.IsInitlized)
					missed = new ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>>(keys.Length);
				missed.Add(keys[i]);
			}

			if (!missed.IsInitlized)
				return false;
			accessor.PruneRows<TLeftKey, DropRowsInSet<TLeftKey>>(new DropRowsInSet<TLeftKey>(missed));
			return true;
		} finally {
			if (missed.IsInitlized)
				missed.Dispose();
		}
	}

	/// <summary>
	/// One right lookup per row the accessor holds, written straight into this resolver's slot; a left without
	/// a right gets the slot's default. The frozen fused fill and the eager outer walk of an unfiltered join
	/// share it. Each left is answered on its own, so lefts sharing a right all get it.
	/// </summary>
	/// <returns>The number of rows that got no right.</returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private int FillRows<TAccessor>(ref TAccessor accessor, bool cloneOnAdd)
		where TAccessor : struct, IUnsafeValueAccessor, allows ref struct {
		var keys = accessor.GetKeys<TLeftKey>();
		var misses = 0;
		for (var i = 0; i < keys.Length; i++) {
			ref var slot = ref accessor.GetSlotAt<TRightValue>(i);
			if (LookupRight(keys[i], out var right)) {
				slot = cloneOnAdd ? right.Clone() : right;
			} else {
				slot = default!;
				misses++;
			}
		}

		return misses;
	}

	int IJoinResolver.UnsafeNarrowFused<TKey, TValue>(Span<TKey> keys, Span<TValue> values) {
		var n = 0;
		for (var i = 0; i < keys.Length; i++) {
			if (!LookupRight(Unsafe.As<TKey, TLeftKey>(ref keys[i]), out _))
				continue;
			keys[n] = keys[i];
			if (values.Length != 0)
				values[n] = values[i];
			n++;
		}

		return n;
	}

	// ── Clone / CloneValue ───────────────────────────────────────────────────

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static void Clone<TFullResult>(int index, ref TFullResult value) where TFullResult : struct, IJoinResult {
		ref var item = ref value.TUnsafeGetValAt<TRightValue>(index);
		// An outer join leaves a left without a right at its default: nothing to clone there.
		if (item is not null)
			item = item.Clone();
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static void CloneValue(ref TRightValue value) => Cloner<TRightValue>.Clone(ref value);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Clone(ref TRightValue value) => CloneValue(ref value);

	// ── Container bridges ─────────────────────────────────────────────────────

	private ref struct UnsafeResolverContainer<TAccessor> : IJoinedResultContainer<TLeftKey, TRightValue>
		where TAccessor : struct, IUnsafeValueAccessor, allows ref struct {
		private readonly bool _cloneOnAdd;
		private TAccessor _accessor;
		public int TotalCount => 1;

		public UnsafeResolverContainer(TAccessor accessor, bool cloneOnAdd) {
			_accessor = accessor;
			_cloneOnAdd = cloneOnAdd;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public int Add(TLeftKey foreignKey, TRightValue result) {
			// Outer path finds an existing slot (created by the outer base execute);
			// Inner path creates the slot here (outer base execute runs AFTER and fills Left).
			ref var valueRef = ref _accessor.GetValueRefOrAddDefault<TLeftKey, TRightValue>(foreignKey, out _);
			valueRef = _cloneOnAdd ? result.Clone() : result;
			return 0;
		}
	}

// ── Core execution loop ──────────────────────────────────────────────────

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void ExecuteReverse<TContainer>(ref TContainer container, ReadOnlySpan<TLeftKey> leftKeys, ref JoinOneSharedRights<TLeftKey> shared)
		where TContainer : struct, IJoinedResultContainer<TLeftKey, TRightValue>, allows ref struct {

		if (leftKeys.IsEmpty)
			return;

		// ── 1. Build paired candidates ─────────────────────────────────────────
		// Identity path (TIndexKey == TLeftKey at call site): use the bulk
		// IntersectValues which produces pairs in one pass.
		// Selector path: per-leftKey TryGetValue; selector outputs TIndexKey then
		// pair is constructed as (leftKey, rightKey).
		var pairs = new ValueSet<JoinedKeyPair<TLeftKey, TRightKey>, DefaultKeyComparer<JoinedKeyPair<TLeftKey, TRightKey>>>(leftKeys.Length);
		var handedOff = false;
		try {
			if (TSelector.IsIdentity) {
				// TIndexKey == TLeftKey at call site — reinterpret the span and the pair-set
				// using Unsafe.As (valid: identical types at JIT closure time, both fields are
				// laid out identically). Lets us reuse the native bulk IntersectValues.
				ref var pairsAsIndex = ref Unsafe.As<
					ValueSet<JoinedKeyPair<TLeftKey, TRightKey>, DefaultKeyComparer<JoinedKeyPair<TLeftKey, TRightKey>>>,
					ValueSet<JoinedKeyPair<TIndexKey, TRightKey>, DefaultKeyComparer<JoinedKeyPair<TIndexKey, TRightKey>>>>(ref pairs);
				var indexKeys = MemoryMarshal.CreateReadOnlySpan(
					ref Unsafe.As<TLeftKey, TIndexKey>(ref MemoryMarshal.GetReference(leftKeys)),
					leftKeys.Length);
				_rightIndex.IntersectValues(indexKeys, ref pairsAsIndex, add: true);
			}
			else {
				// A selector may fold several lefts onto one index key, so onto one right: the set keeps one
				// pair per right (TLeftKey as JoinedKey, TRightKey as Key), the others are recorded against it.
				foreach (var lk in leftKeys) {
					if (_rightIndex.TryGetValue(_selector.Select(lk), out var rightKey))
						shared.Add(ref pairs, lk, rightKey);
				}
			}

			if (!pairs.IsInitlized || pairs.Count == 0)
				return;

			// ── 2. Construct paired core + wrap in CacheQueryBuilderCombined ──────
			// The filter callback's TBuilder is the PAIRED combined builder, so UseIndex
			// and Where calls target PairedCacheQueryBuilderCoreCombined directly — no
			// intermediate dict or adapter.
			var dataCache = _rightCache.Cache;
			var pairedCore = new PairedCacheQueryBuilderCoreCombined<TLeftKey, TRightKey, TRightValue>(dataCache, pairs);
			var builder = new CacheQueryBuilderCombined<
				NonExecutableQuery<TRightCache>,
				PairedCacheQueryBuilderCoreCombined<TLeftKey, TRightKey, TRightValue>,
				TRightKey, TRightValue,
				Resolvers<BaseResolver<TRightKey, TRightValue>>,
				TRightValue>(
				new NonExecutableQuery<TRightCache>(_rightCache),
				pairedCore,
				new Resolvers<BaseResolver<TRightKey, TRightValue>>(new BaseResolver<TRightKey, TRightValue>()),
				0);

			// ── 3. Apply the user filter strategy ─────────────────────────────────
			// NoFilter.Apply() is JIT-elided; JoinFilter/JoinFilterWithArg call the
			// user lambda which may call UseIndex (intersecting pairs further) and/or Where
			// (setting a value predicate on the paired core).
			builder = _filter.Apply(builder);

			// ── 4. Native paired Execute — no dict, no per-emit adapter lookup ────
			// PairedCacheQueryBuilderCoreCombined.ExecutePaired writes directly to container
			// via InMemoryDataCache.TryGet<TForeignKey=TLeftKey, TContainer>: looks up by
			// pair.Key (rightKey) and calls container.Add(pair.JoinedKey=leftKey, rightValue).
			handedOff = true;
			// Lefts share a right: each surviving right goes to every left chained to its pair. Only a selector can
			// fold two lefts onto one right, so the identity instantiation folds the delivery away (JIT constant).
			if (!TSelector.IsIdentity && shared.Any) {
				var delivery = shared.Deliver<TRightValue, TContainer>(container);
				Unsafe.AsRef(in builder._leftQuery).ExecutePairedJoined(ref delivery);
			} else {
				Unsafe.AsRef(in builder._leftQuery).ExecutePaired(ref container);
			}
		}
		finally {
			if (!handedOff && pairs.IsInitlized)
				pairs.Dispose();
		}
	}

	void IJoinResolver.UnsafeExecuteWithAccessor<TAccessor>(
		ref TAccessor accessor, bool cloneOnAdd, bool shouldPool, ref QueryResultsDisposer disposer) {
		// Unfiltered outer join: nothing narrows the right side, so the rows are filled one lookup each, as
		// the frozen fused fill does. The pair set below is keyed by the right key alone and keeps one left
		// per right, so when several lefts reach one right (a non-injective selector, a repeated value in
		// a unique left index) only the first of them got it.
		// TFilter.IsNoOp is JIT-folded: a filtered join compiles to the paired read alone.
		if (TFilter.IsNoOp && !_isInner) {
			FillRows(ref accessor, cloneOnAdd);
			return;
		}

		var shared = new JoinOneSharedRights<TLeftKey>();
		try {
			var container = new UnsafeResolverContainer<TAccessor>(accessor, cloneOnAdd);
			ExecuteReverse(ref container, accessor.GetKeys<TLeftKey>(), ref shared);
		} finally {
			shared.Dispose();
		}
	}

	// ── IndexedInner ────────────────────────────────────────────────────────

	/// <summary>
	/// Triggers the outer-executor's auto-populate-from-leftCache when no prior
	/// <c>UseIndex</c> narrowed the candidate set — see the <c>PrepareIndexedInner</c> of <see cref="JoinOneResolver{TLeftKey,TLeftValue,TRightCache,TRightKey,TRightValue,TFilter,TSelector}"/>.
	/// </summary>
	void IJoinResolver.PrepareIndexedInner<TExecutor>(
		ref TExecutor leftQuery,
		bool cloneOnAdd,
		bool shouldPool,
		ref QueryResultsDisposer disposer) {
		_ = leftQuery.GetCandidates<TLeftKey>();
	}

	void IJoinResolver.UnsafeExecuteIndexedInner<TAccessor, TExecutor>(
		ref TAccessor accessor,
		ref TExecutor leftQuery,
		bool cloneOnAdd,
		bool isFirst,
		ref QueryResultsDisposer disposer) {
		ref var candidates = ref leftQuery.GetCandidates<TLeftKey>();
		if (!candidates.IsInitlized || candidates.Count == 0)
			return;

		// ── 1. Seed pairs via bulk _rightIndex.IntersectValues (no resolver iteration) ──
		var pairs = new ValueSet<JoinedKeyPair<TLeftKey, TRightKey>, DefaultKeyComparer<JoinedKeyPair<TLeftKey, TRightKey>>>(candidates.Count);
		var shared = new JoinOneSharedRights<TLeftKey>();
		var handedOff = false;
		try {
			if (TSelector.IsIdentity) {
				ref var candidatesAsIndex = ref Unsafe.As<ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>>, ValueSet<TIndexKey, DefaultKeyComparer<TIndexKey>>>(ref candidates);
				ref var pairsAsIndex = ref Unsafe.As<
					ValueSet<JoinedKeyPair<TLeftKey, TRightKey>, DefaultKeyComparer<JoinedKeyPair<TLeftKey, TRightKey>>>,
					ValueSet<JoinedKeyPair<TIndexKey, TRightKey>, DefaultKeyComparer<JoinedKeyPair<TIndexKey, TRightKey>>>>(ref pairs);
				_rightIndex.IntersectValues(ref candidatesAsIndex, ref pairsAsIndex, add: true);
			}
			else {
				// A selector may fold several lefts onto one index key, so onto one right: the set keeps one
				// pair per right, the others are recorded against it.
				foreach (var lk in candidates) {
					if (_rightIndex.TryGetValue(_selector.Select(lk), out var rightKey))
						shared.Add(ref pairs, lk, rightKey);
				}
			}

			if (!pairs.IsInitlized || pairs.Count == 0) {
				// No left has a right: the post-walk of a walk with no hits (see JoinOneResolver).
				JoinOneSharedRows.RetainNoRows<TAccessor, TLeftKey, TRightValue>(ref accessor, ref candidates);
				return;
			}

			// ── 2. Wrap pairs in paired core + apply filter + execute ───────────────
			var dataCache = _rightCache.Cache;
			var pairedCore = new PairedCacheQueryBuilderCoreCombined<TLeftKey, TRightKey, TRightValue>(dataCache, pairs);
			var builder = new CacheQueryBuilderCombined<
				NonExecutableQuery<TRightCache>,
				PairedCacheQueryBuilderCoreCombined<TLeftKey, TRightKey, TRightValue>,
				TRightKey, TRightValue,
				Resolvers<BaseResolver<TRightKey, TRightValue>>,
				TRightValue>(
				new NonExecutableQuery<TRightCache>(_rightCache),
				pairedCore,
				new Resolvers<BaseResolver<TRightKey, TRightValue>>(new BaseResolver<TRightKey, TRightValue>()),
				0);
			builder = _filter.Apply(builder);

			// Walk pairs; container writes matched (leftKey, rightValue) to _results.
			// Misses (right-cache or predicate) leave THIS resolver's slot at default.
			// The match map is needed when lefts share a right (the delivery records them) or when a struct right
			// meets rows an earlier inner join created (no null slot tells a miss there). The FIRST inner join
			// without shared rights creates a row per match only, so it writes straight into the rows whatever
			// the right type is.
			if ((!TSelector.IsIdentity && shared.Any) || (typeof(TRightValue).IsValueType && !isFirst)) {
				JoinOneSharedRows.ExecuteInner(ref accessor, ref candidates, ref Unsafe.AsRef(in builder._leftQuery), ref shared, cloneOnAdd, isFirst, ref handedOff);
				return;
			}

			var container = new UnsafeResolverContainer<TAccessor>(accessor, cloneOnAdd);
			handedOff = true;
			Unsafe.AsRef(in builder._leftQuery).ExecutePaired(ref container);

			// Post-walk: drop _results entries where THIS resolver's slot is null
			// (miss / stale-from-prior-chained), then narrow candidates to survivors.
			if (isFirst)
				accessor.NarrowCandidatesToRows(ref candidates);
			else
				accessor.RetainNonNullSlots<TLeftKey, TRightValue>(ref candidates);
		}
		finally {
			shared.Dispose();
			if (!handedOff && pairs.IsInitlized)
				pairs.Dispose();
		}
	}

}

// ── Left-unique-index resolver ────────────────────────────────────────────────

/// <summary>
/// Resolver for outer joins driven by a <b>symmetric unique index on the LEFT side</b>.
/// <para>
/// Call shape: <c>.JoinOne(leftSymUniqueIndex, rightCache, [filter], [arg])</c>
/// </para>
/// <para>
/// Each left entity carries a 1:1 FK to a right entity, exposed as
/// <c>[DataCacheIndex(DataCacheIndexType.Unique, Symmetric = true)] TRightKey Foo</c>.
/// Codegen emits this as <see cref="CacheSymmetricUniqueIndex{TKey,TValue,TIndexKey}"/>
/// whose <c>Reverse</c> property gives the <c>TLeftKey → TRightKey</c> direction needed
/// here. Each input <typeparamref name="TLeftKey"/> maps to at most one
/// <typeparamref name="TRightKey"/> (bijective by definition of the unique index) — no
/// fan-out side-map is required, unlike the symmetric-list-index variant.
/// </para>
/// Indexed-inner semantics are Phase 2 and throw <see cref="NotSupportedException"/> if reached.
/// </summary>
public struct JoinOneLeftUniqueIndexResolver<TLeftKey, TLeftValue, TRightCache, TIndexKey, TRightKey, TRightValue, TFilter, TSelector>
	: IJoinResolver<TLeftKey, TLeftValue, TRightValue>
	where TLeftKey : notnull, IEquatable<TLeftKey>
	where TRightKey : notnull, IEquatable<TRightKey>
	where TIndexKey : notnull, IEquatable<TIndexKey>
	where TLeftValue : ICacheEquatable<TLeftValue>, ICacheClonable<TLeftValue>
	where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue>
	where TRightCache : IDataCache<TRightCache, TRightKey, TRightValue>
	where TFilter : struct, IJoinFilter<
		CacheQueryBuilderCombined<NonExecutableQuery<TRightCache>, PairedCacheQueryBuilderCoreCombined<TLeftKey, TRightKey, TRightValue>, TRightKey, TRightValue, Resolvers<BaseResolver<TRightKey, TRightValue>>, TRightValue>>
	where TSelector : struct, IKeySelector<TIndexKey, TRightKey> {

	// ── Fields ───────────────────────────────────────────────────────────────

	internal readonly TRightCache RightCache;

	/// <summary>
	/// Symmetric unique index on the LEFT cache, indexed by <typeparamref name="TIndexKey"/>.
	/// Its <see cref="CacheSymmetricUniqueIndex{TKey,TValue,TIndexKey}.Reverse"/> maps
	/// <typeparamref name="TLeftKey"/> → <typeparamref name="TIndexKey"/>; the selector (or
	/// identity for the legacy <typeparamref name="TIndexKey"/> == <typeparamref name="TRightKey"/>
	/// case) translates to the final right primary key.
	/// </summary>
	internal readonly CacheSymmetricUniqueIndex<TLeftKey, TLeftValue, TIndexKey> LeftIndex;

	// The right store, read once here (see JoinOneResolver._rightStore).
	private readonly InMemoryDataCache<TRightKey, TRightValue> _rightStore;
	internal TFilter Filter;

	object? IJoinResolver.FilterTarget => Filter.Target;
	internal TSelector Selector;
	private readonly bool _isInner;

	internal JoinOneLeftUniqueIndexResolver(
		CacheSymmetricUniqueIndex<TLeftKey, TLeftValue, TIndexKey> leftIndex,
		TRightCache rightCache,
		TFilter filter,
		TSelector selector,
		bool isInner = false) {
		LeftIndex = leftIndex;
		RightCache = rightCache;
		_rightStore = rightCache.Cache;
		Filter = filter;
		Selector = selector;
		_isInner = isInner;
	}

	// ── Static / property values ─────────────────────────────────────────────

	public static bool IsSorter { get; } = false;
	public bool Inner => _isInner;

	// ── Fused per-left lookup (frozen pipeline, design §7.1) ─────────────────

	static bool IJoinResolver.SupportsFusedLookup => true;

	// A filter callback fuses when the build probe turned it into a per-right check (FusedJoinFilterProbe):
	// a pure value predicate is the paired read's own filter, applied to the right the lookup just fetched.
	bool IJoinResolver.CanFuse => TFilter.IsNoOp || _fusedFilterOk;

	// ── Fused filter: the callback compiled to a per-right check at build (design §7.1) ─────

	// Set once by CompileFusedFilter (frozen build only, never an execution). _fusedFilterOk says the callback
	// fuses: it composed only Wheres, now one predicate per right (null when it narrowed nothing).
	private Predicate<TRightValue>? _fusedPredicate;
	private bool _fusedFilterOk;
	// A recorded prepared Where-only callback that reads the arguments: _fusedPredicate is bound from it per
	// execution, on the executor's own copy of the chain (BindFusedArgs), never on the shared one.
	private FusedArgChecks<TRightKey, TRightValue>? _fusedArgs;

	void IJoinResolver.BindFusedArgs() {
		if (_fusedArgs is not null)
			_fusedPredicate = _fusedArgs.BindPredicate();
	}

	void IJoinResolver.CompileFusedFilter() {
		if (TFilter.IsNoOp || _fusedFilterOk)
			return;
		var compiled = FusedJoinFilterProbe.TryCompile<TLeftKey, TRightCache, TRightKey, TRightValue, TFilter>(RightCache, Filter, out var filter);
		(_fusedPredicate, filter) = FusedRightFilter<TRightKey, TRightValue>.Split(filter);
		if (compiled && filter is { CheckCount: 0, Args: { } args }) {
			_fusedArgs = args;
			filter = null;
		}
		// A callback that narrows by an index keeps its paired read, measured ahead of a per-right test of the
		// index: an outer join runs the intersection after the pass, over the rows the pass formed, whether the
		// rights pass or not; an inner one replays, whose narrowing drops the lefts before the walk reads them
		// where the fill would read every one first. (A JoinMany or count join fuses the test: ahead there.)
		_fusedFilterOk = compiled && filter is null;
	}

	/// <summary>The right key, the store read, then the fused predicate; it folds away to the bare read for an unfiltered join.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool LookupRight(TLeftKey leftKey, [MaybeNullWhen(false)] out TRightValue right) {
		if (!RightKeyOf(leftKey, out var rightKey)) {
			right = default;
			return false;
		}

		if (!_rightStore.TryGet(rightKey, out right))
			return false;
		// TFilter.IsNoOp is JIT-folded: an unfiltered join keeps the bare read with no test per row.
		if (TFilter.IsNoOp || _fusedPredicate is null || _fusedPredicate(right))
			return true;
		right = default;
		return false;
	}

	// The left index's reverse map (left key → index key, 1:1), the selector (elided for the identity), the right store.
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool RightKeyOf(TLeftKey leftKey, [MaybeNullWhen(false)] out TRightKey rightKey) {
		if (LeftIndex.Reverse.TryGetValue(leftKey, out var indexKey)) {
			rightKey = TSelector.IsIdentity ? Unsafe.As<TIndexKey, TRightKey>(ref indexKey) : Selector.Select(indexKey);
			return true;
		}

		rightKey = default;
		return false;
	}

	// The selector's pair seeding for one left: RightKeyOf's key chain (the
	// paired execute does it, after the filter). A selector may fold several index values onto one right key,
	// so a left whose right is already paired is recorded against the left holding the pair.
	// The identity seeds through the bulk Reverse intersect instead: a OneToOne FK promises one left per
	// index value, so no two lefts reach one right. A OneToOne FK declared over many-to-one data breaks that
	// promise (the forward map keeps one left per value, so the reverse join is wrong too): declare ManyToOne.
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void SeedSelectedPair(
		ref ValueSet<JoinedKeyPair<TLeftKey, TRightKey>, DefaultKeyComparer<JoinedKeyPair<TLeftKey, TRightKey>>> pairs,
		ref JoinOneSharedRights<TLeftKey> shared,
		TLeftKey leftKey) {
		if (LeftIndex.Reverse.TryGetValue(leftKey, out var indexKey))
			shared.Add(ref pairs, leftKey, Selector.Select(indexKey));
	}

	bool IJoinResolver.UnsafeFillFusedRows<TAccessor>(ref TAccessor accessor, bool cloneOnAdd, bool shouldPool, ref QueryResultsDisposer disposer, ref int sizeHint) {
		// A struct right has no null slot to prune an inner join's misses by (JIT constant): prune them by key.
		if (typeof(TRightValue).IsValueType && _isInner)
			return FillRowsPruningMisses(ref accessor, cloneOnAdd);
		var misses = FillRows(ref accessor, cloneOnAdd);
		if (!_isInner || misses == 0)
			return false;
		accessor.PruneNullSlots<TRightValue>();
		return true;
	}

	/// <summary>
	/// The inner fused fill for a struct right value: <see cref="FillRows{TAccessor}"/> recording the lefts it
	/// missed, then dropping their rows by key — a default struct slot is not null, so
	/// <c>PruneNullSlots</c> would keep them.
	/// </summary>
	/// <returns>True when rows were dropped.</returns>
	private bool FillRowsPruningMisses<TAccessor>(ref TAccessor accessor, bool cloneOnAdd)
		where TAccessor : struct, IUnsafeValueAccessor, allows ref struct {
		var keys = accessor.GetKeys<TLeftKey>();
		var missed = default(ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>>);
		try {
			for (var i = 0; i < keys.Length; i++) {
				ref var slot = ref accessor.GetSlotAt<TRightValue>(i);
				if (LookupRight(keys[i], out var right)) {
					slot = cloneOnAdd ? right.Clone() : right;
					continue;
				}

				slot = default!;
				if (!missed.IsInitlized)
					missed = new ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>>(keys.Length);
				missed.Add(keys[i]);
			}

			if (!missed.IsInitlized)
				return false;
			accessor.PruneRows<TLeftKey, DropRowsInSet<TLeftKey>>(new DropRowsInSet<TLeftKey>(missed));
			return true;
		} finally {
			if (missed.IsInitlized)
				missed.Dispose();
		}
	}

	/// <summary>
	/// One right lookup per row the accessor holds, written straight into this resolver's slot; a left without
	/// a right gets the slot's default. The frozen fused fill and the eager outer walk of an unfiltered join
	/// share it. Each left is answered on its own, so lefts sharing a right all get it.
	/// </summary>
	/// <returns>The number of rows that got no right.</returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private int FillRows<TAccessor>(ref TAccessor accessor, bool cloneOnAdd)
		where TAccessor : struct, IUnsafeValueAccessor, allows ref struct {
		var keys = accessor.GetKeys<TLeftKey>();
		var misses = 0;
		for (var i = 0; i < keys.Length; i++) {
			ref var slot = ref accessor.GetSlotAt<TRightValue>(i);
			if (LookupRight(keys[i], out var right)) {
				slot = cloneOnAdd ? right.Clone() : right;
			} else {
				slot = default!;
				misses++;
			}
		}

		return misses;
	}

	int IJoinResolver.UnsafeNarrowFused<TKey, TValue>(Span<TKey> keys, Span<TValue> values) {
		var n = 0;
		for (var i = 0; i < keys.Length; i++) {
			if (!LookupRight(Unsafe.As<TKey, TLeftKey>(ref keys[i]), out _))
				continue;
			keys[n] = keys[i];
			if (values.Length != 0)
				values[n] = values[i];
			n++;
		}

		return n;
	}

	// ── Clone / CloneValue ───────────────────────────────────────────────────

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static void Clone<TFullResult>(int index, ref TFullResult value) where TFullResult : struct, IJoinResult {
		ref var item = ref value.TUnsafeGetValAt<TRightValue>(index);
		// An outer join leaves a left without a right at its default: nothing to clone there.
		if (item is not null)
			item = item.Clone();
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static void CloneValue(ref TRightValue value) => Cloner<TRightValue>.Clone(ref value);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Clone(ref TRightValue value) => CloneValue(ref value);

	// ── Container bridges ─────────────────────────────────────────────────────

	private ref struct UnsafeResolverContainer<TAccessor> : IJoinedResultContainer<TLeftKey, TRightValue>
		where TAccessor : struct, IUnsafeValueAccessor, allows ref struct {
		private readonly bool _cloneOnAdd;
		private TAccessor _accessor;
		public int TotalCount => 1;

		public UnsafeResolverContainer(TAccessor accessor, bool cloneOnAdd) {
			_accessor = accessor;
			_cloneOnAdd = cloneOnAdd;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public int Add(TLeftKey foreignKey, TRightValue result) {
			// Outer path finds an existing slot (created by the outer base execute);
			// Inner path creates the slot here (outer base execute runs AFTER and fills Left).
			ref var valueRef = ref _accessor.GetValueRefOrAddDefault<TLeftKey, TRightValue>(foreignKey, out _);
			valueRef = _cloneOnAdd ? result.Clone() : result;
			return 0;
		}
	}

// ── Core execution loop ──────────────────────────────────────────────────

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void ExecuteReverse<TContainer>(ref TContainer container, ReadOnlySpan<TLeftKey> leftKeys, ref JoinOneSharedRights<TLeftKey> shared)
		where TContainer : struct, IJoinedResultContainer<TLeftKey, TRightValue>, allows ref struct {

		if (leftKeys.IsEmpty)
			return;

		// ── 1. Build paired candidates: LeftIndex.Reverse maps TLeftKey → TIndexKey (1:1).
		// Identity path (TIndexKey == TRightKey at call site): bulk-intersect via the native
		// IntersectValues which writes pairs directly. Selector path: per-leftKey TryGetValue
		// on Reverse, then Selector.Select transforms TIndexKey → TRightKey.
		var pairs = new ValueSet<JoinedKeyPair<TLeftKey, TRightKey>, DefaultKeyComparer<JoinedKeyPair<TLeftKey, TRightKey>>>(leftKeys.Length);
		var handedOff = false;
		try {
			if (TSelector.IsIdentity) {
				// TIndexKey == TRightKey — reinterpret the pair set so it's keyed by TIndexKey
				// (valid at JIT closure time, identical layouts).
				ref var pairsAsIndex = ref Unsafe.As<
					ValueSet<JoinedKeyPair<TLeftKey, TRightKey>, DefaultKeyComparer<JoinedKeyPair<TLeftKey, TRightKey>>>,
					ValueSet<JoinedKeyPair<TLeftKey, TIndexKey>, DefaultKeyComparer<JoinedKeyPair<TLeftKey, TIndexKey>>>>(ref pairs);
				LeftIndex.Reverse.IntersectValues(leftKeys, ref pairsAsIndex, add: true);
			} else {
				foreach (var lk in leftKeys)
					SeedSelectedPair(ref pairs, ref shared, lk);
			}

			if (!pairs.IsInitlized || pairs.Count == 0)
				return;

			// ── 2. Construct paired core + wrap in CacheQueryBuilderCombined ──────
			var dataCache = RightCache.Cache;
			var pairedCore = new PairedCacheQueryBuilderCoreCombined<TLeftKey, TRightKey, TRightValue>(dataCache, pairs);
			var builder = new CacheQueryBuilderCombined<
				NonExecutableQuery<TRightCache>,
				PairedCacheQueryBuilderCoreCombined<TLeftKey, TRightKey, TRightValue>,
				TRightKey, TRightValue,
				Resolvers<BaseResolver<TRightKey, TRightValue>>,
				TRightValue>(
				new NonExecutableQuery<TRightCache>(RightCache),
				pairedCore,
				new Resolvers<BaseResolver<TRightKey, TRightValue>>(new BaseResolver<TRightKey, TRightValue>()),
				0);

			// ── 3. Apply the user filter strategy (executor-agnostic). ────────────
			builder = Filter.Apply(builder);

			// ── 4. Native paired Execute — direct write to the outer container.
			// ExecutePaired calls container.Add(pair.JoinedKey=leftKey, rightValue) per emit.
			handedOff = true;
			// Lefts share a right: each surviving right goes to every left chained to its pair. Only a selector can
			// fold two lefts onto one right, so the identity instantiation folds the delivery away (JIT constant).
			if (!TSelector.IsIdentity && shared.Any) {
				var delivery = shared.Deliver<TRightValue, TContainer>(container);
				Unsafe.AsRef(in builder._leftQuery).ExecutePairedJoined(ref delivery);
			} else {
				Unsafe.AsRef(in builder._leftQuery).ExecutePaired(ref container);
			}
		}
		finally {
			if (!handedOff && pairs.IsInitlized)
				pairs.Dispose();
		}
	}

	void IJoinResolver.UnsafeExecuteWithAccessor<TAccessor>(
		ref TAccessor accessor, bool cloneOnAdd, bool shouldPool, ref QueryResultsDisposer disposer) {
		// Unfiltered outer join: nothing narrows the right side, so the rows are filled one lookup each, as
		// the frozen fused fill does. The pair set below is keyed by the right key alone and keeps one left
		// per right, so when several lefts reach one right (a non-injective selector, a repeated value in
		// a unique left index) only the first of them got it.
		// TFilter.IsNoOp is JIT-folded: a filtered join compiles to the paired read alone.
		if (TFilter.IsNoOp && !_isInner) {
			FillRows(ref accessor, cloneOnAdd);
			return;
		}

		var shared = new JoinOneSharedRights<TLeftKey>();
		try {
			var container = new UnsafeResolverContainer<TAccessor>(accessor, cloneOnAdd);
			ExecuteReverse(ref container, accessor.GetKeys<TLeftKey>(), ref shared);
		} finally {
			shared.Dispose();
		}
	}

	// ── IndexedInner ────────────────────────────────────────────────────────

	void IJoinResolver.PrepareIndexedInner<TExecutor>(
		ref TExecutor leftQuery,
		bool cloneOnAdd,
		bool shouldPool,
		ref QueryResultsDisposer disposer) {
		_ = leftQuery.GetCandidates<TLeftKey>();
	}

	void IJoinResolver.UnsafeExecuteIndexedInner<TAccessor, TExecutor>(
		ref TAccessor accessor,
		ref TExecutor leftQuery,
		bool cloneOnAdd,
		bool isFirst,
		ref QueryResultsDisposer disposer) {
		ref var candidates = ref leftQuery.GetCandidates<TLeftKey>();
		if (!candidates.IsInitlized || candidates.Count == 0)
			return;

		// ── 1. Seed pairs: leftKey → Reverse.TryGetValue → idx → Selector.Select → rightKey ──
		// Identity: the bulk Reverse intersect (see SeedSelectedPair). Selector: lefts sharing a right are
		// recorded against the left that holds the pair.
		var pairs = new ValueSet<JoinedKeyPair<TLeftKey, TRightKey>, DefaultKeyComparer<JoinedKeyPair<TLeftKey, TRightKey>>>(candidates.Count);
		var shared = new JoinOneSharedRights<TLeftKey>();
		var handedOff = false;
		try {
			if (TSelector.IsIdentity) {
				ref var pairsAsIndex = ref Unsafe.As<
					ValueSet<JoinedKeyPair<TLeftKey, TRightKey>, DefaultKeyComparer<JoinedKeyPair<TLeftKey, TRightKey>>>,
					ValueSet<JoinedKeyPair<TLeftKey, TIndexKey>, DefaultKeyComparer<JoinedKeyPair<TLeftKey, TIndexKey>>>>(ref pairs);
				LeftIndex.Reverse.IntersectValues(ref candidates, ref pairsAsIndex, add: true);
			} else {
				foreach (var lk in candidates)
					SeedSelectedPair(ref pairs, ref shared, lk);
			}

			if (!pairs.IsInitlized || pairs.Count == 0) {
				// No left has a right: the post-walk of a walk with no hits (see JoinOneResolver).
				JoinOneSharedRows.RetainNoRows<TAccessor, TLeftKey, TRightValue>(ref accessor, ref candidates);
				return;
			}

			// ── 2. Wrap pairs + apply filter + execute ───────────────────────────────
			var dataCache = RightCache.Cache;
			var pairedCore = new PairedCacheQueryBuilderCoreCombined<TLeftKey, TRightKey, TRightValue>(dataCache, pairs);
			var builder = new CacheQueryBuilderCombined<
				NonExecutableQuery<TRightCache>,
				PairedCacheQueryBuilderCoreCombined<TLeftKey, TRightKey, TRightValue>,
				TRightKey, TRightValue,
				Resolvers<BaseResolver<TRightKey, TRightValue>>,
				TRightValue>(
				new NonExecutableQuery<TRightCache>(RightCache),
				pairedCore,
				new Resolvers<BaseResolver<TRightKey, TRightValue>>(new BaseResolver<TRightKey, TRightValue>()),
				0);
			builder = Filter.Apply(builder);

			// Walk pairs; container writes matched (leftKey, rightValue) to _results.
			// Misses (right-cache or predicate) leave THIS resolver's slot at default.
			// The match map is needed when lefts share a right (the delivery records them) or when a struct right
			// meets rows an earlier inner join created (no null slot tells a miss there). The FIRST inner join
			// without shared rights creates a row per match only, so it writes straight into the rows whatever
			// the right type is.
			if ((!TSelector.IsIdentity && shared.Any) || (typeof(TRightValue).IsValueType && !isFirst)) {
				JoinOneSharedRows.ExecuteInner(ref accessor, ref candidates, ref Unsafe.AsRef(in builder._leftQuery), ref shared, cloneOnAdd, isFirst, ref handedOff);
				return;
			}

			var container = new UnsafeResolverContainer<TAccessor>(accessor, cloneOnAdd);
			handedOff = true;
			Unsafe.AsRef(in builder._leftQuery).ExecutePaired(ref container);

			// Post-walk: drop _results entries where THIS resolver's slot is null
			// (miss / stale-from-prior-chained), then narrow candidates to survivors.
			if (isFirst)
				accessor.NarrowCandidatesToRows(ref candidates);
			else
				accessor.RetainNonNullSlots<TLeftKey, TRightValue>(ref candidates);
		}
		finally {
			shared.Dispose();
			if (!handedOff && pairs.IsInitlized)
				pairs.Dispose();
		}
	}

}
