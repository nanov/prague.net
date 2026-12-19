namespace Prague.Core;

using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Contracts;
using Collections;

public enum RangeValueType : byte {
	None,
	Than,
	ThanOrEqual
}

public readonly struct RangeValue<TIndexKey> where TIndexKey : IComparable<TIndexKey> {
	public readonly TIndexKey Value;
	public readonly RangeValueType Type;

	public RangeValue(RangeValueType type, TIndexKey value) {
		Value = value;
		Type = type;
	}

	[Pure]
	public void Deconstruct(out RangeValueType t, out TIndexKey v) => (t, v) = (Type, Value);
}

public interface IJoinResolver {
	static abstract bool IsSorter { get; }
	bool Inner { get; }

	/// <summary>
	///   The target of the join's filter delegate, read once at build: a recorded prepared filter that reads the
	///   arguments makes the plan bind them per execution. Null without a filter. It keeps a default because the
	///   interface is public and the member internal; every Core resolver that holds a filter overrides it, which
	///   <c>PreparedJoinCallbackArgsTests.EveryFilteredResolver_ExposesItsFilterTarget</c> guards.
	/// </summary>
	internal object? FilterTarget => null;

	/// <summary>
	///   Read once at build, like <see cref="FilterTarget" />: has this resolver adopted a fused filter whose callback
	///   binds through the pipeline (<see cref="FusedArgChecks{TKey,TValue}.HasSteps" />)? Its frame is pooled per
	///   execution, so the plan binds a scope to hand it back, even for a callback that reads no argument.
	/// </summary>
	internal bool HoldsFusedFrame => false;

	/// <summary>
	/// Sorter-only: did the caller ask for the bounded top-K plan (<c>SortBounded</c>) rather than the
	/// classic full sort (<c>Sort</c>)? The two plans order comparer-equal rows differently — bounded
	/// breaks ties by encounter order so consecutive pages partition the result, classic leaves them
	/// unspecified — so the choice is the caller's, never inferred. Default: no.
	/// </summary>
	bool AllowsBounded => false;

	/// <summary>
	/// Sorter-only: does this sorter order by the LEFT value itself (TResult == TLeftValue), so the
	/// bounded plan can drive it? Answers the question without handing
	/// the comparer out — erasing it to <see cref="IComparer{T}"/> boxes a struct
	/// comparer, and the gate has to be free for queries that then fall back. Default: no.
	/// </summary>
	bool OrdersByLeftValues<TLeft>() => false;

	/// <summary>
	/// Sorter-only: compare two LEFT values with the caller's comparer. Callers must have gated on
	/// <see cref="OrdersByLeftValues{TLeft}"/>. Keeping the comparison behind the resolver — which
	/// reaches the bounded containers as a struct type parameter — is what makes the bounded plan
	/// allocation-free: no <see cref="Comparison{T}"/> delegate, no box, and both the resolver call
	/// and the user comparer devirtualize per closed generic.
	/// </summary>
	int CompareLeftValues<TLeft>(TLeft a, TLeft b) => throw new InvalidOperationException("Join resolver is not sortable");

	/// <summary>
	/// Sorter-only: hands the user comparer to <paramref name="visitor" /> as a struct type parameter,
	/// together with the type it orders. The twin of <see cref="CompareLeftValues{TLeft}" /> for callers
	/// that compare in a loop: that one is a generic method, so its instantiation over a reference-type
	/// left value is the shared-canonical one — a runtime generic-dictionary lookup and an indirect call
	/// per comparison, which no amount of inlining hints removes. Walked once per execution instead, the
	/// comparer then reaches every comparison as a type parameter and the constrained call folds.
	/// Callers must have gated on <see cref="OrdersByLeftValues{TLeft}" />.
	/// </summary>
	internal void WithLeftComparer<TVisitor>(ref TVisitor visitor)
		where TVisitor : struct, ILeftComparerVisitor, allows ref struct
		=> throw new InvalidOperationException("Join resolver is not sortable");

	internal void UnsafeExecuteWithAccessor<TAccessor>(ref TAccessor accessor, bool cloneOnAdd, bool shouldPool,
		ref QueryResultsDisposer disposer)
		where TAccessor : struct, IUnsafeValueAccessor, allows ref struct;

	internal void UnsafeSortResults<TFullResult>(ref QueryResults<TFullResult> results, int skip, int take)
		=> throw new InvalidOperationException("Join resolver is not sortable");

	internal void UnsafeSortResults<TKey, TFullResult>(ref ValueDictionary<TKey, TFullResult, DefaultKeyComparer<TKey>> results, int skip, int take)
		where TFullResult: struct, IJoinResult
		where TKey : notnull, IEquatable<TKey> => throw new InvalidOperationException("Join resolver is not sortable");

