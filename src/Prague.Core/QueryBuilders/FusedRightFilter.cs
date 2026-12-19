namespace Prague.Core;

using System.Diagnostics;
using System.Runtime.CompilerServices;
using Collections;

/// <summary>
///   A join's filter callback compiled at build into tests on one right (design §7.1): the index narrowings it made,
///   then its composed <c>Where</c> predicate. A narrowing intersects the pair set with the rights its index holds;
///   testing one right against the same index answers the same question for that pair. The tests that need only
///   the right's key run before the right is fetched, as the eager narrowing runs before its paired read, so a right
///   they reject is never fetched: the first list or unique equality against what it bound once per execution
///   (<see cref="Bind" />, a bucket or an entity key), the other key tests per right. The tests that need the value
///   (a range, a value-side <c>In</c>) and the predicate run on the fetched right.
/// </summary>
internal sealed class FusedRightFilter<TKey, TValue>
	where TKey : notnull, IEquatable<TKey>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
	private readonly FusedRightCheck<TKey, TValue>? _bound;
	private readonly FusedRightCheck<TKey, TValue>[] _keyChecks;
	private readonly FusedRightCheck<TKey, TValue>[] _valueChecks;
	private readonly Predicate<TValue>? _predicate;
	// A recorded prepared callback that reads the arguments: its checks and predicate bind per execution.
	private readonly FusedArgChecks<TKey, TValue>? _args;

	private FusedRightFilter(FusedRightCheck<TKey, TValue>? bound, FusedRightCheck<TKey, TValue>[] keyChecks,
		FusedRightCheck<TKey, TValue>[] valueChecks, Predicate<TValue>? predicate, FusedArgChecks<TKey, TValue>? args = null) {
		_bound = bound;
		_keyChecks = keyChecks;
		_valueChecks = valueChecks;
		_predicate = predicate;
		_args = args;
	}

	/// <summary>The filter for a recorded prepared callback that reads the arguments.</summary>
	internal static FusedRightFilter<TKey, TValue> ForArgs(FusedArgChecks<TKey, TValue> args) => new(null, [], [], null, args);

	/// <summary>The argument part, or null for a callback compiled from constants.</summary>
	internal FusedArgChecks<TKey, TValue>? Args => _args;

	/// <summary>The filter for what a probe recorded, or null when the callback configured nothing.</summary>
	internal static FusedRightFilter<TKey, TValue>? Create(FusedRightCheck<TKey, TValue>? last, Predicate<TValue>? predicate) {
		if (last is null)
			return predicate is null ? null : new(null, [], [], predicate);
		var checks = new List<FusedRightCheck<TKey, TValue>>();
		for (var check = last; check is not null; check = check.Previous)
			checks.Add(check);
		// Declaration order: the probe links each check to the one before it. All of them must pass, so the split
		// by side changes no answer.
		checks.Reverse();
		FusedRightCheck<TKey, TValue>? bound = null;
		var keyChecks = new List<FusedRightCheck<TKey, TValue>>();
		var valueChecks = new List<FusedRightCheck<TKey, TValue>>();
		foreach (var check in checks) {
			if (bound is null && check.CanBind)
				bound = check;
			else if (check.NeedsValue)
				valueChecks.Add(check);
			else
				keyChecks.Add(check);
		}
		return new(bound, keyChecks.ToArray(), valueChecks.ToArray(), predicate);
	}

	internal int CheckCount => (_bound is null ? 0 : 1) + _keyChecks.Length + _valueChecks.Length + (_args is { HasSteps: true } ? 1 : 0);

	/// <summary>
	///   A filter without index checks as its bare predicate (one delegate call per right, no hop through the filter),
	///   anything else as itself.
	/// </summary>
	internal static (Predicate<TValue>? Predicate, FusedRightFilter<TKey, TValue>? Filter) Split(FusedRightFilter<TKey, TValue>? filter)
		=> filter is { CheckCount: 0, _args: null } ? (filter._predicate, null) : (null, filter);

	/// <summary>True when some test needs the fetched right; without one, a right the key tests admit needs no read.</summary>
	internal bool TestsValue => _valueChecks.Length != 0 || _predicate is not null || _args is { TestsValue: true };

	/// <summary>
	///   One execution's lookups and predicate, into a binding on the executing thread's stack: the filter is shared
	///   across threads. A recorded prepared callback binds the execution's arguments here.
	/// </summary>
	internal void Bind(ref FusedBinding binding) {
		_bound?.Bind(ref binding.Bound);
		binding.Predicate = _predicate;
		_args?.Bind(ref binding);
	}

	/// <summary>The tests on the right's key, before it is fetched.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal bool MatchesKey(TKey key, in FusedBinding binding) {
		if (_bound is not null && !_bound.MatchesBound(key, in binding.Bound))
			return false;
		var checks = _keyChecks;
		for (var i = 0; i < checks.Length; i++)
			if (!checks[i].Matches(key, default!))
				return false;
		return _args is null || _args.MatchesKey(key, in binding);
	}

	/// <summary>The tests on the fetched right, after <see cref="MatchesKey" />; the predicate is this execution's.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal bool MatchesValue(TKey key, TValue value, in FusedBinding binding) {
		var checks = _valueChecks;
		for (var i = 0; i < checks.Length; i++)
			if (!checks[i].Matches(key, value))
				return false;
		if (_args is not null && !_args.MatchesValue(key, value, in binding))
			return false;
		return binding.Predicate is null || Unsafe.As<Predicate<TValue>>(binding.Predicate)(value);
	}
}

