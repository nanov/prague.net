namespace Prague.Core;

using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Prague.Core.Collections;
using Utils;

public struct SortResolver<TLeftKey, TLeftValue, TResult, TComparer> : IJoinResolver<TLeftKey, TLeftValue>
	where TLeftKey : IEquatable<TLeftKey>
	where TComparer : IComparer<TResult> {
	public static bool IsSorter { get; } = true;

	// No join filter.
	object? IJoinResolver.FilterTarget => null;
	public bool Inner { get; } = false;

	private readonly TComparer _comparer;
	private readonly bool _isLeftValue;
	private readonly bool _allowBounded;

	public SortResolver(TComparer comparer, bool allowBounded = false) {
		_comparer = comparer;
		_isLeftValue = typeof(TResult) == typeof(TLeftValue);
		_allowBounded = allowBounded;
	}

	public bool AllowsBounded => _allowBounded;

	public void UnsafeExecuteIndexedInner<TAccessor, TExecutor>(ref TAccessor accessor, ref TExecutor executor, bool cloneOnAdd, bool isFirst,
		ref QueryResultsDisposer disposer) where TAccessor : struct, IUnsafeValueAccessor, allows ref struct where TExecutor : struct, IUnsafeCandidatesExecutor =>
		throw new NotImplementedException();

	public void UnsafeExecuteWithAccessor<TAccessor>(ref TAccessor accessor, bool cloneOnAdd, bool shouldPool,
		ref QueryResultsDisposer disposer) where TAccessor : struct, IUnsafeValueAccessor, allows ref struct =>
		throw new NotImplementedException();

	public void PrepareIndexedInner<TExecutor>(ref TExecutor leftQuery, bool cloneOnAdd, bool shouldPool,
		ref QueryResultsDisposer disposer) where TExecutor : struct, IUnsafeCandidatesExecutor =>
		throw new NotImplementedException();

	public static void Clone<TFullResult>(int index, ref TFullResult value) where TFullResult : struct, IJoinResult
		=> throw new NotImplementedException();

	void IJoinResolver.UnsafeSortResults<TFullResult>(ref QueryResults<TFullResult> results, int skip, int take) {
		ref var res = ref Unsafe.As<QueryResults<TFullResult>, QueryResults<TResult>>(ref results);
		res.Sort(_comparer);
		if (skip > 0 || take < int.MaxValue)
			results.SliceLeaveTotalCount(skip, Math.Min(take, results.Count - skip));

	}

	void IJoinResolver.UnsafeSortResults<TKey, TFullResult>(ref ValueDictionary<TKey, TFullResult, DefaultKeyComparer<TKey>> results, int skip, int take){
		if (_isLeftValue)
			results.SortAndCrop(new LeftSortComparerWrapper<TFullResult>(_comparer), skip, take);
		else
			SortJoined(ref results, skip, take);
	}

	private void SortJoined<TKey, TFullResult>(ref ValueDictionary<TKey, TFullResult, DefaultKeyComparer<TKey>> results, int skip, int take)
		where TKey : IEquatable<TKey>
		where TFullResult : struct, IJoinResult {
		if (typeof(TFullResult) == typeof(TResult))
			results.SortAndCrop(new JoinSortComparerWrapper<TFullResult>(_comparer), skip, take);
		else // more is joined after the sort, whose comparer takes the row without it
			JoinRowSort<TResult>.Row.SortByPrefix<TKey, TFullResult, TResult, TComparer>(ref results, _comparer, skip, take);
	}

	bool IJoinResolver.OrdersByLeftValues<TLeft>() => _isLeftValue && typeof(TLeft) == typeof(TResult);

	int IJoinResolver.CompareLeftValues<TLeft>(TLeft a, TLeft b) {
		// The caller gated on OrdersByLeftValues, which pins TLeft to TResult at runtime, so the
		// reinterpret is sound. _comparer stays its own type here — nothing is boxed and nothing is
		// wrapped in a delegate.
		Debug.Assert(_isLeftValue && typeof(TLeft) == typeof(TResult), "CompareLeftValues on a sorter that does not order by the left value");
		return _comparer.Compare(Unsafe.As<TLeft, TResult>(ref a), Unsafe.As<TLeft, TResult>(ref b));
	}

	void IJoinResolver.WithLeftComparer<TVisitor>(ref TVisitor visitor) {
		Debug.Assert(_isLeftValue, "WithLeftComparer on a sorter that does not order by the left value");
		// The comparer is held in a readonly field and the visitor takes it by ref (a fat struct comparer
		// travels once per execution, not once per copy); AsRef is the same laundering the chain does.
		visitor.Visit<TResult, TComparer>(ref Unsafe.AsRef(in _comparer));
	}

	// Both read the rows in place (the sort hands them by reference); only what the user's comparer takes is copied.
	private struct LeftSortComparerWrapper<TFullResult> : IInComparer<TFullResult>
		where TFullResult : struct, IJoinResult {
		private TComparer _comparer;

		public LeftSortComparerWrapper(TComparer comparer) => _comparer = comparer;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public int Compare(in TFullResult x, in TFullResult y)
			=> _comparer.Compare(Unsafe.AsRef(in x).UnsafeGetLeft<TResult>(), Unsafe.AsRef(in y).UnsafeGetLeft<TResult>());
	}

	private struct JoinSortComparerWrapper<TFullResult> : IInComparer<TFullResult>
		where TFullResult : struct, IJoinResult {
		private TComparer _comparer;

		public JoinSortComparerWrapper(TComparer comparer) => _comparer = comparer;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public int Compare(in TFullResult x, in TFullResult y)
			=> _comparer.Compare(Unsafe.As<TFullResult, TResult>(ref Unsafe.AsRef(in x)), Unsafe.As<TFullResult, TResult>(ref Unsafe.AsRef(in y)));
	}

}

