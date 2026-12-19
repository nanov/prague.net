namespace Prague.Core;

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

/// <summary>
///   One execution's state for a fused join filter, on the executing thread's stack: the first equality's lookup
///   (<see cref="Bound" />), the predicate this execution tests rights with — the filter's own for a constant callback,
///   one bound to the arguments for a recorded prepared one — and, for the latter only, the frame its argument steps
///   bound into. Small on purpose: every fused fill zeroes one, filtered or not. The filter itself is shared by every
///   thread executing the query.
/// </summary>
internal struct FusedBinding {
	internal StepBinding Bound;
	// A Predicate<TRightValue>; object so the binding stays one type for every right value.
	internal object? Predicate;
	// The argument steps' bindings (FusedArgFramePool), null without argument steps.
	internal StepBinding[]? Args;
	// A step bound to "no rows" (an empty unique In): no right passes this execution.
	internal bool Empty;
}

/// <summary>
///   Frames of <see cref="StepBinding" />s for fused argument steps, per thread, rented for one execution and handed
///   back when its <see cref="PreparedJoinArgs{TArgs}" /> scope ends — the <see cref="ArgPredicatePool{TValue,TArgs}" />
///   pattern, so a fused argument callback allocates nothing per execution once warm.
/// </summary>
internal sealed class FusedArgFramePool : IPreparedJoinRelease {
	internal static readonly FusedArgFramePool Instance = new();

	[ThreadStatic] private static StepBinding[]?[]? _frames;
	[ThreadStatic] private static int _depth;

	private FusedArgFramePool() { }

	internal static int Mark() => _depth;

	/// <summary>A zeroed frame, valid until the enclosing <see cref="Reset" />.</summary>
	internal static StepBinding[] Rent() {
		var frames = _frames;
		var depth = _depth;
		if (frames is null || depth == frames.Length) {
			Array.Resize(ref _frames, Math.Max(4, depth * 2));
			frames = _frames;
		}

		var frame = frames[depth] ??= new StepBinding[FusedArgLimits.MaxSteps];
		_depth = depth + 1;
		return frame;
	}

	internal static void Reset(int mark) {
		var frames = _frames;
		for (var i = _depth - 1; i >= mark; i--)
			// Cleared on the way back: a frame holds references (buckets, spans) a later execution must not see.
			Array.Clear(frames![i]!);
		if (mark < _depth)
			_depth = mark;
	}

	bool IPreparedJoinRelease.NeedsArgs => true;

	void IPreparedJoinRelease.Release(int mark) => Reset(mark);
}

internal static class FusedArgLimits {
	/// <summary>The index narrowings a fused argument callback may hold; more keeps the join unfused.</summary>
	internal const int MaxSteps = 4;
}

/// <summary>
///   The part of a fused join filter that reads the query arguments: a recorded prepared callback compiled at build
///   into the pipeline's own steps and one composed predicate, bound per execution as the main chain's steps are.
///   Non-generic over the arguments so <see cref="FusedRightFilter{TKey,TValue}" /> and the resolvers stay as they are.
/// </summary>
internal abstract class FusedArgChecks<TKey, TValue>
	where TKey : notnull, IEquatable<TKey>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
	/// <summary>True when a test needs the fetched right: a value-side step or the predicate.</summary>
	internal abstract bool TestsValue { get; }

	/// <summary>True when the callback narrows by an index, not only by <c>Where</c>s.</summary>
	internal abstract bool HasSteps { get; }

	/// <summary>Binds this execution's arguments: the steps' lookups and the predicate, into the caller's binding.</summary>
	internal abstract void Bind(ref FusedBinding binding);

	/// <summary>This execution's predicate alone, for a <c>JoinOne</c> that fuses only a <c>Where</c>-only callback.</summary>
	internal abstract Predicate<TValue>? BindPredicate();

	internal abstract bool MatchesKey(TKey key, in FusedBinding binding);

	internal abstract bool MatchesValue(TKey key, TValue value, in FusedBinding binding);
}

