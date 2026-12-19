namespace Prague.Core;

using System.Runtime.CompilerServices;
using System.Text;
using QueryBuilders;

/// <summary>Range index narrowing with the bounds fixed at build time: the range lambda is invoked at replay, as eager.</summary>
public readonly struct RangeNarrower<TKey, TValue, TIndexKey, TQueryBuilder, TArgs> : INarrower<TKey, TValue, TArgs>, IPipelineStepSource<TKey, TValue, TArgs>
	where TKey : notnull, IEquatable<TKey>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
	where TIndexKey : IComparable<TIndexKey>
	where TQueryBuilder : struct, IRangeQueryBuilder<TIndexKey>
	where TArgs : struct {
	private readonly CacheRangeIndex<TKey, TValue, TIndexKey> _index;
	private readonly Func<RangeQueryBuilder<TIndexKey>, TQueryBuilder> _rangeBuilder;

	public RangeNarrower(CacheRangeIndex<TKey, TValue, TIndexKey> index, Func<RangeQueryBuilder<TIndexKey>, TQueryBuilder> rangeBuilder) {
		_index = index;
		_rangeBuilder = rangeBuilder;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Apply<TCore>(ref TCore core, in TArgs args) where TCore : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>, IOrCapable<TKey, TValue, TCore>
		=> core.UseIndexInternal(_index, _rangeBuilder);

	public void Describe(List<NarrowerDescriptor> plan) => plan.Add(NarrowerDescriptor.ForIndex(NarrowerKind.Range, _index, null, _rangeBuilder, false, this));

	// The range lambda runs per execution, as it does in the eager core; the closure is built once.
	IPipelineStep<TKey, TValue, TArgs>? IPipelineStepSource<TKey, TValue, TArgs>.CreatePipelineStep(FrozenOptions options) {
		if (options.IndexSideProbes || !StepBinding.CanHold<TIndexKey>())
			return null;
		var rangeBuilder = _rangeBuilder;
		return RangeStep<TKey, TValue, TIndexKey, TArgs>.Create(_index, _ => {
			rangeBuilder(new RangeQueryBuilder<TIndexKey>()).Deconstruct(out var from, out var to);
			return (from, to);
		});
	}
}

/// <summary>
///   A derived range with fixed bounds: the key set derived for exactly those constant bounds when the member has no
///   range index, as <see cref="KeySetNarrower{TKey,TValue,TArgs}" />, else the range index, as
///   <see cref="RangeNarrower{TKey,TValue,TIndexKey,TQueryBuilder,TArgs}" />. Chosen when the query is built. A range
///   index exists when some call's bounds were not constant; a lambda capturing a variable is one, and the range
///   index reads its bounds per execution where a key set would keep the ones it had at build time.
/// </summary>
public readonly struct DerivedRangeNarrower<TKey, TValue, TIndexKey, TQueryBuilder, TArgs> : INarrower<TKey, TValue, TArgs>, IPipelineStepSource<TKey, TValue, TArgs>
	where TKey : notnull, IEquatable<TKey>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
	where TIndexKey : IComparable<TIndexKey>
	where TQueryBuilder : struct, IRangeQueryBuilder<TIndexKey>
	where TArgs : struct {
	private readonly CacheKeySetIndex<TKey, TValue>? _window;
	private readonly RangeNarrower<TKey, TValue, TIndexKey, TQueryBuilder, TArgs> _range;

	public DerivedRangeNarrower(DerivedRangeIndex<TKey, TValue, TIndexKey> index, Func<RangeQueryBuilder<TIndexKey>, TQueryBuilder> rangeBuilder) {
		_window = index.Range is null ? index.Window : null;
		_range = _window is null ? new(index.Range!, rangeBuilder) : default;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Apply<TCore>(ref TCore core, in TArgs args) where TCore : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>, IOrCapable<TKey, TValue, TCore> {
		if (_window is not null)
			core.UseIndexInternal(_window);
		else
			_range.Apply(ref core, in args);
	}

	public void Describe(List<NarrowerDescriptor> plan) {
		if (_window is not null)
			plan.Add(NarrowerDescriptor.ForIndex(NarrowerKind.KeySet, _window, null, null, false, this));
		else
			_range.Describe(plan);
	}

	IPipelineStep<TKey, TValue, TArgs>? IPipelineStepSource<TKey, TValue, TArgs>.CreatePipelineStep(FrozenOptions options)
		=> _window is not null
			? new KeySetStep<TKey, TValue, TArgs>(_window, options.IndexSideProbes)
			: ((IPipelineStepSource<TKey, TValue, TArgs>)_range).CreatePipelineStep(options);
}

/// <summary>
///   Range index narrowing with bounds taken from the execution arguments. The lambda has the eager
///   <c>(rb, args) =&gt; …</c> shape and the query arguments are passed straight through to the eager
///   args overload, so no adaptor delegate or closure exists on the execution path.
/// </summary>
public readonly struct RangeArgNarrower<TKey, TValue, TIndexKey, TQueryBuilder, TArgs> : INarrower<TKey, TValue, TArgs>, IPipelineStepSource<TKey, TValue, TArgs>
	where TKey : notnull, IEquatable<TKey>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
	where TIndexKey : IComparable<TIndexKey>
	where TQueryBuilder : struct, IRangeQueryBuilder<TIndexKey>
	where TArgs : struct {
	private readonly CacheRangeIndex<TKey, TValue, TIndexKey> _index;
	private readonly Func<RangeQueryBuilder<TIndexKey>, TArgs, TQueryBuilder> _rangeBuilder;

	public RangeArgNarrower(CacheRangeIndex<TKey, TValue, TIndexKey> index, Func<RangeQueryBuilder<TIndexKey>, TArgs, TQueryBuilder> rangeBuilder) {
		_index = index;
		_rangeBuilder = rangeBuilder;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Apply<TCore>(ref TCore core, in TArgs args) where TCore : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>, IOrCapable<TKey, TValue, TCore>
		=> core.UseIndexInternal(_index, _rangeBuilder, args);

	public void Describe(List<NarrowerDescriptor> plan) => plan.Add(NarrowerDescriptor.ForIndex(NarrowerKind.Range, _index, null, _rangeBuilder, true, this));

	IPipelineStep<TKey, TValue, TArgs>? IPipelineStepSource<TKey, TValue, TArgs>.CreatePipelineStep(FrozenOptions options) {
		if (options.IndexSideProbes || !StepBinding.CanHold<TIndexKey>())
			return null;
		var rangeBuilder = _rangeBuilder;
		return RangeStep<TKey, TValue, TIndexKey, TArgs>.Create(_index, args => {
			rangeBuilder(new RangeQueryBuilder<TIndexKey>(), args).Deconstruct(out var from, out var to);
			return (from, to);
		});
	}
}

/// <summary>
///   A range whose bounds are each present or absent, handed to the eager core's range dispatch
///   directly (through the <c>(rb, args) =&gt; args</c> pass-through) instead of through the
///   type-state <see cref="RangeQueryBuilder{TIndexKey}" />, which cannot spell "from and/or to" in
///   one lambda. Both bounds absent is <see cref="IsUnbounded" />: the core has no arm for
///   <c>(None, None)</c> (it throws <see cref="System.Diagnostics.UnreachableException" />), so the
///   optional-range narrowers never hand it one — they skip the core call, which is exactly what an
///   eager query that never called the range index does (<c>_first</c> untouched).
/// </summary>
public readonly struct OptionalRange<TIndexKey> : IRangeQueryBuilder<TIndexKey> where TIndexKey : IComparable<TIndexKey> {
	// Cached pass-through: the core's args overload builds the range from (rb, args); here args IS the range.
	internal static readonly Func<RangeQueryBuilder<TIndexKey>, OptionalRange<TIndexKey>, OptionalRange<TIndexKey>> PassThrough = static (_, range) => range;

	private readonly RangeValue<TIndexKey> _from;
	private readonly RangeValue<TIndexKey> _to;

	public OptionalRange(RangeValue<TIndexKey> from, RangeValue<TIndexKey> to) {
		_from = from;
		_to = to;
	}

	public bool IsUnbounded => _from.Type == RangeValueType.None && _to.Type == RangeValueType.None;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static RangeValue<TIndexKey> Bound(bool present, TIndexKey value, bool inclusive)
		=> present ? new(inclusive ? RangeValueType.ThanOrEqual : RangeValueType.Than, value) : default;

	public void Deconstruct(out RangeValue<TIndexKey> g, out RangeValue<TIndexKey> l) => (g, l) = (_from, _to);

	public override string ToString() {
		var sb = new StringBuilder();
		sb.Append(_from.Type == RangeValueType.ThanOrEqual ? '[' : '(');
		if (_from.Type == RangeValueType.None) sb.Append("-inf"); else sb.Append(_from.Value);
		sb.Append(", ");
		if (_to.Type == RangeValueType.None) sb.Append("+inf"); else sb.Append(_to.Value);
		return sb.Append(_to.Type == RangeValueType.ThanOrEqual ? ']' : ')').ToString();
	}
}

/// <summary>Optional-bounds range narrowing with the bounds fixed at build time; an unbounded range is a recorded no-op.</summary>
public readonly struct RangeOptionalNarrower<TKey, TValue, TIndexKey, TArgs> : INarrower<TKey, TValue, TArgs>, IPipelineStepSource<TKey, TValue, TArgs>
	where TKey : notnull, IEquatable<TKey>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
	where TIndexKey : IComparable<TIndexKey>
	where TArgs : struct {
	private readonly CacheRangeIndex<TKey, TValue, TIndexKey> _index;
	private readonly OptionalRange<TIndexKey> _range;

	public RangeOptionalNarrower(CacheRangeIndex<TKey, TValue, TIndexKey> index, in OptionalRange<TIndexKey> range) {
		_index = index;
		_range = range;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Apply<TCore>(ref TCore core, in TArgs args) where TCore : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>, IOrCapable<TKey, TValue, TCore> {
		if (!_range.IsUnbounded)
			core.UseIndexInternal(_index, OptionalRange<TIndexKey>.PassThrough, _range);
	}

	public void Describe(List<NarrowerDescriptor> plan) => plan.Add(NarrowerDescriptor.ForIndex(NarrowerKind.Range, _index, _range, null, false, this));

	IPipelineStep<TKey, TValue, TArgs>? IPipelineStepSource<TKey, TValue, TArgs>.CreatePipelineStep(FrozenOptions options) {
		if (options.IndexSideProbes || !StepBinding.CanHold<TIndexKey>())
			return null;
		_range.Deconstruct(out var from, out var to);
		var bounds = (from, to);
		return RangeStep<TKey, TValue, TIndexKey, TArgs>.Create(_index, _ => bounds);
	}
}

/// <summary>
///   Optional-bounds range narrowing over a value-type key, each bound selected from the execution
///   arguments as a <see cref="Nullable{T}" /> (<c>null</c> = open side). Two delegate calls per
///   execution; both <c>null</c> skips the core (see <see cref="OptionalRange{TIndexKey}" />).
/// </summary>
public readonly struct RangeOptionalArgNarrower<TKey, TValue, TIndexKey, TArgs> : INarrower<TKey, TValue, TArgs>, IPipelineStepSource<TKey, TValue, TArgs>
	where TKey : notnull, IEquatable<TKey>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
	where TIndexKey : struct, IComparable<TIndexKey>
	where TArgs : struct {
	private readonly CacheRangeIndex<TKey, TValue, TIndexKey> _index;
	private readonly Func<TArgs, TIndexKey?> _from;
	private readonly Func<TArgs, TIndexKey?> _to;
	private readonly bool _fromInclusive;
	private readonly bool _toInclusive;

	public RangeOptionalArgNarrower(CacheRangeIndex<TKey, TValue, TIndexKey> index, Func<TArgs, TIndexKey?> from, Func<TArgs, TIndexKey?> to, bool fromInclusive, bool toInclusive) {
		_index = index;
		_from = from;
		_to = to;
		_fromInclusive = fromInclusive;
		_toInclusive = toInclusive;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Apply<TCore>(ref TCore core, in TArgs args) where TCore : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>, IOrCapable<TKey, TValue, TCore> {
		var from = _from(args);
		var to = _to(args);
		if (!from.HasValue && !to.HasValue)
			return;
		core.UseIndexInternal(_index, OptionalRange<TIndexKey>.PassThrough,
			new OptionalRange<TIndexKey>(OptionalRange<TIndexKey>.Bound(from.HasValue, from.GetValueOrDefault(), _fromInclusive), OptionalRange<TIndexKey>.Bound(to.HasValue, to.GetValueOrDefault(), _toInclusive)));
	}

	public void Describe(List<NarrowerDescriptor> plan) => plan.Add(NarrowerDescriptor.ForIndex(NarrowerKind.Range, _index, null, _from, true, this));

	IPipelineStep<TKey, TValue, TArgs>? IPipelineStepSource<TKey, TValue, TArgs>.CreatePipelineStep(FrozenOptions options) {
		if (options.IndexSideProbes || !StepBinding.CanHold<TIndexKey>())
			return null;
		var (fromSelector, toSelector, fromInclusive, toInclusive) = (_from, _to, _fromInclusive, _toInclusive);
		return RangeStep<TKey, TValue, TIndexKey, TArgs>.Create(_index, args => {
			var from = fromSelector(args);
			var to = toSelector(args);
			return (OptionalRange<TIndexKey>.Bound(from.HasValue, from.GetValueOrDefault(), fromInclusive), OptionalRange<TIndexKey>.Bound(to.HasValue, to.GetValueOrDefault(), toInclusive));
		});
	}
}

/// <summary>The reference-type-key twin of <see cref="RangeOptionalArgNarrower{TKey,TValue,TIndexKey,TArgs}" />: a <c>null</c> reference is the open side.</summary>
public readonly struct RangeOptionalRefArgNarrower<TKey, TValue, TIndexKey, TArgs> : INarrower<TKey, TValue, TArgs>, IPipelineStepSource<TKey, TValue, TArgs>
	where TKey : notnull, IEquatable<TKey>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
	where TIndexKey : class, IComparable<TIndexKey>
	where TArgs : struct {
	private readonly CacheRangeIndex<TKey, TValue, TIndexKey> _index;
	private readonly Func<TArgs, TIndexKey?> _from;
	private readonly Func<TArgs, TIndexKey?> _to;
	private readonly bool _fromInclusive;
	private readonly bool _toInclusive;

	public RangeOptionalRefArgNarrower(CacheRangeIndex<TKey, TValue, TIndexKey> index, Func<TArgs, TIndexKey?> from, Func<TArgs, TIndexKey?> to, bool fromInclusive, bool toInclusive) {
		_index = index;
		_from = from;
		_to = to;
		_fromInclusive = fromInclusive;
		_toInclusive = toInclusive;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Apply<TCore>(ref TCore core, in TArgs args) where TCore : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>, IOrCapable<TKey, TValue, TCore> {
		var from = _from(args);
		var to = _to(args);
		if (from is null && to is null)
			return;
		core.UseIndexInternal(_index, OptionalRange<TIndexKey>.PassThrough,
			new OptionalRange<TIndexKey>(OptionalRange<TIndexKey>.Bound(from is not null, from!, _fromInclusive), OptionalRange<TIndexKey>.Bound(to is not null, to!, _toInclusive)));
	}

	public void Describe(List<NarrowerDescriptor> plan) => plan.Add(NarrowerDescriptor.ForIndex(NarrowerKind.Range, _index, null, _from, true, this));

	IPipelineStep<TKey, TValue, TArgs>? IPipelineStepSource<TKey, TValue, TArgs>.CreatePipelineStep(FrozenOptions options) {
		if (options.IndexSideProbes)
			return null;
		var (fromSelector, toSelector, fromInclusive, toInclusive) = (_from, _to, _fromInclusive, _toInclusive);
		return RangeStep<TKey, TValue, TIndexKey, TArgs>.Create(_index, args => {
			var from = fromSelector(args);
			var to = toSelector(args);
			return (OptionalRange<TIndexKey>.Bound(from is not null, from!, fromInclusive), OptionalRange<TIndexKey>.Bound(to is not null, to!, toInclusive));
		});
	}
}