	/// <summary>
	/// Whether this resolver supports narrow-only inner execution
	/// (<see cref="UnsafeNarrowIndexedInner{TExecutor}"/>). JIT-folded per instantiation;
	/// the bounded top-K path probes this before committing to the bounded plan.
	/// </summary>
	static virtual bool SupportsNarrowOnly => false;

	/// <summary>Returns any values retained by a bounded inner pass, including on failure.</summary>
	internal void ReleaseNarrowedInner() { }

	/// <summary>
	/// Narrow-only inner execution: intersects the outer query's candidate set with the lefts
	/// that have a (filter-passing) right match, without materializing full joined rows.
	/// The resolver retains the checked values until fill and releases them via ReleaseNarrowedInner.
	/// Only invoked by the bounded top-K path, and only on resolvers whose
	/// <see cref="SupportsNarrowOnly"/> is true.
	/// </summary>
	internal void UnsafeNarrowIndexedInner<TExecutor>(ref TExecutor leftQuery)
		where TExecutor : struct, IUnsafeCandidatesExecutor
		=> throw new InvalidOperationException("Resolver does not support narrow-only inner execution");

	/// <summary>
	/// Bounded-path fill for an inner resolver whose membership was already decided by
	/// <see cref="UnsafeNarrowIndexedInner{TExecutor}"/>: attaches the retained, checked values to
	/// the selected page rows without re-reading the cache or re-applying the join filter.
	/// Only invoked on resolvers whose <see cref="SupportsNarrowOnly"/> is true.
	/// </summary>
	internal void UnsafeFillNarrowedInner<TAccessor>(ref TAccessor accessor, bool cloneOnAdd, bool shouldPool,
		ref QueryResultsDisposer disposer)
		where TAccessor : struct, IUnsafeValueAccessor, allows ref struct
		=> throw new InvalidOperationException("Resolver does not support narrow-only inner execution");

	void UnsafeExecuteIndexedInner<TAccessor, TExecutor>(
		ref TAccessor accessor,
		ref TExecutor leftQuery,
		bool cloneOnAdd,
		bool isFirst,
		ref QueryResultsDisposer disposer)
		where TExecutor : struct, IUnsafeCandidatesExecutor
		where TAccessor : struct, IUnsafeValueAccessor, allows ref struct;

	void PrepareIndexedInner<TExecutor>(
		ref TExecutor leftQuery,
		bool cloneOnAdd,
		bool shouldPool,
		ref QueryResultsDisposer disposer) where TExecutor : struct, IUnsafeCandidatesExecutor;

	static abstract void Clone<TFullResult>(int index, ref TFullResult value) where TFullResult : struct, IJoinResult;

	/// <summary>
	/// Does this resolver family answer its join with one point lookup per left (the four <c>JoinOne</c>
	/// families)? The eager resolvers build a pair set over every left and run one paired bulk read; the
	/// pipeline instead looks the right up for each row right after the row is added, so a join costs 1–3
	/// hashes per left and no scratch set. The lookups are the eager resolver's own reads in the same order
	/// — PK to PK: the selector then the right store; right-unique: the right index then the store;
	/// left-unique: the left index's reverse map, the selector, the store; left-symmetric: the reverse map,
	/// the optional right index, the store — so the staleness window is the eager one. JIT-folded per
	/// instantiation; the frozen pipeline's chain walkers skip everything else.
	/// </summary>
	static virtual bool SupportsFusedLookup => false;

	/// <summary>
	/// Decided once at build: can this resolver's right be looked up per left? False while a filter callback
	/// is still a builder lambda over the paired core, and true once <see cref="CompileFusedFilter" /> has
	/// turned it into a per-right check: its value predicate, plus its index narrowings for a <c>JoinMany</c>
	/// and a count join (a <c>JoinOne</c> with index checks stays unfused). Default: no.
	/// </summary>
	bool CanFuse => false;

	/// <summary>
	///   Frozen build only, once per plan: turn a filter callback into the per-right check the fused fill
	///   can run (<see cref="FusedJoinFilterProbe" />), which is what makes <see cref="CanFuse" /> true for a
	///   filtered join. The four <c>JoinOne</c> families, the three fused <c>JoinMany</c> families and the
	///   count join implement it; everything else keeps its paired read and does nothing here. Never called
	///   on an execution path: a fused join's callback runs once, at build, and a join it cannot compile
	///   still runs it once per execution.
	/// </summary>
	internal void CompileFusedFilter() { }