/// <summary>
///   One index narrowing of a join's filter callback, as a test on one right. Immutable, built once by the probe and
///   shared by every thread executing the query; <see cref="Previous" /> chains a callback's checks so a copied
///   builder keeps exactly the checks it made.
/// </summary>
internal abstract class FusedRightCheck<TKey, TValue>
	where TKey : notnull, IEquatable<TKey>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
	internal FusedRightCheck<TKey, TValue>? Previous { get; init; }

	/// <summary>False for a test that reads only the key: it runs before the right is fetched, and <see cref="Matches" /> gets no value.</summary>
	internal virtual bool NeedsValue => false;

	/// <summary>True for a test that looks its index up once per execution (<see cref="Bind" />) rather than once per right.</summary>
	internal virtual bool CanBind => false;

	internal virtual void Bind(ref StepBinding binding) { }

	internal virtual bool MatchesBound(TKey key, in StepBinding binding) => throw new UnreachableException();

	internal abstract bool Matches(TKey key, TValue value);
}

/// <summary>
///   Unique-index equality, key-side as <see cref="UniqueEqStep{TKey,TValue,TIndexKey,TArgs}" />: the index read is what the
///   eager step reads. Bound, the entity key is read once per execution; unbound (a second equality), once per right.
/// </summary>
internal sealed class FusedUniqueEqCheck<TKey, TValue, TIndexKey> : FusedRightCheck<TKey, TValue>
	where TKey : notnull, IEquatable<TKey>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
	where TIndexKey : notnull {
	private readonly CacheKeyValueIndex<TKey, TValue, TIndexKey> _index;
	private readonly TIndexKey _value;

	internal FusedUniqueEqCheck(CacheKeyValueIndex<TKey, TValue, TIndexKey> index, TIndexKey value) {
		_index = index;
		_value = value;
	}

	internal override bool CanBind => StepBinding.CanHold<TKey>();

	internal override void Bind(ref StepBinding binding) {
		binding.Int0 = _index.TryGetValue(_value, out var entityKey) ? 1 : 0;
		if (binding.Int0 != 0)
			binding.Write(0, entityKey);
	}

	internal override bool MatchesBound(TKey key, in StepBinding binding) => binding.Int0 != 0 && binding.Read<TKey>(0).Equals(key);

	internal override bool Matches(TKey key, TValue value) => _index.TryGetValue(_value, out var entityKey) && entityKey.Equals(key);
}