public struct ResolveChainCloner<TLeftCloner, TResultChain, TLeftKey, TLeftValue, T1> : ICloner<JoinResult<TLeftValue, T1>>
	where TLeftCloner : struct, ICloner<TLeftValue>
	where TResultChain : IResolverChain<TLeftKey, TLeftValue, T1>
	where TLeftKey : IEquatable<TLeftKey>
	where TLeftValue : ICacheEquatable<TLeftValue> {
	private TLeftCloner _leftCloner;

	public ResolveChainCloner(TLeftCloner leftCloner) {
		_leftCloner = leftCloner;
	}

	public void Clone(ref JoinResult<TLeftValue, T1> value)
		=> TResultChain.CloneValue(_leftCloner, ref Unsafe.AsRef(in value.Left), ref Unsafe.AsRef(in value.Right)!);
}

public struct ResolveChainCloner<TLeftCloner, TResultChain, TLeftKey, TLeftValue, T1, T2> : ICloner<JoinResult<TLeftValue, T1, T2>>
	where TLeftCloner : struct, ICloner<TLeftValue>
	where TResultChain : IResolverChain<TLeftKey, TLeftValue, T1, T2>
	where TLeftKey : IEquatable<TLeftKey>
	where TLeftValue : ICacheEquatable<TLeftValue> {
	private TLeftCloner _leftCloner;

	public ResolveChainCloner(TLeftCloner leftCloner) {
		_leftCloner = leftCloner;
	}

	public void Clone(ref JoinResult<TLeftValue, T1, T2> value)
		=> TResultChain.CloneValue(_leftCloner, ref Unsafe.AsRef(in value.Left), ref Unsafe.AsRef(in value.Right)!, ref Unsafe.AsRef(in value.Right2)!);
}

public interface ISortableResolverChain {
	const int NoSort = -1;
}

public interface ISortableResolverChain<TLeftKey, TLeftValue>
	where TLeftKey : IEquatable<TLeftKey>
	where TLeftValue : ICacheEquatable<TLeftValue> {
	int SortLevel => ISortableResolverChain.NoSort;
	void SortResults(ref QueryResults<TLeftValue> results, int skip, int take);

	internal void SortResults<TFullResult>(ref ValueDictionary<TLeftKey, TFullResult, DefaultKeyComparer<TLeftKey>> results, int skip, int take)
		where TFullResult : IJoinResult;
}

public interface IResolverChain<TLeftKey, TLeftValue, T1>
	where TLeftKey : IEquatable<TLeftKey>
	where TLeftValue : ICacheEquatable<TLeftValue> {

	void PrepareIndexedInner1<TExecutor>(ref TExecutor leftQuery, bool cloneOnAdd, bool shouldPool,
		ref QueryResultsDisposer disposer)
		where TExecutor : struct, ICandidatesExecutor<TLeftKey, TLeftValue>;

	public abstract static void CloneValue<TLeftCloner>(TLeftCloner cloner, ref TLeftValue left, ref T1 val1)
		where TLeftCloner : struct, ICloner<TLeftValue>;
}