	/// <summary>
	///   Binds this execution's arguments into a fused lookup's per-row predicate, on the executor's copy of the chain.
	///   Called only on <see cref="SupportsFusedLookup" /> resolvers, which all implement it: a default member on a
	///   struct would box.
	/// </summary>
	internal void BindFusedArgs() { }

	/// <summary>
	/// Does this family's <b>inner</b> execution emit its rows in an order the fused per-left fill cannot
	/// reproduce? True for the left-symmetric join alone: its pair set is keyed by the lookup key, so the
	/// fan-out creates the rows grouped by right — several lefts of one bucket together — while the fused
	/// pass keeps the seed's order. The two agree as sets, never as sequences, so the planner leaves such a
	/// chain to the replay under <see cref="FrozenOptions.PreserveEagerOrder" /> and fuses it otherwise. An
	/// <i>outer</i> left-symmetric join is unaffected: its rows already exist, the fan-out only fills them.
	/// JIT-folded per instantiation.
	/// </summary>
	static virtual bool FusedInnerRegroups => false;

	/// <summary>
	/// Is this a <c>JoinMany</c> family (right-list, left-symmetric, collection)? The frozen pipeline admits
	/// such a chain (design §7.2 as implemented): without a filter callback (<see cref="CanFuse" />) and with
	/// no classic sorter before it, the resolver fills its slots in the pass's fill walk through
	/// <see cref="UnsafeFillFusedRows{TAccessor}" /> — the frozen per-left fill of <c>JoinManyFusedFill</c>,
	/// one append-only buffer, no pair set — and narrows through <see cref="UnsafeNarrowFused{TKey,TValue}" />;
	/// otherwise its own two-pass fan-out runs after the pass over the rows the pass formed
	/// (<see cref="UnsafeExecuteWithAccessor{TAccessor}" />), an inner one then dropping the rows whose
	/// slot stayed empty (<see cref="UnsafePruneEmptyManySlots{TAccessor}" />). JIT-folded per instantiation;
	/// decided at build, never per row.
	/// </summary>
	static virtual bool IsMany => false;

	/// <summary>
	/// The inner <c>JoinMany</c> narrowing of the frozen pipeline: after <see cref="UnsafeExecuteWithAccessor{TAccessor}" />
	/// filled this resolver's slots, drop the rows whose slot holds no right — the eager
	/// <c>RetainNonEmptyManySlots</c> rule (a left without a right, or whose rights the filter rejected, is
	/// neither emitted nor counted). Only invoked on inner resolvers whose <see cref="IsMany" /> is true.
	/// </summary>
	internal void UnsafePruneEmptyManySlots<TAccessor>(ref TAccessor accessor)
		where TAccessor : struct, IUnsafeValueAccessor, allows ref struct
		=> throw new InvalidOperationException("Resolver is not a JoinMany");

	/// <summary>
	/// The frozen pipeline's fused fill (design §7.1): writes this resolver's right slot of every row in
	/// <paramref name="accessor" /> with one point lookup per row — the right on a hit (cloned when
	/// <paramref name="cloneOnAdd" />, as the paired walk's add would), the slot's default on a miss — and,
	/// for an inner join, drops the rows without a right (<see cref="IUnsafeValueAccessor.PruneNullSlots{TRightValue}" />).
	/// Returns true when rows were dropped. One call per resolver per execution: the per-row work is the
	/// resolver's own lookups and the slot write, no chain dispatch. Only invoked on resolvers whose
	/// <see cref="SupportsFusedLookup" /> is true — and, for a fused <c>JoinMany</c> (<see cref="IsMany" />,
	/// <see cref="CanFuse" />), the frozen per-left fill: it rents the slots' buffer (pooled when the
	/// <paramref name="disposer" /> is active, and registered with it) sized by <paramref name="sizeHint" />,
	/// the previous execution's total, which it writes back. A <c>JoinOne</c> ignores those three.
	/// </summary>
	internal bool UnsafeFillFusedRows<TAccessor>(ref TAccessor accessor, bool cloneOnAdd, bool shouldPool, ref QueryResultsDisposer disposer, ref int sizeHint)
		where TAccessor : struct, IUnsafeValueAccessor, allows ref struct
		=> throw new InvalidOperationException("Resolver has no fused lookup");

