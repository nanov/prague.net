namespace Prague.Core;

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

/// <summary>
///   One execution's state for a fused join filter, on the executing thread's stack: the first equality's lookup
///   (<see cref="Bound" />), the predicate this execution tests rights with — the filter's own for a constant callback,
///   one bound to the arguments for a recorded prepared <c>Where</c>-only one — and, for a recorded one with steps or
///   branches, the frame the pipeline bound them into. Small on purpose: every fused fill zeroes one, filtered or not.
///   The filter itself is shared by every thread executing the query.
/// </summary>
internal struct FusedBinding {
	internal StepBinding Bound;
	// A Predicate<TRightValue>; object so the binding stays one type for every right value.
	internal object? Predicate;
	// A FusedArgFrame<TArgs> (FusedArgFramePool<TArgs>), null without argument steps or branches.
	internal object? Args;
	// A step bound to "no rows" (an empty unique In): no right passes this execution.
	internal bool Empty;
}

/// <summary>
///   One execution of a fused argument callback with steps or branches: what the pipeline's own binder bound (every
///   step's binding, the taken arms' filters), split into the key-side and value-side probes, and the arguments the
///   per-row <c>Where</c>s read. Pooled per thread (<see cref="FusedArgFramePool{TArgs}" />), never shared.
/// </summary>
internal sealed class FusedArgFrame<TArgs>
	where TArgs : struct {
	internal StepBindings Bindings;
	internal StepIndices KeyProbes;
	internal StepIndices ValueProbes;
	internal StepIndices Filters;
	internal int KeyProbeCount;
	internal int ValueProbeCount;
	internal int FilterCount;
	internal TArgs Args;
	// Releases what a step rented when it bound (a projected In's buffer), when the execution ends.
	internal IFusedFrameOwner<TArgs>? Owner;

	internal void Clear() {
		Bindings = default;
		KeyProbeCount = ValueProbeCount = FilterCount = 0;
		Args = default;
		Owner = null;
	}
}

internal interface IFusedFrameOwner<TArgs>
	where TArgs : struct {
	void Release(FusedArgFrame<TArgs> frame);
}

/// <summary>
///   <see cref="FusedArgFrame{TArgs}" />s per thread, rented for one execution and handed back when its
///   <see cref="PreparedJoinArgs{TArgs}" /> scope ends — the <see cref="ArgPredicatePool{TValue,TArgs}" /> pattern, so a
///   fused argument callback allocates nothing per execution once warm.
/// </summary>
internal sealed class FusedArgFramePool<TArgs> : IPreparedJoinRelease
	where TArgs : struct {
	internal static readonly FusedArgFramePool<TArgs> Instance = new();

	[ThreadStatic] private static FusedArgFrame<TArgs>?[]? _frames;
	[ThreadStatic] private static int _depth;

	private FusedArgFramePool() { }

	internal static int Mark() => _depth;

	/// <summary>A cleared frame, valid until the enclosing <see cref="Reset" />.</summary>
	internal static FusedArgFrame<TArgs> Rent() {
		var frames = _frames;
		var depth = _depth;
		if (frames is null || depth == frames.Length) {
			Array.Resize(ref _frames, Math.Max(4, depth * 2));
			frames = _frames;
		}

		var frame = frames[depth] ??= new FusedArgFrame<TArgs>();
		_depth = depth + 1;
		return frame;
	}

	internal static void Reset(int mark) {
		var frames = _frames;
		for (var i = _depth - 1; i >= mark; i--) {
			var frame = frames![i]!;
			frame.Owner?.Release(frame);
			// Cleared on the way back: a frame holds references (buckets, spans, arguments) a later execution must not see.
			frame.Clear();
		}

		if (mark < _depth)
			_depth = mark;
	}

	bool IPreparedJoinRelease.NeedsArgs => true;

	void IPreparedJoinRelease.Release(int mark) => Reset(mark);
}