public interface ISortableResolverChain<TLeftKey, TLeftValue, T1>
	where TLeftKey : IEquatable<TLeftKey>
	where TLeftValue : ICacheEquatable<TLeftValue> {
	int SortLevel { get; }
	internal void SortResults<TFullResult>(ref ValueDictionary<TLeftKey, TFullResult, DefaultKeyComparer<TLeftKey>> results, int skip, int take)
		where TFullResult : IJoinResult<TLeftValue, T1>;
}

public interface ISortableResolverChain<TLeftKey, TLeftValue, T1, T2>
	where TLeftKey : IEquatable<TLeftKey>
	where TLeftValue : ICacheEquatable<TLeftValue> {
	int SortLevel { get; }
	internal void SortResults<TFullResult>(ref ValueDictionary<TLeftKey, TFullResult, DefaultKeyComparer<TLeftKey>> results, int skip, int take)
		where TFullResult : IJoinResult<TLeftValue, T1, T2>;
}

public interface IResolverChain<TLeftKey, TLeftValue, T1, T2>
	: IResolverChain<TLeftKey, TLeftValue, T1>
	where TLeftKey : IEquatable<TLeftKey>
	where TLeftValue : ICacheEquatable<TLeftValue> {

	void PrepareIndexedInner2<TExecutor>(ref TExecutor leftQuery, bool cloneOnAdd, bool shouldPool,
		ref QueryResultsDisposer disposer)
		where TExecutor : struct, ICandidatesExecutor<TLeftKey, TLeftValue>;

	public abstract static void CloneValue<TLeftCloner>(
		TLeftCloner cloner, ref TLeftValue left, ref T1 val1, ref T2 val2) where TLeftCloner : struct, ICloner<TLeftValue>;
}

public struct ResolverChain<TLeftKey, TLeftValue, TResolver, T1>
	: IResolverChain<TLeftKey, TLeftValue, T1>,
	  ISortableResolverChain<TLeftKey, TLeftValue, T1>
	where TLeftKey : IEquatable<TLeftKey>
	where TResolver : IJoinResolver<TLeftKey, TLeftValue, T1>
	where TLeftValue : ICacheEquatable<TLeftValue> {
	private TResolver _resolver;
	public int SortLevel => ISortableResolverChain.NoSort;

	public ResolverChain(TResolver resolver) {
		_resolver = resolver;
	}

	public void PrepareIndexedInner1<TExecutor>(ref TExecutor leftQuery, bool cloneOnAdd, bool shouldPool,
		ref QueryResultsDisposer disposer) where TExecutor : struct, ICandidatesExecutor<TLeftKey, TLeftValue>
		=> _resolver.PrepareIndexedInner(ref leftQuery, cloneOnAdd, shouldPool, ref disposer);

	void ISortableResolverChain<TLeftKey, TLeftValue, T1>.SortResults<TFullResult>(ref ValueDictionary<TLeftKey, TFullResult, DefaultKeyComparer<TLeftKey>> results, int skip, int take) { }

	public static void CloneValue<TLeftCloner>(TLeftCloner cloner, ref TLeftValue left, ref T1 val1)
		where TLeftCloner : struct, ICloner<TLeftValue> {
		cloner.Clone(ref left);
		TResolver.CloneValue(ref val1);
	}

}

public struct ResolverChain<TLeftKey, TLeftValue, TZeroResolver, TResolver, T1>
	: IResolverChain<TLeftKey, TLeftValue, T1>,
	  ISortableResolverChain<TLeftKey, TLeftValue, T1>
	where TLeftKey : IEquatable<TLeftKey>
	where TZeroResolver : ISortableResolverChain<TLeftKey, TLeftValue>
	where TResolver : IJoinResolver<TLeftKey, TLeftValue, T1>
	where TLeftValue : ICacheEquatable<TLeftValue> {
	private readonly TZeroResolver _zeroResolver;
	private TResolver _resolver;
	public int SortLevel => _zeroResolver.SortLevel;

	public ResolverChain(TZeroResolver zeroResolver, TResolver resolver) {
		_zeroResolver = zeroResolver;
		_resolver = resolver;
	}

	public void PrepareIndexedInner1<TExecutor>(ref TExecutor leftQuery, bool cloneOnAdd, bool shouldPool,
		ref QueryResultsDisposer disposer) where TExecutor : struct, ICandidatesExecutor<TLeftKey, TLeftValue>
		=> _resolver.PrepareIndexedInner(ref leftQuery, cloneOnAdd, shouldPool, ref disposer);

	void ISortableResolverChain<TLeftKey, TLeftValue, T1>.SortResults<TFullResult>(ref ValueDictionary<TLeftKey, TFullResult, DefaultKeyComparer<TLeftKey>> results, int skip, int take)
		=> _zeroResolver.SortResults(ref results, skip, take);

	public static void CloneValue<TLeftCloner>(TLeftCloner cloner, ref TLeftValue left, ref T1 val1)
		where TLeftCloner : struct, ICloner<TLeftValue> {
		cloner.Clone(ref left);
		TResolver.CloneValue(ref val1);
	}

}