	/// <summary>
	/// The inner narrowing of the frozen pipeline (design §7.1, the eager <c>CountCoreJoined</c> rule):
	/// keeps, in order, the keys that have a right — moving <paramref name="values" /> in lockstep when
	/// given (empty for a count) — and returns the survivor count. <typeparamref name="TKey" /> is the
	/// chain's left key type; the resolver reinterprets it to its own. Only invoked on inner resolvers
	/// whose <see cref="SupportsFusedLookup" /> is true, or fused <c>JoinMany</c>s (a left keeps its row when
	/// its bucket holds a right the store has).
	/// </summary>
	internal int UnsafeNarrowFused<TKey, TValue>(Span<TKey> keys, Span<TValue> values)
		where TKey : notnull, IEquatable<TKey>
		=> throw new InvalidOperationException("Resolver has no fused lookup");
}
public interface IJoinResolver<TLeftKey, TLeftValue> : IJoinResolver
	where TLeftKey : notnull, IEquatable<TLeftKey> {

}

/// <summary>
/// Interface for unified join resolvers that can handle both One and Many joins.
/// </summary>
public interface IJoinResolver<TLeftKey, TLeftValue, TRightValue> : IJoinResolver<TLeftKey, TLeftValue>, ICloner<TRightValue>
	where TLeftKey : notnull, IEquatable<TLeftKey> where TLeftValue : ICacheEquatable<TLeftValue>, ICacheClonable<TLeftValue> {
	static abstract void CloneValue(ref TRightValue value);
}

/// <summary>
/// Interface for Many join resolvers that need keyed container initialization.
/// </summary>
internal interface IJoinManyResolver<TLeftKey, TLeftValue, TInnerValue>
	: IJoinResolver<TLeftKey, TLeftValue, QueryResults<TInnerValue>>
	where TLeftKey : notnull, IEquatable<TLeftKey> where TLeftValue : ICacheEquatable<TLeftValue>, ICacheClonable<TLeftValue> {
	internal void ExecuteReverseMany<TContainer>(ref TContainer container, ReadOnlySpan<TLeftKey> keys)
		where TContainer : struct, IJoinedKeyedResultContainer<TLeftKey, TInnerValue>, allows ref struct;
}

public interface IUnsafeValueAccessor {
	ref TRightValue GetValueRef<TKey, TRightValue>(TKey key) where TKey : IEquatable<TKey>;
	ref TRightValue GetValueRefOrAddDefault<TKey, TRightValue>(TKey key, out bool exists) where  TKey : IEquatable<TKey>;

	ReadOnlySpan<TKey> GetKeys<TKey>() where TKey : IEquatable<TKey>;

	/// <summary>
	/// Inner-join post-walk cleanup: drops result-map entries where THIS accessor's
	/// slot is null/default (i.e., this resolver didn't match the key — either it
	/// never wrote to that slot, or the slot was created earlier by a prior chained
	/// resolver), then narrows <paramref name="candidates"/> to the surviving keys.
	/// Single struct-dispatched pass; zero heap allocation.
	/// </summary>
	internal void RetainNonNullSlots<TKey, TRightValue>(ref ValueSet<TKey, DefaultKeyComparer<TKey>> candidates) where TKey : IEquatable<TKey>;

	/// <summary>
	/// The inner post-walk by KEY instead of by slot: drops the result-map entries whose key
	/// <paramref name="keep"/> rejects, then narrows <paramref name="candidates"/> to the surviving keys. A
	/// struct right value has no null slot to tell a miss by — a default struct is not null — so a struct
	/// right's inner join records the lefts it matched and keeps exactly those rows.
	/// </summary>
	internal void RetainRows<TKey, TKeep>(TKeep keep, ref ValueSet<TKey, DefaultKeyComparer<TKey>> candidates)
		where TKey : IEquatable<TKey>
		where TKeep : struct, IRowKeyPredicate<TKey>;

	/// <summary>
	/// The post-walk of the FIRST inner join of a chain: narrows <paramref name="candidates"/> to the keys of
	/// the result rows and filters nothing. The first inner join creates a row only for a left it matched —
	/// no earlier join left rows behind — so every row it finds survives, whatever the right value's type.
	/// </summary>
	internal void NarrowCandidatesToRows<TKey>(ref ValueSet<TKey, DefaultKeyComparer<TKey>> candidates)
		where TKey : IEquatable<TKey>;

	/// <summary>Drops the rows whose key <paramref name="keep"/> rejects, keeping the order of the rest — <see cref="PruneNullSlots{TRightValue}" /> for a struct right value.</summary>
	internal void PruneRows<TKey, TKeep>(TKeep keep)
		where TKey : IEquatable<TKey>
		where TKeep : struct, IRowKeyPredicate<TKey>;