/// <summary>
///   <see cref="FusedArgChecks{TKey,TValue}" /> over the query's arguments. The arguments come from
///   <see cref="PreparedJoinArgs{TArgs}" />, which every execution of a plan holding a recorded filter binds; the
///   predicate is rented from <see cref="ArgPredicatePool{TValue,TArgs}" /> and handed back when that execution ends.
/// </summary>
internal sealed class FusedArgChecks<TKey, TValue, TArgs> : FusedArgChecks<TKey, TValue>, IPreparedJoinRelease
	where TKey : notnull, IEquatable<TKey>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
	where TArgs : struct {
	private readonly IPipelineStep<TKey, TValue, TArgs>[] _steps;
	private readonly int[] _keySteps;
	private readonly int[] _valueSteps;
	private readonly ArgFilter<TValue, TArgs>? _filter;

	private FusedArgChecks(IPipelineStep<TKey, TValue, TArgs>[] steps, ArgFilter<TValue, TArgs>? filter) {
		_steps = steps;
		_filter = filter;
		var keySteps = new List<int>();
		var valueSteps = new List<int>();
		for (var i = 0; i < steps.Length; i++)
			(steps[i].Side == ProbeSide.Key ? keySteps : valueSteps).Add(i);
		_keySteps = keySteps.ToArray();
		_valueSteps = valueSteps.ToArray();
	}

	/// <summary>
	///   The checks for a recorded chain's descriptors, or null when one cannot be fused: a composite (<c>Or</c>,
	///   <c>If</c>, <c>Match</c>), a narrowing without a pipeline step, a step that rents per execution, or more than
	///   <see cref="FusedArgLimits.MaxSteps" /> of them.
	/// </summary>
	internal static FusedArgChecks<TKey, TValue, TArgs>? TryCreate(IReadOnlyList<NarrowerDescriptor> narrowers) {
		var steps = new List<IPipelineStep<TKey, TValue, TArgs>>();
		var filters = new List<ArgFilter<TValue, TArgs>>();
		foreach (var d in narrowers) {
			switch (d.Kind) {
				case NarrowerKind.Filter when d.Filter is Predicate<TValue> constant:
					filters.Add((v, in _) => constant(v));
					continue;
				case NarrowerKind.FilterArg when d.Filter is ArgFilter<TValue, TArgs> arg:
					filters.Add(arg);
					continue;
			}

			if (d.Children.Count != 0 || d.Source is not IPipelineStepSource<TKey, TValue, TArgs> source
			    || source.CreatePipelineStep(FrozenOptions.Default) is not { NeedsRelease: false } step || steps.Count == FusedArgLimits.MaxSteps)
				return null;
			steps.Add(step);
		}

		return new(steps.ToArray(), Compose(filters));
	}

	// The callback's Wheres as one delegate, in declaration order, composed once at build.
	private static ArgFilter<TValue, TArgs>? Compose(List<ArgFilter<TValue, TArgs>> filters) {
		if (filters.Count <= 1)
			return filters.Count == 0 ? null : filters[0];
		var all = filters.ToArray();
		return (v, in a) => {
			foreach (var filter in all)
				if (!filter(v, in a))
					return false;
			return true;
		};
	}

	internal override bool TestsValue => _valueSteps.Length != 0 || _filter is not null;

	internal override bool HasSteps => _steps.Length != 0;

	bool IPreparedJoinRelease.NeedsArgs => true;

	void IPreparedJoinRelease.Release(int mark) => ArgPredicatePool<TValue, TArgs>.Reset(mark);

	internal override void Bind(ref FusedBinding binding) {
		var args = Args();
		var steps = _steps;
		if (steps.Length != 0) {
			PreparedJoinArgs<TArgs>.Defer(FusedArgFramePool.Instance, FusedArgFramePool.Mark());
			binding.Args = FusedArgFramePool.Rent();
		}

		for (var i = 0; i < steps.Length; i++) {
			ref var step = ref binding.Args![i];
			step.Activation = steps[i].Bind(in args, ref step);
			// A step on "no rows" empties the right side; an inactive one (an open range, an empty list In) narrows nothing.
			if (step.Activation == StepActivation.Empty)
				binding.Empty = true;
		}

		if (_filter is not null)
			binding.Predicate = Rent(in args);
	}

	internal override Predicate<TValue>? BindPredicate() {
		if (_filter is null)
			return null;
		var args = Args();
		return Rent(in args);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal override bool MatchesKey(TKey key, in FusedBinding binding) {
		if (binding.Empty)
			return false;
		var steps = _steps;
		var frame = binding.Args;
		foreach (var i in _keySteps) {
			ref readonly var step = ref frame![i];
			if (step.Activation == StepActivation.Active && !steps[i].ProbeKey(key, in step))
				return false;
		}

		return true;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal override bool MatchesValue(TKey key, TValue value, in FusedBinding binding) {
		var steps = _steps;
		var frame = binding.Args;
		foreach (var i in _valueSteps) {
			ref readonly var step = ref frame![i];
			if (step.Activation == StepActivation.Active && !steps[i].ProbeValue(key, value, in step))
				return false;
		}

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
	private static void ThrowUnbound()
		=> throw new InvalidOperationException("A fused prepared join filter ran outside a prepared execution.");
}