public struct ResolverChain<TLeftKey, TLeftValue, TPrev, TResolver, T1, T2> : IResolverChain<TLeftKey, TLeftValue, T1, T2>,
	ISortableResolverChain<TLeftKey, TLeftValue, T1, T2>
	where TLeftKey : IEquatable<TLeftKey>
	where TPrev : IResolverChain<TLeftKey, TLeftValue, T1>, ISortableResolverChain<TLeftKey, TLeftValue, T1>
	where TResolver : IJoinResolver<TLeftKey, TLeftValue, T2>
	where TLeftValue : ICacheEquatable<TLeftValue> {
	private TPrev _prev;
	private TResolver _resolver;

	public int SortLevel => _prev.SortLevel;
	public ResolverChain(TPrev prev, TResolver resolver) {
		_prev = prev;
		_resolver = resolver;
	}

	public void PrepareIndexedInner1<TExecutor>(ref TExecutor leftQuery, bool cloneOnAdd, bool shouldPool,
		ref QueryResultsDisposer disposer) where TExecutor : struct, ICandidatesExecutor<TLeftKey, TLeftValue>
		=> _prev.PrepareIndexedInner1(ref leftQuery, cloneOnAdd, shouldPool, ref disposer);

	public static void CloneValue<TLeftCloner>(TLeftCloner cloner, ref TLeftValue missing_name, ref T1 val1) where TLeftCloner : struct, ICloner<TLeftValue> => throw new NotImplementedException();

	public void PrepareIndexedInner2<TExecutor>(ref TExecutor leftQuery, bool cloneOnAdd, bool shouldPool,
		ref QueryResultsDisposer disposer) where TExecutor : struct, ICandidatesExecutor<TLeftKey, TLeftValue>
		=> _resolver.PrepareIndexedInner(ref leftQuery, cloneOnAdd, shouldPool, ref disposer);

	void ISortableResolverChain<TLeftKey, TLeftValue, T1, T2>.SortResults<TFullResult>(ref ValueDictionary<TLeftKey, TFullResult, DefaultKeyComparer<TLeftKey>> results, int skip, int take)
		=> _prev.SortResults(ref results, skip, take);

	public static void CloneValue<TLeftCloner>(TLeftCloner cloner, ref TLeftValue left, ref T1 val1, ref T2 val2)
		where TLeftCloner : struct, ICloner<TLeftValue> {
		TPrev.CloneValue(cloner, ref left, ref val1);
		TResolver.CloneValue(ref val2);
	}

}

public struct SortComparerWrapper<TFullResult, TLeftValue,TComparer> : IComparer<TFullResult>, IInComparer<TFullResult>
	where TFullResult : IJoinResult
	where TComparer : IComparer<TLeftValue> {
	private TComparer _comparer;

	public SortComparerWrapper(TComparer comparer) => _comparer = comparer;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public int Compare(TFullResult? x, TFullResult? y)
		=> _comparer.Compare(x!.UnsafeGetLeft<TLeftValue>(), y!.UnsafeGetLeft<TLeftValue>());

	// The sort's path: rows read in place. AsRef, since a member call on an `in` generic copies the row first.
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	int IInComparer<TFullResult>.Compare(in TFullResult x, in TFullResult y)
		=> _comparer.Compare(Unsafe.AsRef(in x).UnsafeGetLeft<TLeftValue>(), Unsafe.AsRef(in y).UnsafeGetLeft<TLeftValue>());
}