/// <summary>
///   The part of a fused join filter that reads the query arguments: a recorded prepared callback compiled at build
///   and bound per execution. Non-generic over the arguments so <see cref="FusedRightFilter{TKey,TValue}" /> and the
///   resolvers stay as they are.
/// </summary>
internal abstract class FusedArgChecks<TKey, TValue>
	where TKey : notnull, IEquatable<TKey>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
	/// <summary>True when a test needs the fetched right: a value-side step, an <c>Or</c> or a <c>Where</c>.</summary>
	internal abstract bool TestsValue { get; }

	/// <summary>True when the callback narrows by an index or branches, not only by <c>Where</c>s.</summary>
	internal abstract bool HasSteps { get; }

	/// <summary>Binds this execution's arguments into the caller's binding.</summary>
	internal abstract void Bind(ref FusedBinding binding);

	/// <summary>This execution's predicate alone, for a <c>JoinOne</c> that fuses only a <c>Where</c>-only callback.</summary>
	internal abstract Predicate<TValue>? BindPredicate();

	internal abstract bool MatchesKey(TKey key, in FusedBinding binding);

	internal abstract bool MatchesValue(TKey key, TValue value, in FusedBinding binding);
}

/// <summary>
///   <see cref="FusedArgChecks{TKey,TValue}" /> over the query's arguments, in one of two forms fixed at build:
///   <list type="bullet">
///     <item>
///       <c>Where</c>s only: one composed <see cref="ArgFilter{TValue,TArgs}" />, bound per execution into a predicate
///       rented from <see cref="ArgPredicatePool{TValue,TArgs}" /> — the form a <c>JoinOne</c> fuses.
///     </item>
///     <item>
///       Steps or branches: the main chain's own pipeline, planned over the callback's narrowers
///       (<see cref="PipelinePlanner{TKey,TValue,TArgs}" />, probe-only: nothing seeds) and bound per execution by the
///       pipeline's own binder — arms chosen, <c>Or</c>s bound, steps looked up — into a frame on the stack, kept for
///       the execution in a pooled <see cref="FusedArgFrame{TArgs}" />. Each right then runs the pipeline's probes,
///       the top-level <c>Where</c>s and the taken arms' <c>Where</c>s, in that order, with the frame's arguments.
///     </item>
///   </list>
///   The arguments come from <see cref="PreparedJoinArgs{TArgs}" />, which every execution of a plan holding a recorded
///   filter binds.
/// </summary>
internal sealed class FusedArgChecks<TKey, TValue, TArgs> : FusedArgChecks<TKey, TValue>, IPreparedJoinRelease, IFusedFrameOwner<TArgs>
	where TKey : notnull, IEquatable<TKey>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
	where TArgs : struct {
	// The Where-only form.
	private readonly ArgFilter<TValue, TArgs>? _filter;

	// The planned form.
	private readonly PipelineCore<TKey, TValue, TArgs> _core;
	private readonly IPipelineStep<TKey, TValue, TArgs>[] _steps = [];
	// The Or steps by index, null elsewhere: which value probe is an Or is known at build, not asked per row.
	private readonly OrStep<TKey, TValue, TArgs>?[] _ors = [];
	private readonly FilterStep<TValue, TArgs>[] _filters = [];
	private readonly FilterStep<TValue, TArgs>[] _branchFilters = [];
	private readonly bool _planned;
	private readonly bool _testsValue;
	private readonly bool _needsRelease;

	private FusedArgChecks(ArgFilter<TValue, TArgs> filter) {
		_filter = filter;
		_testsValue = true;
	}

	private FusedArgChecks(PipelineCore<TKey, TValue, TArgs> core, IPipelineStep<TKey, TValue, TArgs>[] steps, FilterStep<TValue, TArgs>[] filters,
		FilterStep<TValue, TArgs>[] branchFilters) {
		_core = core;
		_steps = steps;
		_filters = filters;
		_branchFilters = branchFilters;
		_planned = true;
		_testsValue = filters.Length != 0 || branchFilters.Length != 0;
		_ors = new OrStep<TKey, TValue, TArgs>?[steps.Length];
		for (var i = 0; i < steps.Length; i++) {
			_testsValue |= steps[i].Side == ProbeSide.Value;
			_needsRelease |= steps[i].NeedsRelease;
			_ors[i] = steps[i] as OrStep<TKey, TValue, TArgs>;
		}
	}

	/// <summary>
	///   The checks for a recorded chain's descriptors, or null when the pipeline planner refuses them (the shapes the
	///   main chain replays too: more than <see cref="PipelineLimits.MaxSteps" /> steps, an <c>Or</c> past its limits,
	///   a marking step not first in an <c>Or</c> branch, a narrowing without a step).
	/// </summary>
	internal static FusedArgChecks<TKey, TValue, TArgs>? TryCreate(InMemoryDataCache<TKey, TValue> cache, IReadOnlyList<NarrowerDescriptor> narrowers) {
		var flat = true;
		var filters = new List<FilterStep<TValue, TArgs>>();
		var composed = new List<ArgFilter<TValue, TArgs>>();
		foreach (var d in narrowers) {
			switch (d.Kind) {
				case NarrowerKind.Filter when d.Filter is Predicate<TValue> constant:
					filters.Add(new FilterStep<TValue, TArgs>(constant));
					composed.Add((v, in _) => constant(v));
					continue;
				case NarrowerKind.FilterArg when d.Filter is ArgFilter<TValue, TArgs> arg:
					filters.Add(new FilterStep<TValue, TArgs>(arg));
					composed.Add(arg);
					continue;
				default:
					flat = false;
					break;
			}
		}

		if (flat)
			return composed.Count == 0 ? null : new FusedArgChecks<TKey, TValue, TArgs>(Compose(composed));

		var options = FrozenOptions.Default;
		if (!PipelinePlanner<TKey, TValue, TArgs>.TryPlan(cache, narrowers, options, out var steps, out var tree, out var branchFilters, probeOnly: true))
			return null;
		var plan = new PipelinePlan<TKey, TValue, TArgs>(steps, filters.Count, false, false, PipelineSort.None, 0, tree: tree, branchFilters: branchFilters.Length);
		var core = new PipelineCore<TKey, TValue, TArgs>(cache, steps, filters.ToArray(), null, plan, branchFilters);
		return new FusedArgChecks<TKey, TValue, TArgs>(core, steps, filters.ToArray(), branchFilters);
	}

	// The callback's Wheres as one delegate, in declaration order, composed once at build.
	private static ArgFilter<TValue, TArgs> Compose(List<ArgFilter<TValue, TArgs>> filters) {
		if (filters.Count == 1)
			return filters[0];
		var all = filters.ToArray();
		return (v, in a) => {
			foreach (var filter in all)
				if (!filter(v, in a))
					return false;
			return true;
		};
	}

	internal override bool TestsValue => _testsValue;

	internal override bool HasSteps => _planned;

	bool IPreparedJoinRelease.NeedsArgs => true;

	void IPreparedJoinRelease.Release(int mark) => ArgPredicatePool<TValue, TArgs>.Reset(mark);

	void IFusedFrameOwner<TArgs>.Release(FusedArgFrame<TArgs> frame) {
		if (!_needsRelease)
			return;
		var steps = _steps;
		for (var i = 0; i < steps.Length; i++)
			steps[i].Release(ref frame.Bindings[i]);
	}

	internal override void Bind(ref FusedBinding binding) {
		var args = Args();
		if (!_planned) {
			binding.Predicate = Rent(in args);
			return;
		}

		BindPlanned(ref binding, in args);
	}

	// The pipeline's own binder, into a frame on the stack, then what the per-right tests need kept for the execution.
	[SkipLocalsInit]
	private void BindPlanned(ref FusedBinding binding, in TArgs args) {
		var stack = new PipelineFrame<TKey>(default);
		bool bound;
		try {
			bound = _core.BindProbes(in args, ref stack);
		} catch {
			// A selector threw mid-bind: what bound before it goes back to its pool, as the main chain's finally does.
			_core.Release(ref stack);
			throw;
		}

		if (!bound) {
			// A step bound to "no rows": nothing passes. What bound before it is released now.
			_core.Release(ref stack);
			binding.Empty = true;
			return;
		}

		PreparedJoinArgs<TArgs>.Defer(FusedArgFramePool<TArgs>.Instance, FusedArgFramePool<TArgs>.Mark());
		var frame = FusedArgFramePool<TArgs>.Rent();
		frame.Bindings = stack.Bindings;
		frame.Args = args;
		frame.Owner = this;
		var steps = _steps;
		foreach (var s in stack.ActiveList) {
			if (steps[s].Side == ProbeSide.Key)
				frame.KeyProbes[frame.KeyProbeCount++] = s;
			else
				frame.ValueProbes[frame.ValueProbeCount++] = s;
		}

		foreach (var f in stack.ActiveFilterList)
			frame.Filters[frame.FilterCount++] = f;
		binding.Args = frame;
	}

	internal override Predicate<TValue>? BindPredicate() {
		// A JoinOne adopts only a filter with no checks (CheckCount counts HasSteps), so never the planned form; one
		// that did would test no right at all.
		if (_planned)
			ThrowPlanned();
		var args = Args();
		return Rent(in args);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal override bool MatchesKey(TKey key, in FusedBinding binding) {
		if (binding.Empty)
			return false;
		if (!_planned)
			return true;
		var frame = Unsafe.As<FusedArgFrame<TArgs>>(binding.Args!);
		var steps = _steps;
		var probes = ((ReadOnlySpan<byte>)frame.KeyProbes)[..frame.KeyProbeCount];
		foreach (var s in probes)
			if (!steps[s].ProbeKey(key, in frame.Bindings[s]))
				return false;
		return true;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal override bool MatchesValue(TKey key, TValue value, in FusedBinding binding) {
		if (!_planned)
			return true;
		var frame = Unsafe.As<FusedArgFrame<TArgs>>(binding.Args!);
		var steps = _steps;
		var ors = _ors;
		var probes = ((ReadOnlySpan<byte>)frame.ValueProbes)[..frame.ValueProbeCount];
		foreach (var s in probes) {
			// An Or probes its branches over the frame's bindings: its own binding points at the stack frame it was
			// bound in, gone by now.
			var or = ors[s];
			var pass = or is not null
				? or.ProbeValue(key, value, in frame.Bindings[s], frame.Bindings)
				: steps[s].ProbeValue(key, value, in frame.Bindings[s]);
			if (!pass)
				return false;
		}

		foreach (var filter in _filters)
			if (!filter.Passes(value, in frame.Args))
				return false;
		var branchFilters = _branchFilters;
		var active = ((ReadOnlySpan<byte>)frame.Filters)[..frame.FilterCount];
		foreach (var f in active)
			if (!branchFilters[f].Passes(value, in frame.Args))
				return false;
		return true;
	}

	// The box lives until the execution's scope ends, which resets the pool to where it found it.
	private Predicate<TValue> Rent(in TArgs args) {
		PreparedJoinArgs<TArgs>.Defer(this, ArgPredicatePool<TValue, TArgs>.Mark());
		return ArgPredicatePool<TValue, TArgs>.Rent(_filter!, in args);
	}

	private static TArgs Args() {
		if (!PreparedJoinArgs<TArgs>.TryGet(out var args))
			ThrowUnbound();
		return args;
	}

	[DoesNotReturn]
	private static void ThrowPlanned()
		=> throw new InvalidOperationException("A fused join filter bound through the pipeline has no single predicate.");

	[DoesNotReturn]
	private static void ThrowUnbound()
		=> throw new InvalidOperationException("A fused prepared join filter ran outside a prepared execution.");
}