/// <summary>Unique-index membership in a non-empty span (an empty one is <see cref="FusedRejectAllCheck{TKey,TValue}" />).</summary>
internal sealed class FusedUniqueInCheck<TKey, TValue, TIndexKey> : FusedRightCheck<TKey, TValue>
	where TKey : notnull, IEquatable<TKey>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
	where TIndexKey : notnull {
	private readonly CacheKeyValueIndex<TKey, TValue, TIndexKey> _index;
	private readonly TIndexKey[] _values;

	internal FusedUniqueInCheck(CacheKeyValueIndex<TKey, TValue, TIndexKey> index, TIndexKey[] values) {
		_index = index;
		_values = values;
	}

	internal override bool Matches(TKey key, TValue value) {
		var values = _values;
		for (var i = 0; i < values.Length; i++)
			if (_index.TryGetValue(values[i], out var entityKey) && entityKey.Equals(key))
				return true;
		return false;
	}
}

/// <summary>
///   List-index equality. Bound: the bucket is looked up once per execution, as <see cref="ListEqStep{TKey,TValue,TIndexKey,TArgs}" />
///   binds it, and each right key is a <c>Contains</c> on it, before the right is fetched; a bucket created after the
///   build is found by the next execution. Unbound (a second equality): value-side through the scalar selector, or
///   key-side per right for a collection-backed or optional index, which has no scalar selector.
/// </summary>
internal sealed class FusedListEqCheck<TKey, TValue, TIndexKey> : FusedRightCheck<TKey, TValue>
	where TKey : notnull, IEquatable<TKey>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
	where TIndexKey : notnull {
	private readonly CacheKeyValueListIndex<TKey, TValue, TIndexKey> _index;
	private readonly TIndexKey _value;
	// Value-side: the selector and comparer held, not read per right (for a reference-type key the comparer
	// would otherwise be a generic-dictionary lookup on every call); null for the key side.
	private readonly Func<TKey, TValue, TIndexKey>? _selector;
	private readonly EqualityComparer<TIndexKey> _comparer = EqualityComparer<TIndexKey>.Default;

	internal FusedListEqCheck(CacheKeyValueListIndex<TKey, TValue, TIndexKey> index, TIndexKey value) {
		_index = index;
		_value = value;
		_selector = index.HasKeySelector ? index.KeySelector : null;
	}

	internal override bool NeedsValue => _selector is not null;

	internal override bool CanBind => true;

	internal override void Bind(ref StepBinding binding) => binding.Ref1 = _index.TryGetBucket(_value, out var bucket) ? bucket : null;

	internal override bool MatchesBound(TKey key, in StepBinding binding)
		=> Unsafe.As<PooledSet<TKey, DefaultKeyComparer<TKey>>?>(binding.Ref1) is { } bucket && bucket.Contains(key);

	internal override bool Matches(TKey key, TValue value)
		=> _selector is not null
			? _comparer.Equals(_selector(key, value), _value)
			: _index.TryGetBucket(_value, out var bucket) && bucket.Contains(key);
}

/// <summary>List-index membership in a non-empty span (an empty one narrows nothing and records no check).</summary>
internal sealed class FusedListInCheck<TKey, TValue, TIndexKey> : FusedRightCheck<TKey, TValue>
	where TKey : notnull, IEquatable<TKey>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
	where TIndexKey : notnull {
	private readonly CacheKeyValueListIndex<TKey, TValue, TIndexKey> _index;
	private readonly TIndexKey[] _values;
	// As FusedListEqCheck: held at build, null for the key side.
	private readonly Func<TKey, TValue, TIndexKey>? _selector;
	private readonly EqualityComparer<TIndexKey> _comparer = EqualityComparer<TIndexKey>.Default;

	internal FusedListInCheck(CacheKeyValueListIndex<TKey, TValue, TIndexKey> index, TIndexKey[] values) {
		_index = index;
		_values = values;
		_selector = index.HasKeySelector ? index.KeySelector : null;
	}

	internal override bool NeedsValue => _selector is not null;

	internal override bool Matches(TKey key, TValue value) {
		var values = _values;
		if (_selector is not null) {
			var actual = _selector(key, value);
			for (var i = 0; i < values.Length; i++)
				if (_comparer.Equals(actual, values[i]))
					return true;
			return false;
		}

		for (var i = 0; i < values.Length; i++)
			if (_index.TryGetBucket(values[i], out var bucket) && bucket.Contains(key))
				return true;
		return false;
	}
}