public struct SortComparerWrapper<TFullResult, TLeftValue, T1, TComparer> : IComparer<TFullResult>, IInComparer<TFullResult>
	where TFullResult : IJoinResult<TLeftValue, T1>
	where TComparer : IComparer<JoinResult<TLeftValue, T1>> {
	private TComparer _comparer;

	public SortComparerWrapper(TComparer comparer) => _comparer = comparer;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public int Compare(TFullResult? x, TFullResult? y)
		=> _comparer.Compare(new JoinResult<TLeftValue, T1>(x!.Left, x!.Right), new JoinResult<TLeftValue, T1>(y!.Left, y!.Right));

	// The sort's path: rows read in place; only the prefix the user's comparer takes is built.
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	int IInComparer<TFullResult>.Compare(in TFullResult x, in TFullResult y) {
		ref var a = ref Unsafe.AsRef(in x);
		ref var b = ref Unsafe.AsRef(in y);
		return _comparer.Compare(new JoinResult<TLeftValue, T1>(a.Left, a.Right), new JoinResult<TLeftValue, T1>(b.Left, b.Right));
	}
}

public struct SortedResolverChain<TLeftKey, TLeftValue, TPrev, TComparer, T1>
	: IResolverChain<TLeftKey, TLeftValue, T1>,
	  ISortableResolverChain<TLeftKey, TLeftValue, T1>
	where TLeftKey : IEquatable<TLeftKey>
	where TPrev : IResolverChain<TLeftKey, TLeftValue, T1>, ISortableResolverChain<TLeftKey, TLeftValue, T1>
	where TComparer : IComparer<JoinResult<TLeftValue, T1>>
	where TLeftValue : ICacheEquatable<TLeftValue> {
	private TPrev _prev;
	private TComparer _comparer;

	public int SortLevel => 1;

	public SortedResolverChain(TPrev prev, TComparer comparer) {
		_prev = prev;
		_comparer = comparer;
	}

	public void PrepareIndexedInner1<TExecutor>(ref TExecutor leftQuery, bool cloneOnAdd, bool shouldPool,
		ref QueryResultsDisposer disposer) where TExecutor : struct, ICandidatesExecutor<TLeftKey, TLeftValue>
		=> _prev.PrepareIndexedInner1(ref leftQuery, cloneOnAdd, shouldPool, ref disposer);

	void ISortableResolverChain<TLeftKey, TLeftValue, T1>.SortResults<TFullResult>(ref ValueDictionary<TLeftKey, TFullResult, DefaultKeyComparer<TLeftKey>> results, int skip, int take)
		=> results.SortAndCrop(new SortComparerWrapper<TFullResult, TLeftValue, T1, TComparer>(_comparer), skip, take);

	public static void CloneValue<TLeftCloner>(TLeftCloner cloner, ref TLeftValue left, ref T1 val1)
		where TLeftCloner : struct, ICloner<TLeftValue>
		=> TPrev.CloneValue(cloner, ref left, ref val1);
}

public struct SortComparerWrapper<TFullResult, TLeftValue, T1, T2, TComparer> : IComparer<TFullResult>, IInComparer<TFullResult>
	where TFullResult : IJoinResult<TLeftValue, T1, T2>
	where TComparer : IComparer<JoinResult<TLeftValue, T1, T2>> {
	private TComparer _comparer;

	public SortComparerWrapper(TComparer comparer) => _comparer = comparer;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public int Compare(TFullResult? x, TFullResult? y)
		=> _comparer.Compare(new JoinResult<TLeftValue, T1, T2>(x!.Left, x!.Right, x!.Right2), new JoinResult<TLeftValue, T1, T2>(y!.Left, y!.Right, y!.Right2));

	// The sort's path: rows read in place; only the prefix the user's comparer takes is built.
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	int IInComparer<TFullResult>.Compare(in TFullResult x, in TFullResult y) {
		ref var a = ref Unsafe.AsRef(in x);
		ref var b = ref Unsafe.AsRef(in y);
		return _comparer.Compare(new JoinResult<TLeftValue, T1, T2>(a.Left, a.Right, a.Right2), new JoinResult<TLeftValue, T1, T2>(b.Left, b.Right, b.Right2));
	}
}