	/// <summary>
	/// JoinMany analog of <see cref="RetainNonNullSlots"/>: drops result-map entries
	/// where THIS accessor's slot is an empty <see cref="QueryResults{TInnerValue}"/>
	/// (Count == 0 — no rights matched OR filter rejected them all), then narrows
	/// <paramref name="candidates"/> to surviving keys. Used by InnerJoinMany.
	/// </summary>
	internal void RetainNonEmptyManySlots<TKey, TInnerValue>(ref ValueSet<TKey, DefaultKeyComparer<TKey>> candidates) where TKey : IEquatable<TKey>;

	/// <summary>This accessor's slot of the row at <paramref name="index" /> — the rows in <see cref="GetKeys{TKey}" />'s order. The fused JoinOne fill's per-row write.</summary>
	internal ref TRightValue GetSlotAt<TRightValue>(int index);

	/// <summary>Drops the rows whose slot here is null / default (an inner fused join's misses), keeping the order of the rest.</summary>
	internal void PruneNullSlots<TRightValue>();

	/// <summary>Drops the rows whose slot here is an empty <see cref="QueryResults{TInnerValue}" /> (an inner <c>JoinMany</c>'s lefts without a right after the frozen pipeline's post-pass fill), keeping the order of the rest.</summary>
	internal void PruneEmptyManySlots<TInnerValue>();

	/// <summary>
	/// Count-join analog of <see cref="RetainNonEmptyManySlots{TKey,TInnerValue}"/>: drops result-map entries
	/// where THIS accessor's <see cref="int"/> slot is <c>0</c> (no right counted for the left), then narrows
	/// <paramref name="candidates"/> to the surviving keys. Used by <c>InnerCountJoin</c>.
	/// </summary>
	internal void RetainNonZeroCountSlots<TKey>(ref ValueSet<TKey, DefaultKeyComparer<TKey>> candidates) where TKey : IEquatable<TKey>;

	/// <summary>Drops the rows whose <see cref="int"/> slot here is <c>0</c> (an inner count join's lefts without a right in the frozen pipeline), keeping the order of the rest.</summary>
	internal void PruneZeroCountSlots();
}
public interface IUnsafeValueAccessor<TLeftKey> : IUnsafeValueAccessor
	where TLeftKey : IEquatable<TLeftKey> {
	ReadOnlySpan<TLeftKey> Keys { get; }

	ref TRightValue GetValueRef<TRightValue>(TLeftKey key);
	ref TRightValue GetValueRefOrAddDefault<TRightValue>(TLeftKey key, out bool exists);
}

internal static class JoinedKeyPair {
	public static JoinedKeyPair<TJoinedKey, TKey> Create<TJoinedKey, TKey>(TJoinedKey joinedKey, TKey key)
		where TJoinedKey : notnull where TKey : notnull =>
		new(joinedKey, key);

	public static JoinedKeyPair<TJoinedKey, TKey> Create<TJoinedKey, TKey>(TKey key)
		where TJoinedKey : notnull where TKey : notnull =>
		new(default!, key);
}

internal struct JoinedKeyPair<TJoinedKey, TKey> : IEquatable<JoinedKeyPair<TJoinedKey, TKey>>
	where TJoinedKey : notnull
	where TKey : notnull {
	public TJoinedKey JoinedKey;
	public TKey Key;

	public JoinedKeyPair(TJoinedKey joinedKey, TKey key) {
		JoinedKey = joinedKey;
		Key = key;
	}

	// TKey is constrained to notnull only, so Key.Equals(other.Key) binds to object.Equals(object) and
	// boxes the key on every call — measured 24 B per comparison for an int key, on the pair set every
	// JoinMany probes. EqualityComparer<TKey>.Default is a JIT intrinsic: for a TKey implementing
	// IEquatable<TKey> it becomes a direct call to the typed Equals with no box and no dispatch.
	public bool Equals(JoinedKeyPair<TJoinedKey, TKey> other) => EqualityComparer<TKey>.Default.Equals(Key, other.Key);

	public override bool Equals([NotNullWhen(true)] object? obj) =>
		obj is JoinedKeyPair<TJoinedKey, TKey> other && Equals(other);

	public override int GetHashCode() => Key.GetHashCode();

	public static IntoTrait Into = new();

	public static IntoTrait IntoKeyed(TJoinedKey key) => new(key);

	public struct IntoTrait : IInto<TKey, JoinedKeyPair<TJoinedKey, TKey>> {
		private readonly TJoinedKey _key = default!;

		public IntoTrait(TJoinedKey key) {
			_key = key;
		}

		public JoinedKeyPair<TJoinedKey, TKey> Into(TKey from) => new(_key, from);

		public TKey From(JoinedKeyPair<TJoinedKey, TKey> into) => into.Key;
	}
}