/// <summary>A range: the pipeline's own <see cref="RangeStep{TKey,TValue,TIndexKey,TArgs}" /> probe over bounds bound once at build.</summary>
internal sealed class FusedRangeCheck<TKey, TValue, TIndexKey> : FusedRightCheck<TKey, TValue>
	where TKey : notnull, IEquatable<TKey>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
	where TIndexKey : IComparable<TIndexKey> {
	private readonly RangeStep<TKey, TValue, TIndexKey, NoArgs> _step;
	private StepBinding _binding;

	private FusedRangeCheck(RangeStep<TKey, TValue, TIndexKey, NoArgs> step) => _step = step;

	/// <summary>The check, or null when the bounds are both open (the eager read throws on them) or the binding cannot hold the key.</summary>
	internal static FusedRangeCheck<TKey, TValue, TIndexKey>? TryCreate(CacheRangeIndex<TKey, TValue, TIndexKey> index, RangeValue<TIndexKey> from, RangeValue<TIndexKey> to,
		FusedRightCheck<TKey, TValue>? previous) {
		if (!StepBinding.CanHold<TIndexKey>())
			return null;
		var check = new FusedRangeCheck<TKey, TValue, TIndexKey>(RangeStep<TKey, TValue, TIndexKey, NoArgs>.Create(index, _ => (from, to))) { Previous = previous };
		return check._step.Bind(default, ref check._binding) == StepActivation.Active ? check : null;
	}

	internal override bool NeedsValue => true;

	internal override bool Matches(TKey key, TValue value) => _step.ProbeValue(key, value, in _binding);
}

/// <summary>A key set: membership of the right's key, as the eager narrowing reads the set, before the right is fetched.</summary>
internal sealed class FusedKeySetCheck<TKey, TValue> : FusedRightCheck<TKey, TValue>
	where TKey : notnull, IEquatable<TKey>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
	private readonly CacheKeySetIndex<TKey, TValue> _index;

	internal FusedKeySetCheck(CacheKeySetIndex<TKey, TValue> index) => _index = index;

	internal override bool Matches(TKey key, TValue value) => _index.Contains(key);
}

/// <summary>Updated after (and until): the pipeline's <see cref="LastUpdatedStep{TKey,TValue,TArgs}" /> key probe, bounds bound at build.</summary>
internal sealed class FusedLastUpdatedCheck<TKey, TValue> : FusedRightCheck<TKey, TValue>
	where TKey : notnull, IEquatable<TKey>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
	private readonly LastUpdatedStep<TKey, TValue, NoArgs> _step;
	private StepBinding _binding;

	internal FusedLastUpdatedCheck(LastUpdatedStep<TKey, TValue, NoArgs> step) {
		_step = step;
		_step.Bind(default, ref _binding);
	}

	internal override bool Matches(TKey key, TValue value) => _step.ProbeKey(key, in _binding);
}

/// <summary>An empty unique <c>In</c>: the eager read clears the pair set, so no right passes.</summary>
internal sealed class FusedRejectAllCheck<TKey, TValue> : FusedRightCheck<TKey, TValue>
	where TKey : notnull, IEquatable<TKey>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
	internal override bool Matches(TKey key, TValue value) => false;
}

/// <summary>
///   Whether a fused fill tests the right it fetched, fixed per instantiation: <see cref="UnfilteredRights" /> for a
///   join without a filter callback (the test folds away), <see cref="FilteredRights" /> for one whose callback the
///   build probe compiled. The markers are non-generic on purpose: a marker over the document type would be shared
///   code for a class document, and its static member a generic-dictionary lookup on every row.
/// </summary>
internal interface IFusedRightMode {
	static abstract bool IsFiltered { get; }
}

internal readonly struct UnfilteredRights : IFusedRightMode {
	public static bool IsFiltered => false;
}

internal readonly struct FilteredRights : IFusedRightMode {
	public static bool IsFiltered => true;
}