public struct SortedResolverChain<TLeftKey, TLeftValue, TPrev, TComparer, T1, T2>
	: IResolverChain<TLeftKey, TLeftValue, T1, T2>,
	  ISortableResolverChain<TLeftKey, TLeftValue, T1, T2>
	where TLeftKey : IEquatable<TLeftKey>
	where TPrev : IResolverChain<TLeftKey, TLeftValue, T1, T2>, ISortableResolverChain<TLeftKey, TLeftValue, T1, T2>
	where TComparer : IComparer<JoinResult<TLeftValue, T1, T2>>
	where TLeftValue : ICacheEquatable<TLeftValue> {
	private TPrev _prev;
	private TComparer _comparer;

	public int SortLevel => 2;

	public SortedResolverChain(TPrev prev, TComparer comparer) {
		_prev = prev;
		_comparer = comparer;
	}

	public void PrepareIndexedInner1<TExecutor>(ref TExecutor leftQuery, bool cloneOnAdd, bool shouldPool,
		ref QueryResultsDisposer disposer) where TExecutor : struct, ICandidatesExecutor<TLeftKey, TLeftValue>
		=> _prev.PrepareIndexedInner1(ref leftQuery, cloneOnAdd, shouldPool, ref disposer);
	public void PrepareIndexedInner2<TExecutor>(ref TExecutor leftQuery, bool cloneOnAdd, bool shouldPool,
		ref QueryResultsDisposer disposer) where TExecutor : struct, ICandidatesExecutor<TLeftKey, TLeftValue>
		=> _prev.PrepareIndexedInner2(ref leftQuery, cloneOnAdd, shouldPool, ref disposer);

	void ISortableResolverChain<TLeftKey, TLeftValue, T1, T2>.SortResults<TFullResult>(ref ValueDictionary<TLeftKey, TFullResult, DefaultKeyComparer<TLeftKey>> results, int skip, int take)
		=> results.SortAndCrop(new SortComparerWrapper<TFullResult, TLeftValue, T1, T2, TComparer>(_comparer), skip, take);

	public static void CloneValue<TLeftCloner>(TLeftCloner cloner, ref TLeftValue left, ref T1 val1)
		where TLeftCloner : struct, ICloner<TLeftValue> => throw new NotImplementedException();

	public static void CloneValue<TLeftCloner>(TLeftCloner cloner, ref TLeftValue left, ref T1 val1, ref T2 val2)
		where TLeftCloner : struct, ICloner<TLeftValue>
		=> TPrev.CloneValue(cloner, ref left, ref val1, ref val2);
}

public struct BaseResolver<TKey, TValue> : IJoinResolver {
	public static bool IsSorter { get; } = false;

	// No join filter.
	object? IJoinResolver.FilterTarget => null;
	public bool Inner { get; }

	public void UnsafeExecuteIndexedInner<TAccessor, TExecutor>(ref TAccessor accessor, ref TExecutor executor, bool cloneOnAdd, bool isFirst,
		ref QueryResultsDisposer disposer) where TAccessor : struct, IUnsafeValueAccessor, allows ref struct where TExecutor : struct, IUnsafeCandidatesExecutor =>
		throw new NotImplementedException();

	public void UnsafeExecuteWithAccessor<TAccessor>(ref TAccessor accessor, bool cloneOnAdd, bool shouldPool,
		ref QueryResultsDisposer disposer) where TAccessor : struct, IUnsafeValueAccessor, allows ref struct =>
		throw new NotImplementedException();

	public void PrepareIndexedInner<TExecutor>(ref TExecutor leftQuery, bool cloneOnAdd, bool shouldPool,
		ref QueryResultsDisposer disposer) where TExecutor : struct, IUnsafeCandidatesExecutor =>
		throw new NotImplementedException();

	public static void Clone<TFullResult>(int index, ref TFullResult value) where TFullResult : struct, IJoinResult {
		throw new NotImplementedException();
	}
}

/// <summary>
/// Zero-join resolver chain. Used by CacheQueryBuilderNew for non-join queries.
/// </summary>
public struct NoResolver<TKey, TValue> : ISortableResolverChain<TKey, TValue>
	where TKey : IEquatable<TKey>
	where TValue : ICacheEquatable<TValue> {
	public int SortLevel => ISortableResolverChain.NoSort;
	public void SortResults(ref QueryResults<TValue> results, int skip, int take) { }
	void ISortableResolverChain<TKey, TValue>.SortResults<TFullResult>(ref ValueDictionary<TKey, TFullResult, DefaultKeyComparer<TKey>> results, int skip, int take) { }
}

