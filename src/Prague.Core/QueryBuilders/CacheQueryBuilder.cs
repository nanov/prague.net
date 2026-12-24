using Prague.Core.Collections;
using System.Diagnostics.CodeAnalysis;

namespace Prague.Core;

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using TypeSystem;
using QueryBuilders;
using Utils;

public struct CacheQueryBuilderCoreCombined<TKey, TValue>
	: IDisposable, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>,
	  IOrCapable<TKey, TValue, CacheQueryBuilderCoreCombined<TKey, TValue>>
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
	where TKey : IEquatable<TKey> {

	internal readonly InMemoryDataCache<TKey, TValue> _dataCache;
	private Predicate<TValue>? _filter;
	private bool _disposed;
	private bool _isIntersecter;
	private bool _candidatesFiltered;
	internal bool _first;
	internal ValueSet<TKey, DefaultKeyComparer<TKey>> Candidates;
	internal RefHolder<ValueSet<TKey, DefaultKeyComparer<TKey>>.IncrementalIntersecter> _incrementalIntersecter;

	// InMemoryDataCache<TKey, TValue> ICandidatesExecutor<TKey, TValue>.DataCache => _dataCache;

	ref ValueSet<TKey, DefaultKeyComparer<TKey>> ICandidatesExecutor<TKey, TValue>.Candidates {
		[UnscopedRef] get => ref Candidates;
	}

	void ICandidatesExecutor<TKey, TValue>.ExecuteBase<TContainer>(ref TContainer c) => Execute(ref c);
	int ICandidatesExecutor<TKey, TValue>.CountBase() => Count();

	ConcurrentCacheStore<TKey, TValue> ICandidatesExecutor<TKey, TValue>.BaseStore => _dataCache.Store;
	Predicate<TValue>? ICandidatesExecutor<TKey, TValue>.BaseFilter => _filter;

	// Execute's one-shot contract without its read: the inner phase bound every row's left already.
	void ICandidatesExecutor<TKey, TValue>.ConsumeBase() {
		if (_disposed)
			throw new ObjectDisposedException(
				nameof(CacheQueryBuilderCoreCombined<TKey, TValue>));

		Dispose();
	}

	public CacheQueryBuilderCoreCombined(InMemoryDataCache<TKey, TValue> dataCache) {
		_dataCache = dataCache;
		_filter = null;
		_disposed = false;
		_first = true;
		_isIntersecter = false;
	}

	internal CacheQueryBuilderCoreCombined(
		InMemoryDataCache<TKey, TValue> dataCache, ref ValueSet<TKey, DefaultKeyComparer<TKey>>.IncrementalIntersecter incrementalIntersecter) {
		_dataCache = dataCache;
		_filter = null;
		_disposed = false;
		_first = true;
		_incrementalIntersecter = new RefHolder<ValueSet<TKey, DefaultKeyComparer<TKey>>.IncrementalIntersecter>(ref incrementalIntersecter);
		_isIntersecter = true;
	}

	#region IOrCapable<CacheQueryBuilderCoreCombined<TKey, TValue>>

	[UnscopedRef]
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private ValueSet<TKey, DefaultKeyComparer<TKey>>.IncrementalIntersecter CreateIntersecter(Span<int> buffer)
		=> _isIntersecter
			? _incrementalIntersecter.Value.CreateChild(buffer)
			: new ValueSet<TKey, DefaultKeyComparer<TKey>>.IncrementalIntersecter(ref Candidates, buffer);

	public void OrWith<TCache, TResolverChain, TResult, TBranch>(in NarrowOnlyQuery<TCache> narrowOnly, TResolverChain resolverChain,  in TBranch b1, in TBranch b2)
		where TResolverChain : struct, IResolvers
		where TBranch : struct, IOrBranch<CacheQueryBuilderCombined<NarrowOnlyQuery<TCache>,  CacheQueryBuilderCoreCombined<TKey, TValue>, TKey, TValue,
			TResolverChain, TResult>> {

		// Auto-seed Candidates from the cache's full key set when we're the top-level
		// outer (not in intersecter mode) and the user is calling .Or(...) before any prior
		// narrowing. Branches mark bits on _self; without this seed, _self is empty and
		// branches' lookups land on zero slots → entire Or becomes a no-op.
		if (!_isIntersecter && _first) {
			if (!Candidates.IsInitlized) {
				var initContainer = new InitContainer(ref Candidates);
				_dataCache.EnumerateAllValuesInit(ref initContainer, _filter);
			}
			_first = false;
		}

		Span<int> twoBuffers = stackalloc int[ValueSet<TKey, DefaultKeyComparer<TKey>>.StackAllocThreshold * 2];
		var buffer1 = twoBuffers[..ValueSet<TKey, DefaultKeyComparer<TKey>>.StackAllocThreshold];
		var buffer2 = twoBuffers[ValueSet<TKey, DefaultKeyComparer<TKey>>.StackAllocThreshold..];
		var intersector1 = CreateIntersecter(buffer1);
		var executor = new CacheQueryBuilderCoreCombined<TKey, TValue>(_dataCache, ref intersector1);
		var b1Builder = new CacheQueryBuilderCombined<NarrowOnlyQuery<TCache>,  CacheQueryBuilderCoreCombined<TKey, TValue>, TKey, TValue, TResolverChain, TResult>(
			narrowOnly, executor, resolverChain, 0);

		var intersector2 = CreateIntersecter(buffer2);
		var executor2 = new CacheQueryBuilderCoreCombined<TKey, TValue>(_dataCache, ref intersector2);
		var b2Builder = new CacheQueryBuilderCombined<NarrowOnlyQuery<TCache>,  CacheQueryBuilderCoreCombined<TKey, TValue>, TKey, TValue, TResolverChain, TResult>(
			narrowOnly, executor2, resolverChain, 0);

		try {
			b1Builder = b1.Apply(b1Builder);
			b2Builder = b2.Apply(b2Builder);

			intersector1.Union(ref intersector2);
			if (_isIntersecter)
				_incrementalIntersecter.Value.Union(intersector1.Bits);
		} finally {
			intersector1.Dispose(!_isIntersecter && ( !b1Builder._leftQuery._first || !b2Builder._leftQuery._first));
			intersector2.Dispose(false);
		}

	}
	#endregion

	#region UseIndex methods (internal — exposed via extension methods constrained on IBaseFilterable)

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal<TIndexKey>(
		CacheKeyValueIndex<TKey, TValue, TIndexKey> index,
		TIndexKey value) {
		if (_isIntersecter) {
			ref var intersector = ref _incrementalIntersecter.Value;
			if (intersector.IsCleared) return;
			if (_first)
				index.IntersectValue(value, ref _incrementalIntersecter.Value);
			else
				index.RetainOnly(value, ref _incrementalIntersecter.Value);
			_first = false;
			return;
		}

		if (!Candidates.IsInitlized) Candidates = new ValueSet<TKey, DefaultKeyComparer<TKey>>();
		index.IntersectValue(value, ref Candidates, _first);
		_first = false;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal<TIndexKey>(CacheKeyValueIndex<TKey, TValue, TIndexKey> index,
		List<TIndexKey> values) =>
		UseIndexInternal(index, CollectionsMarshal.AsSpan(values));

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal<TIndexKey>(CacheKeyValueIndex<TKey, TValue, TIndexKey> index,
		ReadOnlySpan<TIndexKey> values) => UseIndexInternal(index, values);

	private void UseIndexInternal<TIndexKey>(CacheKeyValueIndex<TKey, TValue, TIndexKey> index,
		ReadOnlySpan<TIndexKey> values) where TIndexKey : notnull {
		if (_isIntersecter) {
			ref var intersector = ref _incrementalIntersecter.Value;
			if (intersector.IsCleared) return;
			if (values.Length == 0) {
				intersector.Clear();
			} else if (_first) {
				if (values.Length == 1) index.IntersectValue(values[0], ref intersector);
				else index.IntersectValues(values, ref intersector);
			} else if (values.Length == 1) {
				index.RetainOnly(values[0], ref intersector);
			} else {
				// Multi-value prune: mark union into a sub-bitmap, AND into main.
				Span<int> subBuf = stackalloc int[ValueSet<TKey, DefaultKeyComparer<TKey>>.StackAllocThreshold];
				var sub = CreateIntersecter(subBuf);
				try {
					index.IntersectValues(values, ref sub);
					intersector.Intersect(sub.Bits);
				} finally {
					sub.Dispose(false);
				}
			}
			_first = false;
			return;
		}


		if (!Candidates.IsInitlized) Candidates = new ValueSet<TKey, DefaultKeyComparer<TKey>>();

		if (values.Length == 0) {
			if (!_first)
				Candidates.Clear();
			_first = false;
			return;
		}

		if (values.Length == 1)
			index.IntersectValue(values[0], ref Candidates, _first);
		else
			index.IntersectValues(values, ref Candidates, _first);

		_first = false;
	}

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal<TIndexKey>(
		CacheKeyValueListIndex<TKey, TValue, TIndexKey> index,
		TIndexKey value) {
		if (_isIntersecter) {
			ref var intersector = ref _incrementalIntersecter.Value;
			if (intersector.IsCleared) return;
			if (_first)
				index.IntersectValue(value, ref _incrementalIntersecter.Value);
			else
				index.RetainOnly(value, ref _incrementalIntersecter.Value);
			_first = false;
			return;
		}


		if (!Candidates.IsInitlized) Candidates = new ValueSet<TKey, DefaultKeyComparer<TKey>>();
		index.IntersectValues(value, ref Candidates, _first);
		_first = false;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal<TIndexKey>(
		CacheKeyValueListIndex<TKey, TValue, TIndexKey> index,
		List<TIndexKey> values) =>
		UseIndexInternal(index, CollectionsMarshal.AsSpan(values));


	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal<TIndexKey, TOtherValue>(
		CacheKeyValueListIndex<TKey, TValue, TIndexKey> index,
		ReadOnlySpan<TOtherValue> values,
		Func<TOtherValue, TIndexKey> keySelector) {
		if (_isIntersecter) {
			ref var intersector = ref _incrementalIntersecter.Value;
			if (intersector.IsCleared) {
				_first = false;
				return;
			}
			if (values.Length == 0)
				intersector.Clear();
			else if (values.Length == 1)
				index.IntersectValue(keySelector(values[0]), ref intersector);
			else
				index.IntersectValues(values, keySelector, ref intersector);
			_first = false;
			return;
		}

		if (values.Length == 0)
			return;

		if (!Candidates.IsInitlized) Candidates = new ValueSet<TKey, DefaultKeyComparer<TKey>>();
		if (values.Length == 1)
			index.IntersectValues(keySelector(values[0]), ref Candidates, _first);
		else
			index.IntersectValues(values, keySelector, ref Candidates, _first);

		_first = false;
	}

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal<TIndexKey>(
		CacheKeyValueListIndex<TKey, TValue, TIndexKey> index,
		ReadOnlySpan<TIndexKey> values)
		=> UseIndexInternal(index, values);

	private void UseIndexInternal<TIndexKey>(
		CacheKeyValueListIndex<TKey, TValue, TIndexKey> index,
		ReadOnlySpan<TIndexKey> values) where TIndexKey : notnull {
		if (_isIntersecter) {
			ref var intersector = ref _incrementalIntersecter.Value;
			if (intersector.IsCleared) return;
			if (values.Length == 0) {
				intersector.Clear();
			} else if (_first) {
				if (values.Length == 1) index.IntersectValue(values[0], ref intersector);
				else index.IntersectValues(values, ref intersector);
			} else if (values.Length == 1) {
				index.RetainOnly(values[0], ref intersector);
			} else {
				// Multi-value prune: mark union into a sub-bitmap, AND into main.
				Span<int> subBuf = stackalloc int[ValueSet<TKey, DefaultKeyComparer<TKey>>.StackAllocThreshold];
				var sub = CreateIntersecter(subBuf);
				try {
					index.IntersectValues(values, ref sub);
					intersector.Intersect(sub.Bits);
				} finally {
					sub.Dispose(false);
				}
			}
			_first = false;
			return;
		}

		if (values.Length == 0)
			return;

		if (!Candidates.IsInitlized) Candidates = new ValueSet<TKey, DefaultKeyComparer<TKey>>();
		if (values.Length == 1)
			index.IntersectValues(values[0], ref Candidates, _first);
		else
			index.IntersectValues(values, ref Candidates, _first);

		_first = false;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
		DateTime updatedAfter) =>
		UseIndexInternal(lastUpdatedIndex.Index, new DateTimeOffset(updatedAfter).ToUnixTimeMilliseconds(), out _);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
		DateTimeOffset updatedAfter) =>
		UseIndexInternal(lastUpdatedIndex.Index, updatedAfter.ToUnixTimeMilliseconds(), out _);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
		long updatedAfter) =>
		UseIndexInternal(lastUpdatedIndex.Index, updatedAfter, out _);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
		long updatedAfter,
		out long max) =>
		UseIndexInternal(lastUpdatedIndex.Index, updatedAfter, out max);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		DateTime updatedAfter) =>
		UseIndexInternal(lastUpdatedIndex, new DateTimeOffset(updatedAfter).ToUnixTimeMilliseconds(), out _);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		DateTimeOffset updatedAfter) =>
		UseIndexInternal(lastUpdatedIndex, updatedAfter.ToUnixTimeMilliseconds(), out _);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		long updatedAfter) =>
		UseIndexInternal(lastUpdatedIndex, updatedAfter, out _);

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		DateTime updatedAfter,
		out long max) =>
		UseIndexInternal(lastUpdatedIndex, new DateTimeOffset(updatedAfter).ToUnixTimeMilliseconds(), out max);

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		DateTimeOffset updatedAfter,
		out long max) =>
		UseIndexInternal(lastUpdatedIndex, updatedAfter.ToUnixTimeMilliseconds(), out max);

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		long updatedAfter,
		out long max) => UseIndexInternal(lastUpdatedIndex, updatedAfter, out max);

	private void UseIndexInternal(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		long updatedAfter,
		out long max) {
		max = 0;
		if (_isIntersecter) {
			ref var intersector = ref _incrementalIntersecter.Value;
			if (intersector.IsCleared) {
				_first = false;
				return;
			}
			var vm = new ValueMark<long>(ref intersector, ref max);
			lastUpdatedIndex.GetValuesGt(updatedAfter, ref vm);
			_first = false;
			return;
		}

		if (!Candidates.IsInitlized) Candidates = new ValueSet<TKey, DefaultKeyComparer<TKey>>();
		if (_first) {
			var va = new ValueAdd<long>(ref Candidates, ref max);
			lastUpdatedIndex.GetValuesGt(updatedAfter, ref va);
			va.Dispose();
		} else {
			Span<int> buffer = stackalloc int[ValueSet<TKey, DefaultKeyComparer<TKey>>.StackAllocThreshold];
			var va = new ValueIntersect<long>(ref Candidates, buffer, ref max);
			try {
				lastUpdatedIndex.GetValuesGt(updatedAfter, ref va);
			} finally {
				va.Dispose();
			}
		}

		_first = false;
	}

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
		DateTime updatedAfter,
		DateTime updatedUntilInclusive) {
		UseIndexInternal(lastUpdatedIndex.Index, new DateTimeOffset(updatedAfter).ToUnixTimeMilliseconds(),
			new DateTimeOffset(updatedUntilInclusive).ToUnixTimeMilliseconds());
	}

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
		DateTimeOffset updatedAfter,
		DateTimeOffset updatedUntilInclusive) {
		UseIndexInternal(lastUpdatedIndex.Index, updatedAfter.ToUnixTimeMilliseconds(),
			updatedUntilInclusive.ToUnixTimeMilliseconds());
	}

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
		long updatedAfter,
		long updatedUntilInclusive) =>
		UseIndexInternal(lastUpdatedIndex.Index, updatedAfter, updatedUntilInclusive);

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		DateTime updatedAfter,
		DateTime updatedUntilInclusive) {
		UseIndexInternal(lastUpdatedIndex, new DateTimeOffset(updatedAfter).ToUnixTimeMilliseconds(),
			new DateTimeOffset(updatedUntilInclusive).ToUnixTimeMilliseconds());
	}

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		DateTimeOffset updatedAfter,
		DateTimeOffset updatedUntilInclusive) {
		UseIndexInternal(lastUpdatedIndex, updatedAfter.ToUnixTimeMilliseconds(),
			updatedUntilInclusive.ToUnixTimeMilliseconds());
	}

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		long updatedAfter,
		long updatedUntilInclusive) => UseIndexInternal(lastUpdatedIndex, updatedAfter, updatedUntilInclusive);

	private void UseIndexInternal(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		long updatedAfter,
		long updatedUntilInclusive) {
		if (_isIntersecter) {
			ref var intersector = ref _incrementalIntersecter.Value;
			if (intersector.IsCleared) {
				_first = false;
				return;
			}
			var vm = IndexSkip<long>.Create(updatedAfter, new ValueMark<long>(ref intersector));
			lastUpdatedIndex.GetValuesBetween(updatedAfter, updatedUntilInclusive, ref vm);
			_first = false;
			return;
		}

		if (!Candidates.IsInitlized) Candidates = new ValueSet<TKey, DefaultKeyComparer<TKey>>();

		if (_first) {
			var va = IndexSkip<long>.Create(updatedAfter, new ValueAdd<long>(ref Candidates));
			lastUpdatedIndex.GetValuesBetween(updatedAfter, updatedUntilInclusive, ref va);
			va.Dispose();
		} else {
			Span<int> buffer = stackalloc int[ValueSet<TKey, DefaultKeyComparer<TKey>>.StackAllocThreshold];
			var va = IndexSkip<long>.Create(updatedAfter, new ValueIntersect<long>(ref Candidates, buffer));
			try {
				lastUpdatedIndex.GetValuesBetween(updatedAfter, updatedUntilInclusive, ref va);
			} finally {
				va.Dispose();
			}
		}

		_first = false;
	}

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal<TIndexKey, TQueryBuilder>(
		CacheRangeIndex<TKey, TValue, TIndexKey> index, Func<RangeQueryBuilder<TIndexKey>, TQueryBuilder> rangeBuilder)
		 => UseIndexCore(index, rangeBuilder(new RangeQueryBuilder<TIndexKey>()));

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal<TIndexKey, TQueryBuilder, TArgs>(
		CacheRangeIndex<TKey, TValue, TIndexKey> index,
		Func<RangeQueryBuilder<TIndexKey>, TArgs, TQueryBuilder> rangeBuilder, TArgs args)
		 => UseIndexCore(index, rangeBuilder(new RangeQueryBuilder<TIndexKey>(), args));

	private void UseIndexCore<TIndexKey, TQueryBuilder>(
		CacheRangeIndex<TKey, TValue, TIndexKey> index, TQueryBuilder f)
		where TQueryBuilder : struct, IRangeQueryBuilder<TIndexKey>
		where TIndexKey : IComparable<TIndexKey> {
		if (_isIntersecter) {
			ref var intersector = ref _incrementalIntersecter.Value;
			if (intersector.IsCleared) {
				_first = false;
				return;
			}
			switch (f) {
				case ((RangeValueType.ThanOrEqual, var gte), (RangeValueType.None, _)): {
					var vm = new ValueMark<TIndexKey>(ref intersector);
					index.GetValuesGte(gte, ref vm);
					break;
				}
				case ((RangeValueType.ThanOrEqual, var gte), (RangeValueType.Than, var lt)): {
					var vm = IndexSkip<TIndexKey>.Create(lt, new ValueMark<TIndexKey>(ref intersector));
					index.GetValuesBetween(gte, lt, ref vm);
					break;
				}
				case ((RangeValueType.ThanOrEqual, var gte), (RangeValueType.ThanOrEqual, var lte)): {
					var vm = new ValueMark<TIndexKey>(ref intersector);
					index.GetValuesBetween(gte, lte, ref vm);
					break;
				}
				case ((RangeValueType.Than, var gt), (RangeValueType.None, _)): {
					var vm = IndexSkip<TIndexKey>.Create(gt, new ValueMark<TIndexKey>(ref intersector));
					index.GetValuesGte(gt, ref vm);
					break;
				}
				case ((RangeValueType.Than, var gt), (RangeValueType.Than, var lt)): {
					var vm = IndexSkip<TIndexKey>.Create(gt, lt, new ValueMark<TIndexKey>(ref intersector));
					index.GetValuesBetween(gt, lt, ref vm);
					break;
				}
				case ((RangeValueType.Than, var gt), (RangeValueType.ThanOrEqual, var lte)): {
					var vm = IndexSkip<TIndexKey>.Create(gt, new ValueMark<TIndexKey>(ref intersector));
					index.GetValuesBetween(gt, lte, ref vm);
					break;
				}
				case ((RangeValueType.None, _), (RangeValueType.ThanOrEqual, var lte)): {
					var vm = new ValueMark<TIndexKey>(ref intersector);
					index.GetValuesLte(lte, ref vm);
					break;
				}
				case ((RangeValueType.None, _), (RangeValueType.Than, var lt)): {
					var vm = IndexSkip<TIndexKey>.Create(lt, new ValueMark<TIndexKey>(ref intersector));
					index.GetValuesLte(lt, ref vm);
					break;
				}
				default: throw new UnreachableException();
			}
			_first = false;
			return;
		}

		if (!Candidates.IsInitlized) Candidates = new ValueSet<TKey, DefaultKeyComparer<TKey>>();
		// Stack buffer for the non-first (intersect) branches' IncrementalIntersecter — avoids an
		// ArrayPool rent for candidate sets within the threshold. At most one branch runs per call.
		Span<int> buffer = stackalloc int[ValueSet<TKey, DefaultKeyComparer<TKey>>.StackAllocThreshold];
		switch (f) {
			case ((RangeValueType.ThanOrEqual, var gte), (RangeValueType.None, _)):
				if (_first) {
					var va = new ValueAdd<TIndexKey>(ref Candidates);
					index.GetValuesGte(gte, ref va);
				} else {
					var va = new ValueIntersect<TIndexKey>(ref Candidates, buffer);
					try {
						index.GetValuesGte(gte, ref va);
					} finally {
						va.Dispose();
					}
				}

				break;
			case ((RangeValueType.ThanOrEqual, var gte), (RangeValueType.Than, var lt)):
				if (_first) {
					var va = IndexSkip<TIndexKey>.Create(lt, new ValueAdd<TIndexKey>(ref Candidates));
					index.GetValuesBetween(gte, lt, ref va);
				} else {
					var va = IndexSkip<TIndexKey>.Create(lt, new ValueIntersect<TIndexKey>(ref Candidates, buffer));
					try {
						index.GetValuesBetween(gte, lt, ref va);
					} finally {
						va.Dispose();
					}
				}

				break;
			case ((RangeValueType.ThanOrEqual, var gte), (RangeValueType.ThanOrEqual, var lte)):
				if (_first) {
					var va = new ValueAdd<TIndexKey>(ref Candidates);
					index.GetValuesBetween(gte, lte, ref va);
				} else {
					var va = new ValueIntersect<TIndexKey>(ref Candidates, buffer);
					try {
						index.GetValuesBetween(gte, lte, ref va);
					} finally {
						va.Dispose();
					}
				}

				break;
			case ((RangeValueType.Than, var gt), (RangeValueType.None, _)):
				if (_first) {
					var va = IndexSkip<TIndexKey>.Create(gt, new ValueAdd<TIndexKey>(ref Candidates));
					index.GetValuesGte(gt, ref va);
					va.Dispose();
				} else {
					var va = IndexSkip<TIndexKey>.Create(gt, new ValueIntersect<TIndexKey>(ref Candidates, buffer));
					try {
						index.GetValuesGte(gt, ref va);
					} finally {
						va.Dispose();
					}
				}

				break;
			case ((RangeValueType.Than, var gt), (RangeValueType.Than, var lt)):
				if (_first) {
					var va = IndexSkip<TIndexKey>.Create(gt, lt, new ValueAdd<TIndexKey>(ref Candidates));
					index.GetValuesBetween(gt, lt, ref va);
				} else {
					var va = IndexSkip<TIndexKey>.Create(gt, lt, new ValueIntersect<TIndexKey>(ref Candidates, buffer));
					try {
						index.GetValuesBetween(gt, lt, ref va);
					} finally {
						va.Dispose();
					}
				}

				break;
			case ((RangeValueType.Than, var gt), (RangeValueType.ThanOrEqual, var lte)):
				if (_first) {
					var va = IndexSkip<TIndexKey>.Create(gt, new ValueAdd<TIndexKey>(ref Candidates));
					index.GetValuesBetween(gt, lte, ref va);
				} else {
					var va = IndexSkip<TIndexKey>.Create(gt, new ValueIntersect<TIndexKey>(ref Candidates, buffer));
					try {
						index.GetValuesBetween(gt, lte, ref va);
					} finally {
						va.Dispose();
					}
				}

				break;
			case ((RangeValueType.None, _), (RangeValueType.ThanOrEqual, var lte)):
				if (_first) {
					var va = new ValueAdd<TIndexKey>(ref Candidates);
					index.GetValuesLte(lte, ref va);
				} else {
					var va = new ValueIntersect<TIndexKey>(ref Candidates, buffer);
					try {
						index.GetValuesLte(lte, ref va);
					} finally {
						va.Dispose();
					}
				}

				break;
			case ((RangeValueType.None, _), (RangeValueType.Than, var lt)):
				if (_first) {
					var va = IndexSkip<TIndexKey>.Create(lt, new ValueAdd<TIndexKey>(ref Candidates));
					index.GetValuesLte(lt, ref va);
				} else {
					var va = IndexSkip<TIndexKey>.Create(lt, new ValueIntersect<TIndexKey>(ref Candidates, buffer));
					try {
						index.GetValuesLte(lt, ref va);
					} finally {
						va.Dispose();
					}
				}

				break;
			default: throw new UnreachableException();
		}

		_first = false;
	}

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(CacheKeySetIndex<TKey, TValue> index) {
		if (_isIntersecter) {
			ref var intersector = ref _incrementalIntersecter.Value;
			if (intersector.IsCleared) {
				_first = false;
				return;
			}
			index.IntersectKeysWith(ref intersector);
			_first = false;
			return;
		}

		if (!Candidates.IsInitlized) {
			Candidates = new ValueSet<TKey, DefaultKeyComparer<TKey>>();
		}

		if (_first) {
			index.AddKeyTo(ref Candidates);
		} else {
			index.IntersectKeysWith(ref Candidates);
		}

		_first = false;
	}

	#endregion

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.WhereInternal(Predicate<TValue> predicate) {
		var currentFilter = _filter;
		_filter = currentFilter == null ? predicate : Compose(currentFilter, predicate);
	}

	// The composing lambda lives in its own method: Roslyn allocates a lambda's display class at the
	// entry of the method that contains it, so an inline `v => current(v) && next(v)` cost 32 B on
	// every Where, including a first Where that never composes. NoInlining keeps the JIT from hoisting
	// the allocation back into the caller.
	[MethodImpl(MethodImplOptions.NoInlining)]
	private static Predicate<TValue> Compose(Predicate<TValue> current, Predicate<TValue> next)
		=> v => current(v) && next(v);

	internal int Count() {
		if (_disposed)
			throw new ObjectDisposedException(nameof(CacheQueryBuilderCoreCombined<TKey, TValue>));

		try {
			if (!Candidates.IsInitlized)
				return _filter == null
					? _dataCache.Count
					: _dataCache.CountAllValues(_filter);

			return Candidates.Count == 0
				? 0
				: _dataCache.TryCount(ref Candidates, _filter);
		} finally {
			Dispose();
		}
	}


	internal void Execute<TContainer>(ref TContainer container)
		where TContainer : struct, IResultContainerInitializer<TKey, TValue>, allows ref struct {
		if (_disposed)
			throw new ObjectDisposedException(
				nameof(CacheQueryBuilderCoreCombined<TKey, TValue>));

		try {
			if (!Candidates.IsInitlized) {
				_dataCache.EnumerateAllValuesInit(ref container, _filter);
				return;
			}

			if (Candidates.Count == 0)
				return;

			container.Init(Candidates.Count);

			var actualCount = _dataCache.TryGet(ref container, ref Candidates, _filter);
			container.Seal(actualCount);
		} finally {
			Dispose();
		}
	}


	public void Dispose() {
		if (_disposed) return;
		Candidates.Dispose();
		_disposed = true;
	}

	#region Nested helper types

	private static class IndexSkip<TIndexKey>
		where TIndexKey : IComparable<TIndexKey> {
		public static IndexSkip<TIndexKey, TAgg> Create<TAgg>(TIndexKey index, TAgg agg)
			where TAgg : struct, PooledBTree<TIndexKey, TKey>.IResultAggregator, allows ref struct =>
			new(agg, index);

		public static IndecesSkip<TIndexKey, TAgg> Create<TAgg>(TIndexKey index, TIndexKey index2, TAgg agg)
			where TAgg : struct, PooledBTree<TIndexKey, TKey>.IResultAggregator, allows ref struct =>
			new(agg, index, index2);
	}

	private ref struct IndexSkip<TIndexKey, TAgg> : PooledBTree<TIndexKey, TKey>.IResultAggregator
		where TAgg : struct, PooledBTree<TIndexKey, TKey>.IResultAggregator, allows ref struct
		where TIndexKey : IComparable<TIndexKey> {
		private readonly TIndexKey _value;
		private TAgg _agg;

		public IndexSkip(TAgg agg, TIndexKey value) {
			_agg = agg;
			_value = value;
		}

		public void Add(TIndexKey index, TKey value) {
			if (index.CompareTo(_value) != 0)
				_agg.Add(index, value);
		}

		public void Dispose() => _agg.Dispose();
	}

	private ref struct IndecesSkip<TIndexKey, TAgg> : PooledBTree<TIndexKey, TKey>.IResultAggregator
		where TAgg : struct, PooledBTree<TIndexKey, TKey>.IResultAggregator, allows ref struct
		where TIndexKey : IComparable<TIndexKey> {
		private readonly TIndexKey _value1;
		private readonly TIndexKey _value2;
		private TAgg _agg;

		public IndecesSkip(TAgg agg, TIndexKey value1, TIndexKey value2) {
			_agg = agg;
			_value1 = value1;
			_value2 = value2;
		}

		public void Add(TIndexKey index, TKey value) {
			if (index.CompareTo(_value1) != 0 && index.CompareTo(_value2) != 0)
				_agg.Add(index, value);
		}

		public void Dispose() => _agg.Dispose();
	}

	private ref struct ValueAdd<TIndexKey> : PooledBTree<TIndexKey, TKey>.IResultAggregator
		where TIndexKey : IComparable<TIndexKey> {
		private static TIndexKey _dummyMax = default!;

		private ref ValueSet<TKey, DefaultKeyComparer<TKey>> _candidates;
		private readonly ref TIndexKey _max;

		public ValueAdd(ref ValueSet<TKey, DefaultKeyComparer<TKey>> candidates, ref TIndexKey max) {
			_candidates = ref candidates;
			_max = ref max;
		}

		public ValueAdd(ref ValueSet<TKey, DefaultKeyComparer<TKey>> candidates) {
			_candidates = ref candidates;
			_max = ref _dummyMax;
		}

		public void Add(TIndexKey index, TKey value) {
			_max = index;
			_candidates.Add(value);
		}

		public void Dispose() {
		}
	}

	private ref struct ValueIntersect<TIndexKey> : PooledBTree<TIndexKey, TKey>.IResultAggregator
		where TIndexKey : IComparable<TIndexKey> {
		private static TIndexKey _dummyMax = default!;
		private ValueSet<TKey, DefaultKeyComparer<TKey>>.IncrementalIntersecter _intersecter;
		private readonly ref TIndexKey _max;

		public ValueIntersect(ref ValueSet<TKey, DefaultKeyComparer<TKey>> candidates, Span<int> buffer) {
			_intersecter = new ValueSet<TKey, DefaultKeyComparer<TKey>>.IncrementalIntersecter(ref candidates, buffer);
			_max = ref _dummyMax;
		}

		public ValueIntersect(ref ValueSet<TKey, DefaultKeyComparer<TKey>> candidates, Span<int> buffer, ref TIndexKey max) {
			_intersecter = new ValueSet<TKey, DefaultKeyComparer<TKey>>.IncrementalIntersecter(ref candidates, buffer);
			_max = ref max;
		}

		public void Add(TIndexKey index, TKey value) {
			_max = index;
			_intersecter.IntersectWith(value);
		}

		public void Dispose() => _intersecter.Dispose();
	}

	// Aggregator for intersecter-mode (Or branches): marks bits on an externally-owned
	// IncrementalIntersecter for each (index, key) the BTree walk emits. The intersecter
	// is held by value — its bitmap is a Span<int> over caller-owned memory, so marks
	// propagate. No sweep on Dispose — lifecycle owned by the caller (OrWith).
	private ref struct ValueMark<TIndexKey> : PooledBTree<TIndexKey, TKey>.IResultAggregator
		where TIndexKey : IComparable<TIndexKey> {
		private static TIndexKey _dummyMax = default!;
		private ValueSet<TKey, DefaultKeyComparer<TKey>>.IncrementalIntersecter _intersecter;
		private readonly ref TIndexKey _max;

		public ValueMark(ref ValueSet<TKey, DefaultKeyComparer<TKey>>.IncrementalIntersecter intersecter) {
			_intersecter = intersecter;
			_max = ref _dummyMax;
		}

		public ValueMark(ref ValueSet<TKey, DefaultKeyComparer<TKey>>.IncrementalIntersecter intersecter, ref TIndexKey max) {
			_intersecter = intersecter;
			_max = ref max;
		}

		public void Add(TIndexKey index, TKey value) {
			_max = index;
			_intersecter.IntersectWith(value);
		}

		public void Dispose() { }
	}

	#endregion

	private ref struct InitContainer: IResultContainerInitializer<TKey, TValue> {
		private ref ValueSet<TKey, DefaultKeyComparer<TKey>> _candidates;

		public InitContainer(ref ValueSet<TKey, DefaultKeyComparer<TKey>> candidates) {
			_candidates = ref candidates;
		}

		public int Add(TKey foreignKey, TValue result) => _candidates.Add(foreignKey) ? 1 : 0;

		public int TotalCount { get; }
		public void Init(int maxCount) => _candidates = new ValueSet<TKey, DefaultKeyComparer<TKey>>(maxCount);

		public void Seal(int actualCount) { }
	}

	// Collects the candidate keys whose value passes the filter into a fresh set, so the set being
	// walked is never mutated underneath the walk.
	private ref struct FilterCandidatesContainer : IResultContainerInitializer<TKey, TValue> {
		private ValueSet<TKey, DefaultKeyComparer<TKey>> _survivors;

		public FilterCandidatesContainer(int capacity) {
			_survivors = new ValueSet<TKey, DefaultKeyComparer<TKey>>(capacity);
		}

		public ValueSet<TKey, DefaultKeyComparer<TKey>> Survivors => _survivors;

		public int TotalCount { get; }
		public int Add(TKey foreignKey, TValue result) => _survivors.Add(foreignKey) ? 1 : 0;
		// Pre-sized from the candidate count in the ctor — the walk must not swap the set out.
		public void Init(int maxCount) { }
		public void Seal(int actualCount) { }
	}

	// Auto-seeded candidate sets are filtered at seed time (EnumerateAllValuesInit takes _filter),
	// index-seeded ones are not. An inner join narrows on whatever it is handed and retains a slot
	// for every candidate with a right match — including lefts the filter rejects. The outer base
	// walk then never writes those rows' Left, leaving rows with a default Left and Count greater
	// than TotalCount. Equalizing the two seeding routes here is the root fix: no resolver ever
	// sees a candidate the filter would reject.
	[MethodImpl(MethodImplOptions.NoInlining)]
	private void FilterSeededCandidates() {
		var container = new FilterCandidatesContainer(Candidates.Count);
		_ = _dataCache.TryGet(ref container, ref Candidates, _filter);
		var stale = Candidates;
		Candidates = container.Survivors;
		stale.Dispose();
	}

	[UnscopedRef]
	ref ValueSet<TKey1, DefaultKeyComparer<TKey1>> IUnsafeCandidatesExecutor.GetCandidates<TKey1>() {
		if (!Candidates.IsInitlized) {
			var initContainer = new InitContainer(ref Candidates);
			_dataCache.EnumerateAllValuesInit(ref initContainer, _filter);
			// An empty store never calls Init, so the set would stay unseeded and the NEXT call would seed
			// again — every inner resolver calls this, after the result map was sized from the first answer.
			// A left written in between then reached a resolver with a zero-capacity map ("ValueDictionary
			// capacity exceeded"), and a Count() fell back to counting the whole cache. Seed once: an empty
			// store is an empty candidate set for the rest of this execution. Inline storage, nothing rented.
			if (!Candidates.IsInitlized)
				Candidates = new ValueSet<TKey, DefaultKeyComparer<TKey>>();
		} else if (_filter is not null && !_candidatesFiltered) {
			_candidatesFiltered = true;
			FilterSeededCandidates();
		}

		return ref Unsafe.As<ValueSet<TKey, DefaultKeyComparer<TKey>>, ValueSet<TKey1, DefaultKeyComparer<TKey1>>>(ref Unsafe.AsRef(in Candidates));
	}
}


/// <summary>
/// Paired variant of <see cref="CacheQueryBuilderCoreCombined{TKey,TValue}"/> that stores
/// candidates as <see cref="ValueSet{T, TKeyComparer}"/> of <see cref="JoinedKeyPair{TLeft,TKey}"/>.
/// After construction the candidate set is pre-seeded (typically via <c>UseIndexAsPairs</c>)
/// and all subsequent <c>UseIndex</c> calls are intersect-only — they never add new pairs.
/// </summary>
public struct PairedCacheQueryBuilderCoreCombined<TLeft, TKey, TValue>
	: IDisposable, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>,
	  IOrCapable<TKey, TValue, PairedCacheQueryBuilderCoreCombined<TLeft, TKey, TValue>>
	where TLeft : notnull
	where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
	where TKey : notnull, IEquatable<TKey> {

	internal readonly InMemoryDataCache<TKey, TValue> _dataCache;
	private Predicate<TValue>? _filter;
	private bool _disposed;
	private bool _isIntersecter;
	internal bool _first;
	// Probe mode (frozen build only, never an execution): every narrowing returns having counted itself
	// instead of touching the candidates, so applying a join's filter callback to a probe core reports
	// what the callback configured — the composed Where predicate, and whether anything narrowed by index.
	// A callback that only filtered by value is then a per-right check the fused JoinOne fill can run
	// itself (design §7.1; the frozen fill's filtered shapes). Counting rather than a bool keeps the
	// completeness test (FrozenFusedFilterProbeTests) able to say WHICH call was seen.
	private readonly bool _probe;
	internal int _narrowings;
	internal ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>> _candidates;
	internal RefHolder<ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.IncrementalIntersecter<TKey, JoinedKeyPair<TLeft, TKey>.IntoTrait>> _incrementalIntersecter;

	// Stub field — returned by the ICandidatesExecutor.Candidates getter which is only
	// used by the unpaired code paths (joins walk paired sets directly via ExecuteBase).
	private static ValueSet<TKey, DefaultKeyComparer<TKey>> _stubKeys;

	ref ValueSet<TKey, DefaultKeyComparer<TKey>> ICandidatesExecutor<TKey, TValue>.Candidates {
		[UnscopedRef] get => ref _stubKeys;
	}

void ICandidatesExecutor<TKey, TValue>.ExecuteBase<TContainer>(ref TContainer c) => Execute(ref c);
	int ICandidatesExecutor<TKey, TValue>.CountBase() => 0; // stub — not needed in Phase α

	// The paired core is a join's right side: it never sits under an indexed-inner phase as the left
	// executor, so these exist for the interface and keep its one-shot contract.
	ConcurrentCacheStore<TKey, TValue> ICandidatesExecutor<TKey, TValue>.BaseStore => _dataCache.Store;
	Predicate<TValue>? ICandidatesExecutor<TKey, TValue>.BaseFilter => _filter;

	void ICandidatesExecutor<TKey, TValue>.ConsumeBase() {
		if (_disposed)
			throw new ObjectDisposedException(nameof(PairedCacheQueryBuilderCoreCombined<TLeft, TKey, TValue>));

		Dispose();
	}

	/// <summary>
	/// Constructs with a pre-seeded candidate set.  The caller (typically <c>UseIndexAsPairs</c>)
	/// is responsible for creating and populating the set.
	/// </summary>
	internal PairedCacheQueryBuilderCoreCombined(
		InMemoryDataCache<TKey, TValue> dataCache,
		ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>> seededCandidates) {
		_dataCache = dataCache;
		_filter = null;
		_disposed = false;
		_first = false; // paired is always seeded
		_isIntersecter = false;
		_candidates = seededCandidates;
		_probe = false;
		_narrowings = 0;
	}

	/// <summary>
	///   A core that narrows nothing and counts every attempt: the frozen planner applies a join's filter
	///   callback to it once at build to learn whether the callback is a pure value predicate. It owns no
	///   candidate set and rents nothing, so it needs no disposal.
	/// </summary>
	internal PairedCacheQueryBuilderCoreCombined(InMemoryDataCache<TKey, TValue> dataCache, bool probe) {
		_dataCache = dataCache;
		_filter = null;
		_disposed = false;
		_first = false;
		_isIntersecter = false;
		_probe = probe;
		_narrowings = 0;
	}

	/// <summary>
	///   What a probe run saw: the callback's composed <c>Where</c> predicate, and <c>false</c> when it also
	///   narrowed by index (or opened an <c>Or</c>) — which no per-right check can reproduce, so such a join
	///   keeps its paired read.
	/// </summary>
	internal bool TryGetProbedPredicate(out Predicate<TValue>? predicate) {
		predicate = _filter;
		return _narrowings == 0;
	}

	/// <summary>
	/// Intersecter-mode ctor: branch executor inside a paired Or branch. Operates on a
	/// shared external intersecter over outer's paired _candidates.
	/// </summary>
	internal PairedCacheQueryBuilderCoreCombined(
		InMemoryDataCache<TKey, TValue> dataCache,
		ref ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.IncrementalIntersecter<TKey, JoinedKeyPair<TLeft, TKey>.IntoTrait> incrementalIntersecter) {
		_dataCache = dataCache;
		_filter = null;
		_disposed = false;
		_first = true;
		_incrementalIntersecter = new RefHolder<ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.IncrementalIntersecter<TKey, JoinedKeyPair<TLeft, TKey>.IntoTrait>>(ref incrementalIntersecter);
		_isIntersecter = true;
		_probe = false;
		_narrowings = 0;
	}

	#region IOrCapable<PairedCacheQueryBuilderCoreCombined<TLeft, TKey, TValue>>

	[UnscopedRef]
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.IncrementalIntersecter<TKey, JoinedKeyPair<TLeft, TKey>.IntoTrait> CreateIntersecter(Span<int> buffer)
		=> _isIntersecter
			? _incrementalIntersecter.Value.CreateChild(buffer)
			: new ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.IncrementalIntersecter<TKey, JoinedKeyPair<TLeft, TKey>.IntoTrait>(
				JoinedKeyPair<TLeft, TKey>.Into, ref _candidates, buffer);

	public void OrWith<TCache, TResolverChain, TResult, TBranch>(in NarrowOnlyQuery<TCache> narrowOnly, TResolverChain resolverChain,
		in TBranch b1, in TBranch b2)
		where TResolverChain : struct, IResolvers
		where TBranch : struct, IOrBranch<CacheQueryBuilderCombined<NarrowOnlyQuery<TCache>, PairedCacheQueryBuilderCoreCombined<TLeft, TKey, TValue>, TKey, TValue, TResolverChain, TResult>> {
		if (_probe) { _narrowings++; return; }

		if (_probe) { _narrowings++; return; }
		Span<int> twoBuffers = stackalloc int[ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.StackAllocThreshold * 2];
		var buffer1 = twoBuffers[..ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.StackAllocThreshold];
		var buffer2 = twoBuffers[ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.StackAllocThreshold..];

		var intersector1 = CreateIntersecter(buffer1);
		var executor1 = new PairedCacheQueryBuilderCoreCombined<TLeft, TKey, TValue>(_dataCache, ref intersector1);
		var b1Builder = new CacheQueryBuilderCombined<NarrowOnlyQuery<TCache>, PairedCacheQueryBuilderCoreCombined<TLeft, TKey, TValue>, TKey, TValue, TResolverChain, TResult>(
			narrowOnly, executor1, resolverChain, 0);

		var intersector2 = CreateIntersecter(buffer2);
		var executor2 = new PairedCacheQueryBuilderCoreCombined<TLeft, TKey, TValue>(_dataCache, ref intersector2);
		var b2Builder = new CacheQueryBuilderCombined<NarrowOnlyQuery<TCache>, PairedCacheQueryBuilderCoreCombined<TLeft, TKey, TValue>, TKey, TValue, TResolverChain, TResult>(
			narrowOnly, executor2, resolverChain, 0);

		try {
			b1Builder = b1.Apply(b1Builder);
			b2Builder = b2.Apply(b2Builder);

			intersector1.Union(ref intersector2);
			if (_isIntersecter)
				_incrementalIntersecter.Value.Union(intersector1.Bits);
		} finally {
			intersector1.Dispose(!_isIntersecter && (!b1Builder._leftQuery._first || !b2Builder._leftQuery._first));
			intersector2.Dispose(false);
		}
	}

	#endregion

	#region UseIndex methods — intersect-only against the pre-seeded paired set

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal<TIndexKey>(
		CacheKeyValueIndex<TKey, TValue, TIndexKey> index,
		TIndexKey value) {
		if (_probe) { _narrowings++; return; }
		if (_isIntersecter) {
			ref var intersector = ref _incrementalIntersecter.Value;
			if (intersector.IsCleared) return;
			if (!index.TryGetValue(value, out var key)) {
				intersector.Clear();
			} else if (_first) {
				intersector.IntersectWith(key);
			} else {
				intersector.RetainOnly(key);
			}
			_first = false;
			return;
		}

		// Direct mode: mark-and-sweep via fresh intersecter; sweep on dispose.
		Span<int> stack = stackalloc int[ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.StackAllocThreshold];
		using var intersecter = new ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.IncrementalIntersecter<TKey, JoinedKeyPair<TLeft, TKey>.IntoTrait>(
			JoinedKeyPair<TLeft, TKey>.Into, ref _candidates, stack);
		if (index.TryGetValue(value, out var k))
			intersecter.IntersectWith(k);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal<TIndexKey>(
		CacheKeyValueIndex<TKey, TValue, TIndexKey> index,
		List<TIndexKey> values) {
		// Guarded here rather than left to the span overload: the cast to the interface boxes this struct,
		// so the probe counter the boxed copy bumps is thrown away with the copy.
		if (_probe) { _narrowings++; return; }
		((ICandidatesFilterer<TKey, TValue>)this).UseIndexInternal(index, CollectionsMarshal.AsSpan(values));
	}

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal<TIndexKey>(
		CacheKeyValueIndex<TKey, TValue, TIndexKey> index,
		ReadOnlySpan<TIndexKey> values) {
		if (_probe) { _narrowings++; return; }
		if (_isIntersecter) {
			ref var intersector = ref _incrementalIntersecter.Value;
			if (intersector.IsCleared) return;
			if (values.Length == 0) {
				intersector.Clear();
			} else if (_first) {
				foreach (var v in values)
					if (index.TryGetValue(v, out var key))
						intersector.IntersectWith(key);
			} else if (values.Length == 1) {
				if (index.TryGetValue(values[0], out var key))
					intersector.RetainOnly(key);
				else
					intersector.Clear();
			} else {
				// Multi-value prune: mark union into sub-bitmap, AND into main.
				Span<int> subBuf = stackalloc int[ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.StackAllocThreshold];
				var sub = CreateIntersecter(subBuf);
				try {
					foreach (var v in values)
						if (index.TryGetValue(v, out var key))
							sub.IntersectWith(key);
					intersector.Intersect(sub.Bits);
				} finally {
					sub.Dispose(false);
				}
			}
			_first = false;
			return;
		}

		// Direct mode: mark-and-sweep against _candidates.
		if (values.Length == 0) {
			_candidates.Clear();
			return;
		}
		Span<int> stack = stackalloc int[ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.StackAllocThreshold];
		using var intersecter = new ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.IncrementalIntersecter<TKey, JoinedKeyPair<TLeft, TKey>.IntoTrait>(
			JoinedKeyPair<TLeft, TKey>.Into, ref _candidates, stack);
		foreach (var v in values)
			if (index.TryGetValue(v, out var k))
				intersecter.IntersectWith(k);
	}

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal<TIndexKey>(
		CacheKeyValueListIndex<TKey, TValue, TIndexKey> index,
		TIndexKey value) {
		if (_probe) { _narrowings++; return; }
		if (_isIntersecter) {
			ref var intersector = ref _incrementalIntersecter.Value;
			if (intersector.IsCleared) return;
			var pooled = index.GetValuesUnsafe(value);
			if (pooled.IsEmpty) {
				intersector.Clear();
			} else if (_first) {
				intersector.IntersectWith(pooled);
			} else {
				intersector.RetainOnly(pooled);
			}
			_first = false;
			return;
		}

		// Direct intersect against the index's stored PooledSet — no temp allocation.
		_candidates.IntersectWith<TKey, JoinedKeyPair<TLeft, TKey>.IntoTrait>(
			JoinedKeyPair<TLeft, TKey>.Into,
			index.GetValuesUnsafe(value));
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal<TIndexKey>(
		CacheKeyValueListIndex<TKey, TValue, TIndexKey> index,
		List<TIndexKey> values) {
		// Guarded here rather than left to the span overload: the cast to the interface boxes this struct,
		// so the probe counter the boxed copy bumps is thrown away with the copy.
		if (_probe) { _narrowings++; return; }
		((ICandidatesFilterer<TKey, TValue>)this).UseIndexInternal(index, CollectionsMarshal.AsSpan(values));
	}

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal<TIndexKey>(
		CacheKeyValueListIndex<TKey, TValue, TIndexKey> index,
		ReadOnlySpan<TIndexKey> values) {
		if (_probe) { _narrowings++; return; }
		if (_isIntersecter) {
			ref var intersector = ref _incrementalIntersecter.Value;
			if (intersector.IsCleared) return;
			if (values.Length == 0) {
				intersector.Clear();
			} else if (_first) {
				foreach (var v in values) {
					var pooled = index.GetValuesUnsafe(v);
					if (!pooled.IsEmpty) intersector.IntersectWith(pooled);
				}
			} else if (values.Length == 1) {
				var pooled = index.GetValuesUnsafe(values[0]);
				if (pooled.IsEmpty) intersector.Clear();
				else intersector.RetainOnly(pooled);
			} else {
				// Multi-value prune: mark union into sub-bitmap, AND into main.
				Span<int> subBuf = stackalloc int[ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.StackAllocThreshold];
				var sub = CreateIntersecter(subBuf);
				try {
					foreach (var v in values) {
						var pooled = index.GetValuesUnsafe(v);
						if (!pooled.IsEmpty) sub.IntersectWith(pooled);
					}
					intersector.Intersect(sub.Bits);
				} finally {
					sub.Dispose(false);
				}
			}
			_first = false;
			return;
		}

		// Direct mode.
		if (values.Length == 0)
			return;

		if (values.Length == 1) {
			_candidates.IntersectWith<TKey, JoinedKeyPair<TLeft, TKey>.IntoTrait>(
				JoinedKeyPair<TLeft, TKey>.Into,
				index.GetValuesUnsafe(values[0]));
			return;
		}

		Span<int> stack = stackalloc int[ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.StackAllocThreshold];
		using var intersecter = new ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.IncrementalIntersecter<TKey, JoinedKeyPair<TLeft, TKey>.IntoTrait>(
			JoinedKeyPair<TLeft, TKey>.Into, ref _candidates, stack);
		foreach (var v in values) {
			var pooled = index.GetValuesUnsafe(v);
			if (!pooled.IsEmpty)
				intersecter.IntersectWith(pooled);
		}
	}

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal<TIndexKey, TOtherValue>(
		CacheKeyValueListIndex<TKey, TValue, TIndexKey> index,
		ReadOnlySpan<TOtherValue> values,
		Func<TOtherValue, TIndexKey> keySelector) {
		if (_probe) { _narrowings++; return; }
		if (_isIntersecter) {
			ref var intersector = ref _incrementalIntersecter.Value;
			if (intersector.IsCleared) return;
			if (values.Length == 0) {
				intersector.Clear();
			} else if (_first) {
				foreach (var v in values) {
					var pooled = index.GetValuesUnsafe(keySelector(v));
					if (!pooled.IsEmpty) intersector.IntersectWith(pooled);
				}
			} else if (values.Length == 1) {
				var pooled = index.GetValuesUnsafe(keySelector(values[0]));
				if (pooled.IsEmpty) intersector.Clear();
				else intersector.RetainOnly(pooled);
			} else {
				Span<int> subBuf = stackalloc int[ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.StackAllocThreshold];
				var sub = CreateIntersecter(subBuf);
				try {
					foreach (var v in values) {
						var pooled = index.GetValuesUnsafe(keySelector(v));
						if (!pooled.IsEmpty) sub.IntersectWith(pooled);
					}
					intersector.Intersect(sub.Bits);
				} finally {
					sub.Dispose(false);
				}
			}
			_first = false;
			return;
		}

		// Direct mode.
		if (values.Length == 0)
			return;

		if (values.Length == 1) {
			_candidates.IntersectWith<TKey, JoinedKeyPair<TLeft, TKey>.IntoTrait>(
				JoinedKeyPair<TLeft, TKey>.Into,
				index.GetValuesUnsafe(keySelector(values[0])));
			return;
		}

		Span<int> stack = stackalloc int[ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.StackAllocThreshold];
		using var intersecter = new ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.IncrementalIntersecter<TKey, JoinedKeyPair<TLeft, TKey>.IntoTrait>(
			JoinedKeyPair<TLeft, TKey>.Into, ref _candidates, stack);
		foreach (var v in values) {
			var pooled = index.GetValuesUnsafe(keySelector(v));
			if (!pooled.IsEmpty)
				intersecter.IntersectWith(pooled);
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
		DateTime updatedAfter) =>
		UseIndexInternalLastUpdated(lastUpdatedIndex.Index, new DateTimeOffset(updatedAfter).ToUnixTimeMilliseconds());

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
		DateTimeOffset updatedAfter) =>
		UseIndexInternalLastUpdated(lastUpdatedIndex.Index, updatedAfter.ToUnixTimeMilliseconds());

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
		long updatedAfter) =>
		UseIndexInternalLastUpdated(lastUpdatedIndex.Index, updatedAfter);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
		long updatedAfter,
		out long max) {
		max = 0;
		if (_probe) { _narrowings++; return; }
		UseIndexInternalLastUpdated(lastUpdatedIndex.Index, updatedAfter);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		DateTime updatedAfter) =>
		UseIndexInternalLastUpdated(lastUpdatedIndex, new DateTimeOffset(updatedAfter).ToUnixTimeMilliseconds());

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		DateTimeOffset updatedAfter) =>
		UseIndexInternalLastUpdated(lastUpdatedIndex, updatedAfter.ToUnixTimeMilliseconds());

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		long updatedAfter) =>
		UseIndexInternalLastUpdated(lastUpdatedIndex, updatedAfter);

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		DateTime updatedAfter,
		out long max) {
		max = 0;
		if (_probe) { _narrowings++; return; }
		UseIndexInternalLastUpdated(lastUpdatedIndex, new DateTimeOffset(updatedAfter).ToUnixTimeMilliseconds());
	}

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		DateTimeOffset updatedAfter,
		out long max) {
		max = 0;
		if (_probe) { _narrowings++; return; }
		UseIndexInternalLastUpdated(lastUpdatedIndex, updatedAfter.ToUnixTimeMilliseconds());
	}

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		long updatedAfter,
		out long max) {
		max = 0;
		if (_probe) { _narrowings++; return; }
		UseIndexInternalLastUpdated(lastUpdatedIndex, updatedAfter);
	}

	private void UseIndexInternalLastUpdated(LastUpdatedIndex<TKey> lastUpdatedIndex, long updatedAfter) {
		if (_probe) { _narrowings++; return; }
		if (_isIntersecter) {
			ref var intersector = ref _incrementalIntersecter.Value;
			if (intersector.IsCleared) { _first = false; return; }
			long dummyMax = 0;
			if (_first) {
				var va = new PairedValueMark<long>(intersector, ref dummyMax);
				lastUpdatedIndex.GetValuesGt(updatedAfter, ref va);
			} else {
				Span<int> subBuf = stackalloc int[ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.StackAllocThreshold];
				var sub = CreateIntersecter(subBuf);
				try {
					var va = new PairedValueMark<long>(sub, ref dummyMax);
					lastUpdatedIndex.GetValuesGt(updatedAfter, ref va);
					intersector.Intersect(sub.Bits);
				} finally {
					sub.Dispose(false);
				}
			}
			_first = false;
			return;
		}

		// Direct mode: mark-and-sweep via fresh intersecter.
		Span<int> stack = stackalloc int[ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.StackAllocThreshold];
		using var intersecter = new ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.IncrementalIntersecter<TKey, JoinedKeyPair<TLeft, TKey>.IntoTrait>(
			JoinedKeyPair<TLeft, TKey>.Into, ref _candidates, stack);
		long dm = 0;
		var pv = new PairedValueMark<long>(intersecter, ref dm);
		lastUpdatedIndex.GetValuesGt(updatedAfter, ref pv);
	}

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
		DateTime updatedAfter,
		DateTime updatedUntilInclusive) =>
		UseIndexInternalLastUpdatedRange(lastUpdatedIndex.Index,
			new DateTimeOffset(updatedAfter).ToUnixTimeMilliseconds(),
			new DateTimeOffset(updatedUntilInclusive).ToUnixTimeMilliseconds());

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
		DateTimeOffset updatedAfter,
		DateTimeOffset updatedUntilInclusive) =>
		UseIndexInternalLastUpdatedRange(lastUpdatedIndex.Index,
			updatedAfter.ToUnixTimeMilliseconds(),
			updatedUntilInclusive.ToUnixTimeMilliseconds());

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
		long updatedAfter,
		long updatedUntilInclusive) =>
		UseIndexInternalLastUpdatedRange(lastUpdatedIndex.Index, updatedAfter, updatedUntilInclusive);

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		DateTime updatedAfter,
		DateTime updatedUntilInclusive) =>
		UseIndexInternalLastUpdatedRange(lastUpdatedIndex,
			new DateTimeOffset(updatedAfter).ToUnixTimeMilliseconds(),
			new DateTimeOffset(updatedUntilInclusive).ToUnixTimeMilliseconds());

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		DateTimeOffset updatedAfter,
		DateTimeOffset updatedUntilInclusive) =>
		UseIndexInternalLastUpdatedRange(lastUpdatedIndex,
			updatedAfter.ToUnixTimeMilliseconds(),
			updatedUntilInclusive.ToUnixTimeMilliseconds());

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		long updatedAfter,
		long updatedUntilInclusive) =>
		UseIndexInternalLastUpdatedRange(lastUpdatedIndex, updatedAfter, updatedUntilInclusive);

	private void UseIndexInternalLastUpdatedRange(
		LastUpdatedIndex<TKey> lastUpdatedIndex,
		long updatedAfter,
		long updatedUntilInclusive) {
		if (_probe) { _narrowings++; return; }
		if (_isIntersecter) {
			ref var intersector = ref _incrementalIntersecter.Value;
			if (intersector.IsCleared) { _first = false; return; }
			if (_first) {
				var va = PairedIndexSkip<long>.Create(updatedAfter, new PairedValueMark<long>(intersector));
				lastUpdatedIndex.GetValuesBetween(updatedAfter, updatedUntilInclusive, ref va);
			} else {
				Span<int> subBuf = stackalloc int[ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.StackAllocThreshold];
				var sub = CreateIntersecter(subBuf);
				try {
					var va = PairedIndexSkip<long>.Create(updatedAfter, new PairedValueMark<long>(sub));
					lastUpdatedIndex.GetValuesBetween(updatedAfter, updatedUntilInclusive, ref va);
					intersector.Intersect(sub.Bits);
				} finally {
					sub.Dispose(false);
				}
			}
			_first = false;
			return;
		}

		// Direct mode.
		Span<int> stack = stackalloc int[ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.StackAllocThreshold];
		using var intersecter = new ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.IncrementalIntersecter<TKey, JoinedKeyPair<TLeft, TKey>.IntoTrait>(
			JoinedKeyPair<TLeft, TKey>.Into, ref _candidates, stack);
		var pv = PairedIndexSkip<long>.Create(updatedAfter, new PairedValueMark<long>(intersecter));
		lastUpdatedIndex.GetValuesBetween(updatedAfter, updatedUntilInclusive, ref pv);
	}

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal<TIndexKey, TQueryBuilder>(
		CacheRangeIndex<TKey, TValue, TIndexKey> index,
		Func<RangeQueryBuilder<TIndexKey>, TQueryBuilder> rangeBuilder) =>
		UseIndexCoreRange(index, rangeBuilder(new RangeQueryBuilder<TIndexKey>()));

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal<TIndexKey, TQueryBuilder, TArgs>(
		CacheRangeIndex<TKey, TValue, TIndexKey> index,
		Func<RangeQueryBuilder<TIndexKey>, TArgs, TQueryBuilder> rangeBuilder,
		TArgs args) =>
		UseIndexCoreRange(index, rangeBuilder(new RangeQueryBuilder<TIndexKey>(), args));

	private void UseIndexCoreRange<TIndexKey, TQueryBuilder>(
		CacheRangeIndex<TKey, TValue, TIndexKey> index, TQueryBuilder f)
		where TQueryBuilder : struct, IRangeQueryBuilder<TIndexKey>
		where TIndexKey : IComparable<TIndexKey> {
		if (_probe) { _narrowings++; return; }
		if (_isIntersecter) {
			ref var intersector = ref _incrementalIntersecter.Value;
			if (intersector.IsCleared) { _first = false; return; }
			if (_first) {
				DispatchPairedRangeMark(index, f, ref intersector);
			} else {
				Span<int> subBuf = stackalloc int[ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.StackAllocThreshold];
				var sub = CreateIntersecter(subBuf);
				try {
					DispatchPairedRangeMark(index, f, ref sub);
					intersector.Intersect(sub.Bits);
				} finally {
					sub.Dispose(false);
				}
			}
			_first = false;
			return;
		}

		// Direct mode: fresh intersecter on _candidates, sweep on dispose.
		Span<int> stack = stackalloc int[ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.StackAllocThreshold];
		var intersecter = new ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.IncrementalIntersecter<TKey, JoinedKeyPair<TLeft, TKey>.IntoTrait>(
			JoinedKeyPair<TLeft, TKey>.Into, ref _candidates, stack);
		try {
			DispatchPairedRangeMark(index, f, ref intersecter);
		} finally {
			intersecter.Dispose();
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static void DispatchPairedRangeMark<TIndexKey, TQueryBuilder>(
		CacheRangeIndex<TKey, TValue, TIndexKey> index,
		TQueryBuilder f,
		scoped ref ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.IncrementalIntersecter<TKey, JoinedKeyPair<TLeft, TKey>.IntoTrait> intersecter)
		where TQueryBuilder : struct, IRangeQueryBuilder<TIndexKey>
		where TIndexKey : IComparable<TIndexKey> {
		switch (f) {
			case ((RangeValueType.ThanOrEqual, var gte), (RangeValueType.None, _)): {
				var va = new PairedValueMark<TIndexKey>(intersecter);
				index.GetValuesGte(gte, ref va);
				break;
			}
			case ((RangeValueType.ThanOrEqual, var gte), (RangeValueType.Than, var lt)): {
				var va = PairedIndexSkip<TIndexKey>.Create(lt, new PairedValueMark<TIndexKey>(intersecter));
				index.GetValuesBetween(gte, lt, ref va);
				break;
			}
			case ((RangeValueType.ThanOrEqual, var gte), (RangeValueType.ThanOrEqual, var lte)): {
				var va = new PairedValueMark<TIndexKey>(intersecter);
				index.GetValuesBetween(gte, lte, ref va);
				break;
			}
			case ((RangeValueType.Than, var gt), (RangeValueType.None, _)): {
				var va = PairedIndexSkip<TIndexKey>.Create(gt, new PairedValueMark<TIndexKey>(intersecter));
				index.GetValuesGte(gt, ref va);
				break;
			}
			case ((RangeValueType.Than, var gt), (RangeValueType.Than, var lt)): {
				var va = PairedIndexSkip<TIndexKey>.Create(gt, lt, new PairedValueMark<TIndexKey>(intersecter));
				index.GetValuesBetween(gt, lt, ref va);
				break;
			}
			case ((RangeValueType.Than, var gt), (RangeValueType.ThanOrEqual, var lte)): {
				var va = PairedIndexSkip<TIndexKey>.Create(gt, new PairedValueMark<TIndexKey>(intersecter));
				index.GetValuesBetween(gt, lte, ref va);
				break;
			}
			case ((RangeValueType.None, _), (RangeValueType.ThanOrEqual, var lte)): {
				var va = new PairedValueMark<TIndexKey>(intersecter);
				index.GetValuesLte(lte, ref va);
				break;
			}
			case ((RangeValueType.None, _), (RangeValueType.Than, var lt)): {
				var va = PairedIndexSkip<TIndexKey>.Create(lt, new PairedValueMark<TIndexKey>(intersecter));
				index.GetValuesLte(lt, ref va);
				break;
			}
			default: throw new UnreachableException();
		}
	}

	void ICandidatesFilterer<TKey, TValue>.UseIndexInternal(CacheKeySetIndex<TKey, TValue> index) {
		if (_probe) { _narrowings++; return; }
		if (_isIntersecter) {
			ref var intersector = ref _incrementalIntersecter.Value;
			if (intersector.IsCleared) { _first = false; return; }
			if (_first) {
				index.IntersectKeysWithPaired<TLeft>(ref intersector);
			} else {
				Span<int> subBuf = stackalloc int[ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.StackAllocThreshold];
				var sub = CreateIntersecter(subBuf);
				try {
					index.IntersectKeysWithPaired<TLeft>(ref sub);
					intersector.Intersect(sub.Bits);
				} finally {
					sub.Dispose(false);
				}
			}
			_first = false;
			return;
		}

		// Direct intersect against the index's stored PooledSet of keys (locked internally
		// by the index). No temp allocation.
		index.IntersectWithPaired<TLeft>(ref _candidates);
	}

	#endregion

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesFilterer<TKey, TValue>.WhereInternal(Predicate<TValue> predicate) {
		var currentFilter = _filter;
		_filter = currentFilter == null ? predicate : Compose(currentFilter, predicate);
	}

	// The composing lambda lives in its own method: Roslyn allocates a lambda's display class at the
	// entry of the method that contains it, so an inline `v => current(v) && next(v)` cost 32 B on
	// every Where, including a first Where that never composes. NoInlining keeps the JIT from hoisting
	// the allocation back into the caller.
	[MethodImpl(MethodImplOptions.NoInlining)]
	private static Predicate<TValue> Compose(Predicate<TValue> current, Predicate<TValue> next)
		=> v => current(v) && next(v);

	/// <summary>
	/// Executes the paired query. Projects the paired candidates to an unpaired
	/// <c>ValueSet&lt;TKey&gt;</c> and delegates to the standard unpaired
	/// <see cref="InMemoryDataCache{TKey,TValue}.TryGet(ref ValueSet{TKey, DefaultKeyComparer{TKey}}, Predicate{TValue})"/> path, which calls the plain
	/// <c>IResultContainerInitializer&lt;TKey, TValue&gt;</c> contract already held by
	/// <typeparamref name="TContainer"/>.
	/// Auto-disposes after execution.
	/// </summary>
	internal void Execute<TContainer>(ref TContainer container)
		where TContainer : struct, IResultContainerInitializer<TKey, TValue>, allows ref struct {
		if (_disposed)
			throw new ObjectDisposedException(nameof(PairedCacheQueryBuilderCoreCombined<TLeft, TKey, TValue>));

		try {
			if (!_candidates.IsInitlized || _candidates.Count == 0)
				return;

			// Project pairs → plain keys so we can reuse the standard unpaired TryGet path.
			var keys = new ValueSet<TKey, DefaultKeyComparer<TKey>>(_candidates.Count);
			try {
				foreach (var pair in _candidates)
					keys.Add(pair.Key);

				if (keys.Count == 0)
					return;

				container.Init(keys.Count);
				var actualCount = _dataCache.TryGet(ref container, ref keys, _filter);
				container.Seal(actualCount);
			} finally {
				keys.Dispose();
			}
		} finally {
			Dispose();
		}
	}

	/// <summary>
	/// Executes the paired query writing directly to a <see cref="IJoinedResultContainer{TForeignKey,TValue}"/>.
	/// Each <see cref="JoinedKeyPair{TLeft,TKey}"/> is resolved: the cache is looked up by
	/// <c>pair.Key</c> (<typeparamref name="TKey"/>), and the result is written via
	/// <c>container.Add(pair.JoinedKey, value)</c> (<typeparamref name="TLeft"/> foreign key).
	/// No intermediate projection to an unpaired key set; no per-emit dictionary lookup.
	/// Auto-disposes after execution.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void ExecutePaired<TContainer>(ref TContainer container)
		where TContainer : struct, IJoinedResultContainer<TLeft, TValue>, allows ref struct {
		if (_disposed)
			throw new ObjectDisposedException(nameof(PairedCacheQueryBuilderCoreCombined<TLeft, TKey, TValue>));

		try {
			if (!_candidates.IsInitlized || _candidates.Count == 0)
				return;

			// Native paired read — InMemoryDataCache has the matching overload at InMemoryDataCache.cs:957.
			// Looks up by pair.Key (TKey/right key) and calls container.Add(pair.JoinedKey, value).
			_ = _dataCache.TryGet<TLeft, TContainer>(ref container, ref _candidates, _filter);
		} finally {
			Dispose();
		}
	}

	/// <summary>
	/// <see cref="ExecutePaired{TContainer}"/> for a container that also wants the pair's slot in the
	/// candidate set: the store calls <c>Add(pair.JoinedKey, slot, value)</c> per surviving pair. The
	/// JoinMany fan-out indexes its right → extra-lefts chains by that slot, so one right is delivered
	/// to every left recorded for it without looking the pair up again. Auto-disposes after execution.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void ExecutePairedJoined<TContainer>(scoped ref TContainer container)
		where TContainer : struct, IJoinedSlotResultContainer<TLeft, TValue>, allows ref struct {
		if (_disposed)
			throw new ObjectDisposedException(nameof(PairedCacheQueryBuilderCoreCombined<TLeft, TKey, TValue>));

		try {
			if (!_candidates.IsInitlized || _candidates.Count == 0)
				return;

			_ = _dataCache.TryGetJoined<TLeft, TContainer>(ref container, ref _candidates, _filter);
		} finally {
			Dispose();
		}
	}

public void Dispose() {
		if (_disposed) return;
		_candidates.Dispose();
		_disposed = true;
	}

	#region Nested helper types

	private static class PairedIndexSkip<TIndexKey>
		where TIndexKey : IComparable<TIndexKey> {
		public static PairedIndexSkipInner<TIndexKey, TAgg> Create<TAgg>(TIndexKey index, TAgg agg)
			where TAgg : struct, PooledBTree<TIndexKey, TKey>.IResultAggregator, allows ref struct =>
			new(agg, index);

		public static PairedIndecesSkip<TIndexKey, TAgg> Create<TAgg>(TIndexKey index, TIndexKey index2, TAgg agg)
			where TAgg : struct, PooledBTree<TIndexKey, TKey>.IResultAggregator, allows ref struct =>
			new(agg, index, index2);
	}

	private ref struct PairedIndexSkipInner<TIndexKey, TAgg> : PooledBTree<TIndexKey, TKey>.IResultAggregator
		where TAgg : struct, PooledBTree<TIndexKey, TKey>.IResultAggregator, allows ref struct
		where TIndexKey : IComparable<TIndexKey> {
		private readonly TIndexKey _value;
		private TAgg _agg;

		public PairedIndexSkipInner(TAgg agg, TIndexKey value) {
			_agg = agg;
			_value = value;
		}

		public void Add(TIndexKey index, TKey value) {
			if (index.CompareTo(_value) != 0)
				_agg.Add(index, value);
		}

		public void Dispose() => _agg.Dispose();
	}

	private ref struct PairedIndecesSkip<TIndexKey, TAgg> : PooledBTree<TIndexKey, TKey>.IResultAggregator
		where TAgg : struct, PooledBTree<TIndexKey, TKey>.IResultAggregator, allows ref struct
		where TIndexKey : IComparable<TIndexKey> {
		private readonly TIndexKey _value1;
		private readonly TIndexKey _value2;
		private TAgg _agg;

		public PairedIndecesSkip(TAgg agg, TIndexKey value1, TIndexKey value2) {
			_agg = agg;
			_value1 = value1;
			_value2 = value2;
		}

		public void Add(TIndexKey index, TKey value) {
			if (index.CompareTo(_value1) != 0 && index.CompareTo(_value2) != 0)
				_agg.Add(index, value);
		}

		public void Dispose() => _agg.Dispose();
	}

	/// <summary>
	/// Aggregator that marks matching slots directly in <c>_candidates</c> via an
	/// <see cref="ValueSet{T, TKeyComparer}.IncrementalIntersecter{TFrom, TInto}"/> — no temp <see cref="ValueSet{T, TKeyComparer}"/>
	/// allocation. Each B-tree result calls <c>_intersecter.IntersectWith(value)</c> which marks
	/// the slot whose pair has <c>.Key == value</c>.
	/// <para>
	/// The intersecter is stored by value (C# forbids ref-to-ref-struct fields, CS9050).
	/// This is safe because the BitHelper inside the intersecter holds its bitmap as a
	/// <see cref="Span{T}"/> — value-copy duplicates the Span header but both copies reference
	/// the same underlying stack/pool buffer, so marks via either copy mutate the shared bitmap.
	/// Only the original intersecter's <c>Dispose</c> (via the caller's <c>using</c>) sweeps
	/// unmarked slots and returns the rented array; the copy's <c>Dispose</c> is empty.
	/// </para>
	/// </summary>
	private ref struct PairedValueMark<TIndexKey> : PooledBTree<TIndexKey, TKey>.IResultAggregator
		where TIndexKey : IComparable<TIndexKey> {
		private static TIndexKey _dummyMax = default!;
		private ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.IncrementalIntersecter<TKey, JoinedKeyPair<TLeft, TKey>.IntoTrait> _intersecter;
		private readonly ref TIndexKey _max;

		public PairedValueMark(
			ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.IncrementalIntersecter<TKey, JoinedKeyPair<TLeft, TKey>.IntoTrait> intersecter,
			ref TIndexKey max) {
			_intersecter = intersecter;
			_max = ref max;
		}

		public PairedValueMark(
			ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>.IncrementalIntersecter<TKey, JoinedKeyPair<TLeft, TKey>.IntoTrait> intersecter) {
			_intersecter = intersecter;
			_max = ref _dummyMax;
		}

		public void Add(TIndexKey index, TKey value) {
			_max = index;
			_intersecter.IntersectWith(value);
		}

		public void Dispose() { }
	}

	#endregion
}

public struct CacheQueryBuilderCombined<TDiscriminator, TLeftQuery, TLeftKey, TLeftValue, TResolverChain, TResult>
	: ICandidatesExecutor<TLeftKey, TLeftValue>
	where TDiscriminator : struct
	where TLeftQuery : struct, ICandidatesExecutor<TLeftKey, TLeftValue>
	where TLeftKey : notnull, IEquatable<TLeftKey>
	where TLeftValue : ICacheEquatable<TLeftValue>, ICacheClonable<TLeftValue>
	where TResolverChain : struct, IResolvers
{
	internal TDiscriminator _discriminator;
	internal TLeftQuery _leftQuery;
	public TResolverChain _resolverChain;
	internal readonly int _manyCount;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static ref TDiscriminator GetDiscriminator(ref CacheQueryBuilderCombined<TDiscriminator, TLeftQuery, TLeftKey, TLeftValue, TResolverChain, TResult> builder)
		=> ref builder._discriminator;

	public CacheQueryBuilderCombined(TDiscriminator discriminator, TLeftQuery leftQuery, TResolverChain resolver1, int manyCount) {
		_discriminator = discriminator;
		_leftQuery = leftQuery;
		_resolverChain = resolver1;
		_manyCount = manyCount;
	}

	public CacheQueryBuilderCombined<TNewDescriminator, TLeftQuery, TLeftKey, TLeftValue, TNewResolverChain, TResult>
		AddResolver<TNewDescriminator, TNewResolverChain>(TNewDescriminator descriminator, TNewResolverChain resolver)
		where TNewResolverChain: struct, IResolvers
		where TNewDescriminator : struct {
		return
			new CacheQueryBuilderCombined<TNewDescriminator, TLeftQuery, TLeftKey, TLeftValue, TNewResolverChain, TResult>(
				descriminator,
				_leftQuery,
				resolver,
				_manyCount);
	}

	public CacheQueryBuilderCombined<TDiscriminator, TLeftQuery, TLeftKey, TLeftValue, TNewResolverChain, TNewResult>
		AddResolver<TNewResolverChain, TNewResult>(TNewResolverChain resolver, bool isMany)
		where TNewResolverChain: struct, IResolvers {
		return
			new CacheQueryBuilderCombined<TDiscriminator, TLeftQuery, TLeftKey, TLeftValue, TNewResolverChain, TNewResult>(
				_discriminator,
				_leftQuery,
				resolver,
				isMany ? _manyCount+1 : _manyCount
				);
	}

	internal int CountCoreJoined<TJoinResult>()
		where TJoinResult : struct, IJoinResult<TLeftValue> {

		var container = new JoinedResultContaier<TLeftKey, TLeftValue, TResolverChain, TJoinResult>(
			ref _resolverChain, true, false, 0, int.MaxValue, _manyCount);
		try {
			container.PrepareIndexedInner(ref this);
			// Same narrowing Execute runs: indexed-inner resolvers drop non-matching lefts from
			// the candidate set (RetainNonNullSlots), so CountBase counts matched rows. No row is
			// handed out, so no left is read for one.
			container.NarrowIndexedInnerForCount(ref this);
			return _leftQuery.CountBase();
		} finally {
			container.Dispose();
			ReleaseUnconsumedCandidates();
		}
	}

	internal QueryResults<TJoinResult> ExecuteCoreJoined<TJoinResult>(bool pool, bool clone, int skip, int take)
		where TJoinResult : struct, IJoinResult<TLeftValue> {

		var container = new JoinedResultContaier<TLeftKey, TLeftValue, TResolverChain, TJoinResult>(
			ref _resolverChain, pool, clone, skip, take, _manyCount);
		try {

			container.PrepareIndexedInner(ref this);
			container.ExecuteIndexedInner(ref this);
			ExecuteBaseJoined(ref container);
			container.ExecuteJoins();

			return container.BuildResults();
		} finally {
			container.Dispose();
			ReleaseUnconsumedCandidates();
		}
	}

	/// <summary>
	/// Bounded top-K variant of <see cref="ExecuteCoreJoined{TJoinResult}"/>. When the chain shape
	/// allows it (exactly one sorter, innermost, ordering by the left value, and every inner resolver
	/// narrow-only capable), the base walk selects the [skip, skip+take) page with a heap of size
	/// skip+take, and only those rows get a dictionary slot and join fill. Any other shape falls back
	/// to the classic core — same results, just not bounded.
	/// </summary>
	internal QueryResults<TJoinResult> ExecuteCoreJoinedTop<TJoinResult>(bool pool, bool clone, int skip, int take)
		where TJoinResult : struct, IJoinResult<TLeftValue> {
		// Cheap gates first: negative or unbounded paging keeps the classic core's historical
		// behavior exactly (bounding is a pure optimization, never a gate), and bailing here skips
		// the chain walk — which would otherwise box the sorter's comparer for nothing.
		if (skip < 0 || take < 0 || take == int.MaxValue || (long)skip + take > int.MaxValue)
			return ExecuteCoreJoined<TJoinResult>(pool, clone, skip, take);

		var probe = TopKProbeProcessor<TLeftValue>.Create();
		_resolverChain.Execute(ref probe);
		var canBound = probe.SorterCount == 1
		               && probe.SorterInnermost
		               && probe.SorterAllowsBounded
		               && probe.SorterOrdersByLeftValues
		               && probe.AllInnerNarrowable;
		if (!canBound)
			return ExecuteCoreJoined<TJoinResult>(pool, clone, skip, take);

		var container = new JoinedResultContaier<TLeftKey, TLeftValue, TResolverChain, TJoinResult>(
			ref _resolverChain, pool, clone, _manyCount, bounded: true);
		try {
			container.PrepareIndexedInnerBounded(ref this);
			container.NarrowIndexedInner(ref this);
			// The heap and the page selection run inside the feeder, which the chain hands its sorter and
			// the sorter its own comparer — both walks once per execution, where comparing through them
			// was once per link per comparison. The feeder owns the heap and returns it on any throw.
			var feeder = new JoinedTopKFeeder<TJoinResult>(ref _leftQuery, ref container, skip, take);
			_resolverChain.WithSorter(ref feeder);
			container.ExecuteJoinsBounded();
			return container.BuildResults();
		} finally {
			// Every step owns pooled memory, so each one has to run even if an earlier one throws:
			// ValueDictionary.Dispose returns its metadata array unguarded (unlike ValueSet, which
			// swallows a double-return), so a single throw in a flat sequence would strand the
			// narrowed inner maps and the candidate set for good.
			try {
				container.Dispose();
			} finally {
				try {
					// Inner resolvers keep the right values they validated in the narrow pass until
					// the fill; return those maps whether or not the fill ran.
					var release = new ReleaseNarrowedInnerProcessor();
					_resolverChain.Execute(ref release);
				} finally {
					ReleaseUnconsumedCandidates();
				}
			}
		}
	}

	// The left side of the classic joined flow. With an inner join in the chain the inner phase bound
	// every row's left when it reserved the row (ILeftRead), so nothing is read here: a left removed
	// after its row existed stays in this result, and the read this used to do — which could miss such
	// a left and leave a row with a default Left — is gone. Without one, the base read creates the rows.
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void ExecuteBaseJoined<TJoinResult>(
		ref JoinedResultContaier<TLeftKey, TLeftValue, TResolverChain, TJoinResult> container)
		where TJoinResult : struct, IJoinResult<TLeftValue> {
		if (!container.LeftsBound) {
			_leftQuery.ExecuteBase(ref container);
			return;
		}

		_leftQuery.ConsumeBase();
		container.SealBoundLefts();
	}

	// A candidate set the indexed-inner phase seeded or auto-populated is owned by this builder
	// until the base execution consumes it. Base execution disposes candidates BY REF through this
	// same storage, so after a legitimate consume the arrays are already null and this is a no-op
	// (ValueSet.Dispose is idempotent). When a resolver throws before base execution — a user join
	// filter, typically — the arrays are still rented and this returns them exactly once.
	private void ReleaseUnconsumedCandidates() {
		ref var candidates = ref _leftQuery.Candidates;
		if (candidates.IsInitlized)
			candidates.Dispose();
	}

	// Nested-join seam: run the full joined pipeline but hand back the keyed result map
	// (desk key → JoinResult row) instead of the flattened QueryResults, plus the disposer
	// holding any pooled inner-Many buffers. The caller (JoinManyNestedResolver) seeds
	// Candidates with the union of the outer parents' children first, runs this once, then
	// scatters rows back to parents by key. Ownership of `results`/`disposer` moves to the caller.
	internal void ExecuteCoreJoinedKeyed<TJoinResult>(
		bool pool,
		bool clone,
		out ValueDictionary<TLeftKey, TJoinResult, DefaultKeyComparer<TLeftKey>> results,
		out QueryResultsDisposer disposer)
		where TJoinResult : struct, IJoinResult<TLeftValue> {

		// clone=true uses the inner plan's add-time cloning (null-safe: only matched values are
		// cloned), so the extracted rows are independent of the source caches.
		var container = new JoinedResultContaier<TLeftKey, TLeftValue, TResolverChain, TJoinResult>(
			ref _resolverChain, pool, clone, 0, int.MaxValue, _manyCount);
		try {
			container.PrepareIndexedInner(ref this);
			container.ExecuteIndexedInner(ref this);
			ExecuteBaseJoined(ref container);
			container.ExecuteJoins();
			container.ExtractKeyedResults(out results, out disposer);
		} finally {
			// ExtractKeyedResults defaults the container's dict/disposer, so on success this
			// is a no-op; on a throw it returns everything the container still owns.
			container.Dispose();
			ReleaseUnconsumedCandidates();
		}
	}

	// Overwrite the candidate set the next Execute* walks. Used by the nested-join resolver
	// to constrain an inner plan to the union of the outer parents' children before executing it.
	internal void UnsafeSeedCandidates(ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>> candidates) {
		_leftQuery.Candidates = candidates;
	}

	internal QueryResults<TLeftValue> ExecuteCoreSimple<TResolver>(ref TResolver resolver, bool pool, bool clone, int skip, int take)
		where TResolver: struct, IJoinResolver {
		var container = new SimpleResultContainer<TLeftKey, TLeftValue, TResolver>(resolver, pool, clone, skip, take);
		try {
			_leftQuery.ExecuteBase(ref container);
			return container.BuildResults();
		} finally {
			// No-op once BuildResults hands the buffer to the returned QueryResults; returns
			// the rented buffer on the empty-result and user-predicate-throw paths.
			container.Dispose();
		}
	}


	/// <summary>
	/// Bounded top-K variant of <see cref="ExecuteCoreSimple{TResolver}"/>: when the resolver is a
	/// left-ordering sorter and take is bounded, selects the [skip, skip+take) page with a heap of
	/// size skip+take instead of materializing and full-sorting every matched row. Falls back to
	/// the classic core for unsupported shapes — always correct, just not bounded.
	/// </summary>
	internal QueryResults<TLeftValue> ExecuteCoreSimpleTop<TResolver>(ref TResolver resolver, bool pool, bool clone, int skip, int take)
		where TResolver : struct, IJoinResolver {
		// Negative or unbounded paging goes through the classic core so the public terminals keep
		// their historical behavior exactly; bounding is a pure optimization, never a gate.
		if (skip < 0
		    || take < 0
		    || take == int.MaxValue
		    || (long)skip + take > int.MaxValue
		    || !TResolver.IsSorter
		    || !resolver.AllowsBounded
		    || !resolver.OrdersByLeftValues<TLeftValue>()) {
			return ExecuteCoreSimple(ref resolver, pool, clone, skip, take);
		}

		// The sorter hands its own comparer into the container as a struct type parameter — nothing is
		// erased to IComparer<T>, so the bounded plan allocates nothing per query, and a comparison is
		// the user comparer's Compare rather than the sorter's generic CompareLeftValues.
		var feeder = new SimpleTopKFeeder(ref _leftQuery, pool, clone, skip, take);
		resolver.WithLeftComparer(ref feeder);
		return feeder.Results;
	}

	/// <summary>
	///   The bounded simple page with the comparer hop removed: the sorter hands over its own comparer
	///   once per execution (<see cref="IJoinResolver.WithLeftComparer{TVisitor}" />) and the container is
	///   closed over it, so a comparison is the user comparer's <c>Compare</c> instead of the sorter's
	///   generic <c>CompareLeftValues</c> — over a reference-type left value the shared-canonical
	///   instantiation, a runtime generic-dictionary lookup and an indirect call per comparison.
	/// </summary>
	private ref struct SimpleTopKFeeder : ILeftComparerVisitor {
		private readonly ref TLeftQuery _leftQuery;
		private readonly bool _pool;
		private readonly bool _clone;
		private readonly int _skip;
		private readonly int _take;

		internal QueryResults<TLeftValue> Results;

		internal SimpleTopKFeeder(ref TLeftQuery leftQuery, bool pool, bool clone, int skip, int take) {
			_leftQuery = ref leftQuery;
			_pool = pool;
			_clone = clone;
			_skip = skip;
			_take = take;
		}

		// TSortResult == TLeftValue: the gate is the sorter's own OrdersByLeftValues<TLeftValue>.
		public void Visit<TSortResult, TComparer>(ref TComparer comparer) where TComparer : IComparer<TSortResult> {
			var container = new TopKSimpleResultContainer<TLeftKey, TLeftValue, TopKLeftValueComparer<TLeftValue, TSortResult, TComparer>>(
				new(comparer), _pool, _clone, _skip, _take);
			try {
				_leftQuery.ExecuteBase(ref container);
				Results = container.BuildResults();
			} finally {
				// No-op once BuildResults hands the buffer over; returns the rented heap otherwise.
				container.Dispose();
			}
		}
	}

	/// <summary>
	///   The bounded joined page's heap feed, run once the chain has handed over its sorter
	///   (<c>IResolvers.WithSorter</c>) and the sorter its comparer
	///   (<see cref="IJoinResolver.WithLeftComparer{TVisitor}" />): both walks are per execution, where
	///   comparing through them was one JIT-folded <c>IsSorter</c> test per link plus one
	///   <c>__Canon</c> generic-dictionary lookup per comparison. The bounded gate guarantees the sorter
	///   is the chain base, so the walk always finds it. The joined container is a ref struct, so it
	///   travels as a laundered pointer (the codebase's ref-struct-in-a-ref-struct pattern).
	/// </summary>
	private unsafe ref struct JoinedTopKFeeder<TJoinResult> : ISorterVisitor, ILeftComparerVisitor
		where TJoinResult : struct, IJoinResult<TLeftValue> {
		private readonly ref TLeftQuery _leftQuery;
		private readonly void* _container;
		private readonly int _skip;
		private readonly int _take;

		internal JoinedTopKFeeder(ref TLeftQuery leftQuery,
			ref JoinedResultContaier<TLeftKey, TLeftValue, TResolverChain, TJoinResult> container, int skip, int take) {
			_leftQuery = ref leftQuery;
			_container = Unsafe.AsPointer(ref container);
			_skip = skip;
			_take = take;
		}

		public void Visit<TSorter>(ref TSorter sorter) where TSorter : struct, IJoinResolver
			=> sorter.WithLeftComparer(ref this);

		public void Visit<TSortResult, TComparer>(ref TComparer comparer) where TComparer : IComparer<TSortResult> {
			var topK = new TopKJoinedBaseContainer<TLeftKey, TLeftValue, TopKLeftPairComparer<TLeftKey, TLeftValue, TSortResult, TComparer>>(
				new(comparer), _skip, _take);
			try {
				_leftQuery.ExecuteBase(ref topK);
				var kept = topK.Drain();
				ref var container = ref Unsafe.AsRef<JoinedResultContaier<TLeftKey, TLeftValue, TResolverChain, TJoinResult>>(_container);
				container.MaterializeTopK(topK.Buffer, _skip, Math.Max(kept - _skip, 0), topK.TotalCount);
			} finally {
				topK.Dispose();
			}
		}
	}

	internal int CountCoreSimple() {
		return _leftQuery.CountBase();
	}

	// public InMemoryDataCache<TLeftKey, TLeftValue> DataCache
	// 	=> _leftQuery.DataCache;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ICandidatesExecutor<TLeftKey, TLeftValue>.ExecuteBase<TContainer>(ref TContainer c) {
		_leftQuery.ExecuteBase(ref c);
	}

	int ICandidatesExecutor<TLeftKey, TLeftValue>.CountBase() => _leftQuery.CountBase();

	ConcurrentCacheStore<TLeftKey, TLeftValue> ICandidatesExecutor<TLeftKey, TLeftValue>.BaseStore => _leftQuery.BaseStore;
	Predicate<TLeftValue>? ICandidatesExecutor<TLeftKey, TLeftValue>.BaseFilter => _leftQuery.BaseFilter;
	void ICandidatesExecutor<TLeftKey, TLeftValue>.ConsumeBase() => _leftQuery.ConsumeBase();

	[UnscopedRef]
	ref ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>> ICandidatesExecutor<TLeftKey, TLeftValue>.Candidates => ref _leftQuery.Candidates;

	[UnscopedRef]
	ref ValueSet<TKey1, DefaultKeyComparer<TKey1>> IUnsafeCandidatesExecutor.GetCandidates<TKey1>() => ref _leftQuery.GetCandidates<TKey1>(); // Unsafe.As<ValueSet<TLeftKey, DefaultKeyComparer<TLeftKey>>, ValueSet<TKey1, DefaultKeyComparer<TKey1>>>(ref _leftQuery.Candidates);
}



#region CacheQueryBuilderNew Extension Methods

public static class CacheQueryBuilderCombinedFilterExtensions {

	// CacheKeyValueIndex overloads

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue, TIndexKey>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			CacheKeyValueIndex<TKey, TValue, TIndexKey> index,
			TIndexKey value)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TIndexKey : notnull {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(index, value);
		return builder;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue, TIndexKey>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			CacheKeyValueIndex<TKey, TValue, TIndexKey> index,
			List<TIndexKey> values)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TIndexKey : notnull {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(index, values);
		return builder;
	}

	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue, TIndexKey>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			CacheKeyValueIndex<TKey, TValue, TIndexKey> index,
			ReadOnlySpan<TIndexKey> values)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TIndexKey : notnull {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(index, values);
		return builder;
	}

	/// <summary>
	///   Unique index membership in any collection that knows its count: a <see cref="HashSet{T}" />, a frozen
	///   or immutable set, a dictionary's keys. Deliberately not <see cref="IEnumerable{T}" />: a lazy
	///   sequence or an <c>IQueryable</c> would run here, inside the cache query. The collection is read
	///   once, during this call, and must not change while it runs; an empty one behaves as an empty span does.
	/// </summary>
	// The overload of last resort: an array, an ArraySegment and a QueryResults convert to a span and to a
	// read-only collection alike, and without the priority every such call would turn ambiguous (CS0121).
	[OverloadResolutionPriority(-1)]
	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue, TIndexKey>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			CacheKeyValueIndex<TKey, TValue, TIndexKey> index,
			IReadOnlyCollection<TIndexKey> values)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TIndexKey : notnull {
		var keys = CollectionKeys.Rent(values, out var rented);
		try {
			Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(index, keys);
		} finally {
			CollectionKeys.Return(rented);
		}

		return builder;
	}

	// CacheKeyValueListIndex overloads

	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue, TIndexKey>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			CacheKeyValueListIndex<TKey, TValue, TIndexKey> index,
			TIndexKey value)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TIndexKey : notnull {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(index, value);
		return builder;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue, TIndexKey>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			CacheKeyValueListIndex<TKey, TValue, TIndexKey> index,
			List<TIndexKey> values)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TIndexKey : notnull {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(index, values);
		return builder;
	}

	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue, TIndexKey, TOtherValue>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			CacheKeyValueListIndex<TKey, TValue, TIndexKey> index,
			ReadOnlySpan<TOtherValue> values,
			Func<TOtherValue, TIndexKey> keySelector)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TIndexKey : notnull {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(index, values, keySelector);
		return builder;
	}

	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue, TIndexKey>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			CacheKeyValueListIndex<TKey, TValue, TIndexKey> index,
			ReadOnlySpan<TIndexKey> values)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TIndexKey : notnull {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(index, values);
		return builder;
	}

	/// <summary>
	///   List index membership in any collection that knows its count: a <see cref="HashSet{T}" />, a frozen
	///   or immutable set, a dictionary's keys. Deliberately not <see cref="IEnumerable{T}" />: a lazy
	///   sequence or an <c>IQueryable</c> would run here, inside the cache query. The collection is read
	///   once, during this call, and must not change while it runs; an empty one behaves as an empty span does.
	/// </summary>
	// The overload of last resort: an array, an ArraySegment and a QueryResults convert to a span and to a
	// read-only collection alike, and without the priority every such call would turn ambiguous (CS0121).
	[OverloadResolutionPriority(-1)]
	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue, TIndexKey>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			CacheKeyValueListIndex<TKey, TValue, TIndexKey> index,
			IReadOnlyCollection<TIndexKey> values)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TIndexKey : notnull {
		var keys = CollectionKeys.Rent(values, out var rented);
		try {
			Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(index, keys);
		} finally {
			CollectionKeys.Return(rented);
		}

		return builder;
	}

	// IDataCacheGlobalLastUpdateIndex overloads

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
			DateTime updatedAfter)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(lastUpdatedIndex, updatedAfter);
		return builder;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
			DateTimeOffset updatedAfter)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(lastUpdatedIndex, updatedAfter);
		return builder;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
			long updatedAfter)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(lastUpdatedIndex, updatedAfter);
		return builder;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
			long updatedAfter,
			out long max)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(lastUpdatedIndex, updatedAfter, out max);
		return builder;
	}

	// LastUpdatedIndex overloads

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			LastUpdatedIndex<TKey> lastUpdatedIndex,
			DateTime updatedAfter)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(lastUpdatedIndex, updatedAfter);
		return builder;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			LastUpdatedIndex<TKey> lastUpdatedIndex,
			DateTimeOffset updatedAfter)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(lastUpdatedIndex, updatedAfter);
		return builder;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			LastUpdatedIndex<TKey> lastUpdatedIndex,
			long updatedAfter)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(lastUpdatedIndex, updatedAfter);
		return builder;
	}

	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			LastUpdatedIndex<TKey> lastUpdatedIndex,
			DateTime updatedAfter,
			out long max)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(lastUpdatedIndex, updatedAfter, out max);
		return builder;
	}

	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			LastUpdatedIndex<TKey> lastUpdatedIndex,
			DateTimeOffset updatedAfter,
			out long max)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(lastUpdatedIndex, updatedAfter, out max);
		return builder;
	}

	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			LastUpdatedIndex<TKey> lastUpdatedIndex,
			long updatedAfter,
			out long max)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(lastUpdatedIndex, updatedAfter, out max);
		return builder;
	}

	// IDataCacheGlobalLastUpdateIndex range overloads (updatedAfter, updatedUntilInclusive)

	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
			DateTime updatedAfter,
			DateTime updatedUntilInclusive)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(lastUpdatedIndex, updatedAfter, updatedUntilInclusive);
		return builder;
	}

	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
			DateTimeOffset updatedAfter,
			DateTimeOffset updatedUntilInclusive)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(lastUpdatedIndex, updatedAfter, updatedUntilInclusive);
		return builder;
	}

	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			IDataCacheGlobalLastUpdateIndex<TKey> lastUpdatedIndex,
			long updatedAfter,
			long updatedUntilInclusive)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(lastUpdatedIndex, updatedAfter, updatedUntilInclusive);
		return builder;
	}

	// LastUpdatedIndex range overloads (updatedAfter, updatedUntilInclusive)

	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			LastUpdatedIndex<TKey> lastUpdatedIndex,
			DateTime updatedAfter,
			DateTime updatedUntilInclusive)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(lastUpdatedIndex, updatedAfter, updatedUntilInclusive);
		return builder;
	}

	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			LastUpdatedIndex<TKey> lastUpdatedIndex,
			DateTimeOffset updatedAfter,
			DateTimeOffset updatedUntilInclusive)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(lastUpdatedIndex, updatedAfter, updatedUntilInclusive);
		return builder;
	}

	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			LastUpdatedIndex<TKey> lastUpdatedIndex,
			long updatedAfter,
			long updatedUntilInclusive)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(lastUpdatedIndex, updatedAfter, updatedUntilInclusive);
		return builder;
	}

	// CacheRangeIndex overloads

	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue, TIndexKey, TQueryBuilder>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			CacheRangeIndex<TKey, TValue, TIndexKey> index,
			Func<RangeQueryBuilder<TIndexKey>, TQueryBuilder> rangeBuilder)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TQueryBuilder : struct, IRangeQueryBuilder<TIndexKey>
		where TIndexKey : IComparable<TIndexKey> {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(index, rangeBuilder);
		return builder;
	}

	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue, TIndexKey, TQueryBuilder, TArgs>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			CacheRangeIndex<TKey, TValue, TIndexKey> index,
			Func<RangeQueryBuilder<TIndexKey>, TArgs, TQueryBuilder> rangeBuilder,
			TArgs args)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TQueryBuilder : struct, IRangeQueryBuilder<TIndexKey>
		where TIndexKey : IComparable<TIndexKey> {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(index, rangeBuilder, args);
		return builder;
	}

	// CacheKeySetIndex overload

	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		UseIndex<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			CacheKeySetIndex<TKey, TValue> index)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
		Unsafe.AsRef(in builder._leftQuery).UseIndexInternal(index);
		return builder;
	}

	// Where

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>
		Where<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			Predicate<TValue> predicate)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IBaseFilterable
		where TResolverChain : struct, IResolvers
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {
		Unsafe.AsRef(in builder)._leftQuery.WhereInternal(predicate);
		return builder;
	}
}

internal static class CacheQueryBuilderCombinedDiscriminatorExtensions {
	/// <summary>
	/// Swaps the discriminator from <see cref="ExecutableQuery{TCache}"/> to
	/// <see cref="NonExecutableQuery{TCache}"/>, preserving the cache carrier so
	/// filter callbacks can call <c>WithXxx</c> extensions while <c>Execute*</c>
	/// remains unreachable at the call site.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static CacheQueryBuilderCombined<NonExecutableQuery<TCache>, TExecutor, TKey, TValue, TResolverChain, TResult>
		AsNonExecutable<TCache, TExecutor, TKey, TValue, TResolverChain, TResult>(
			this in CacheQueryBuilderCombined<ExecutableQuery<TCache>, TExecutor, TKey, TValue, TResolverChain, TResult> builder)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TResolverChain : struct, IResolvers
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> =>
		new(
			new NonExecutableQuery<TCache>(builder._discriminator.Cache),
			builder._leftQuery,
			builder._resolverChain,
			0);
}

public static class CacheQueryBuilderCombinedSortExtensions {
	/// <summary>
	///   Sort with the classic plan: the matched rows are materialized and fully sorted, then sliced
	///   if the terminal was given a page. Use this when you want the whole result, or a chunk that
	///   covers roughly a quarter or more of it.
	///   <para>
	///   For paging a large result use <c>SortBounded</c> instead — it selects the page without
	///   sorting the rest (measured 2.3-8.6× faster for pages of tens to hundreds of rows). Both plans
	///   are stable — comparer-equal rows keep their encounter order — so paging either one partitions
	///   the result, and the two return the same rows for the same query.
	///   </para>
	/// </summary>
	public static
		CacheQueryBuilderCombined<SortedQuery<TDiscriminator>, TExecutor, TKey, TValue, Resolvers<SortResolver<TKey, TValue, TResult, TComparer>>, TResult>
		Sort<TDiscriminator, TExecutor, TResult, TKey, TValue, TComparer>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, Resolvers<BaseResolver<TKey, TValue>>, TResult> builder,
			TComparer comparer)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IBaseFilterable
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TComparer : IComparer<TResult>
		where TKey : IEquatable<TKey> {
		var resolver = new SortResolver<TKey, TValue, TResult, TComparer>(comparer);
		return Unsafe.AsRef(in builder).AddResolver(
			new SortedQuery<TDiscriminator>(builder._discriminator),
			new Resolvers<SortResolver<TKey, TValue, TResult, TComparer>>(resolver));
	}

	public static
		CacheQueryBuilderCombined<SortedQuery<TDiscriminator>, TExecutor, TKey, TValue, Resolvers<TResolverChain, SortResolver<TKey, TValue, TResult, TComparer>>, TResult>
		Sort<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue, TComparer>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			TComparer comparer)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IBaseFilterable
		where TResolverChain : struct, IResolvers
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TResult : struct, IJoinResult<TValue>
		where TComparer : IComparer<TResult>
		where TKey : IEquatable<TKey> {
		var resolver = new SortResolver<TKey, TValue, TResult, TComparer>(comparer);
		return Unsafe.AsRef(in builder).AddResolver(
			new SortedQuery<TDiscriminator>(builder._discriminator),
			new Resolvers<TResolverChain, SortResolver<TKey, TValue, TResult, TComparer>>(builder._resolverChain, resolver));
	}

	/// <summary>
	///   <b>Use this when you are paging</b> — when <c>take</c> is a small slice of the rows that
	///   matched (tens to a few hundred out of thousands). <c>skip</c> does not matter: a deep page
	///   wins as much as the first one. Use <see cref="Sort{TDiscriminator,TExecutor,TResult,TKey,TValue,TComparer}"/>
	///   when <c>take</c> covers roughly a quarter or more of the result, or when there is no page at
	///   all. The deciding variable is <c>take</c> as a fraction of the matched rows — not
	///   <c>skip</c>, not the cache size.
	///   <para>
	///   Sort, opting in to the <b>bounded top-K plan</b> for the paged terminals: with a finite
	///   <c>take</c>, <c>Execute*(skip, take)</c> selects the [skip, skip+take) page with a heap of
	///   size skip+take (or introselect over the collected candidates) instead of materializing and
	///   full-sorting every matched row. Deep and narrow pages are dramatically cheaper — measured
	///   16-29× on a 10k-500k cache.
	///   </para>
	///   <para>
	///   Differences from <see cref="Sort{TDiscriminator,TExecutor,TResult,TKey,TValue,TComparer}"/>,
	///   which is why this is a separate call and never inferred:
	///   </para>
	///   <list type="bullet">
	///     <item>
	///       <b>Ties resolve by encounter order</b>, so consecutive pages of an unchanged result
	///       partition it with no duplicates and no gaps. The classic sort is stable too, and applies
	///       the same tie rule, so the two plans return the same rows for the same query — the choice
	///       between them is purely about cost.
	///     </item>
	///     <item>
	///       <b>A large contiguous prefix is slower</b> than the classic full sort — measured 1.3× at
	///       half the result and 2.0-2.7× at all of it. The plan buffers rows as (value, ordinal)
	///       pairs, twice the bytes of a bare reference, and a near-full page leaves no sort for it to
	///       skip. That shape also rents an O(N) buffer, so it is the one case where this plan
	///       allocates. Page with it; do not fetch everything with it.
	///     </item>
	///     <item>
	///       Unbounded <c>Execute*()</c> and chain shapes the plan cannot bound (a comparer over
	///       joined fields, a post-join sorter, an inner resolver without narrow-only support) fall
	///       back to the classic pipeline, unchanged.
	///     </item>
	///   </list>
	/// </summary>
	public static
		CacheQueryBuilderCombined<SortedQuery<TDiscriminator>, TExecutor, TKey, TValue, Resolvers<SortResolver<TKey, TValue, TResult, TComparer>>, TResult>
		SortBounded<TDiscriminator, TExecutor, TResult, TKey, TValue, TComparer>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, Resolvers<BaseResolver<TKey, TValue>>, TResult> builder,
			TComparer comparer)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IBaseFilterable
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TComparer : IComparer<TResult>
		where TKey : IEquatable<TKey> {
		var resolver = new SortResolver<TKey, TValue, TResult, TComparer>(comparer, allowBounded: true);
		return Unsafe.AsRef(in builder).AddResolver(
			new SortedQuery<TDiscriminator>(builder._discriminator),
			new Resolvers<SortResolver<TKey, TValue, TResult, TComparer>>(resolver));
	}

	/// <inheritdoc cref="SortBounded{TDiscriminator,TExecutor,TResult,TKey,TValue,TComparer}"/>
	public static
		CacheQueryBuilderCombined<SortedQuery<TDiscriminator>, TExecutor, TKey, TValue, Resolvers<TResolverChain, SortResolver<TKey, TValue, TResult, TComparer>>, TResult>
		SortBounded<TDiscriminator, TExecutor, TResolverChain, TResult, TKey, TValue, TComparer>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
			TComparer comparer)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>, ICandidatesFilterer<TKey, TValue>
		where TDiscriminator : struct, IBaseFilterable
		where TResolverChain : struct, IResolvers
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TResult : struct, IJoinResult<TValue>
		where TComparer : IComparer<TResult>
		where TKey : IEquatable<TKey> {
		var resolver = new SortResolver<TKey, TValue, TResult, TComparer>(comparer, allowBounded: true);
		return Unsafe.AsRef(in builder).AddResolver(
			new SortedQuery<TDiscriminator>(builder._discriminator),
			new Resolvers<TResolverChain, SortResolver<TKey, TValue, TResult, TComparer>>(builder._resolverChain, resolver));
	}
}

public static class CacheQueryBuilderCombinedExecuteJoinedExtensions {

	public static int Count<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>(
		this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TDiscriminator : struct, IExecutableQuery
		where TResolverChain : struct, IResolvers
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TResult : struct, IJoinResult<TValue>
		=> Unsafe.AsRef(in builder).CountCoreJoined<TResult>();

	public static QueryResults<TResult> Execute<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>(
		this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
		int skip = 0, int take = int.MaxValue)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TDiscriminator : struct, IExecutableQuery
		where TResolverChain : struct, IResolvers
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TResult : struct, IJoinResult<TValue>
		=> Unsafe.AsRef(in builder).ExecuteCoreJoined<TResult>(false, false, skip, take);

	public static QueryResults<TResult> ExecuteCloned<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>(
		this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
		int skip = 0, int take = int.MaxValue)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TDiscriminator : struct, IExecutableQuery
		where TResolverChain : struct, IResolvers
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TResult : struct, IJoinResult<TValue>
		=> Unsafe.AsRef(in builder).ExecuteCoreJoined<TResult>(false, true, skip, take);

	public static QueryResults<TResult> ExecutePooled<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>(
		this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
		int skip = 0, int take = int.MaxValue)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TDiscriminator : struct, IExecutableQuery
		where TResolverChain : struct, IResolvers
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TResult : struct, IJoinResult<TValue>
		=> Unsafe.AsRef(in builder).ExecuteCoreJoined<TResult>(true, false, skip, take);

	public static QueryResults<TResult> ExecutePooledCloned<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>(
		this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
		int skip = 0, int take = int.MaxValue)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TDiscriminator : struct, IExecutableQuery
		where TResolverChain : struct, IResolvers
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TResult : struct, IJoinResult<TValue>
		=> Unsafe.AsRef(in builder).ExecuteCoreJoined<TResult>(true, true, skip, take);

	public static int Count<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>(
		this in CacheQueryBuilderCombined<SortedQuery<TDiscriminator>, TExecutor, TKey, TValue, TResolverChain, TResult> builder)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TDiscriminator : struct, IExecutableQuery
		where TResolverChain : struct, IResolvers
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TResult : struct, IJoinResult<TValue>
		=> Unsafe.AsRef(in builder).CountCoreJoined<TResult>();

	// ── Sorted joined terminals: transparently bounded ───────────────────────────
	// With a bounded take, the [skip, skip+take) page is selected without a full sort — a heap of
	// size skip+take for a small page, or collect-and-introselect when the page is a large share of
	// the result — and only those rows get a dictionary slot and join fill (see ExecuteCoreJoinedTop).
	// Rows and TotalCount match the classic full-sort pipeline, with two documented divergences:
	// ties follow encounter order for all finite pages (the classic path is unstable), and where the
	// classic path emits a phantom row with a default Left — possible when UseIndex-seeded
	// candidates are combined with Where and an inner join, since index-seeded candidates bypass
	// the predicate — the bounded plan omits it. Chain shapes that cannot be bounded (comparer
	// over joined fields, post-join sorter, unbounded take, an inner resolver without narrow-only
	// support) run the classic pipeline unchanged. The bounded plan runs two passes over inner
	// joins (narrow, then fill); checked right values are retained until fill, so neither the
	// selector nor the filter runs again.

	/// <summary>
	///   Executes the sorted, joined query and returns the rows of rank <c>[skip, skip + take)</c>
	///   as a heap-allocated <see cref="QueryResults{T}"/> referencing the cached rows.
	/// </summary>
	/// <remarks>
	///   A finite <paramref name="take"/> selects the page without materializing and sorting every matched
	///   row; rows and <c>TotalCount</c> match the classic pipeline. Rows that compare equal are ordered by
	///   encounter order, so consecutive pages of an unchanged result partition it without duplicates or
	///   gaps. The unbounded default (<c>take = int.MaxValue</c>) runs the classic full sort, which is
	///   unstable and may order equal rows differently from a finite page over the same rows.
	/// </remarks>
	public static QueryResults<TResult> Execute<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>(
		this in CacheQueryBuilderCombined<SortedQuery<TDiscriminator>, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
		int skip = 0, int take = int.MaxValue)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TDiscriminator : struct, IExecutableQuery
		where TResolverChain : struct, IResolvers
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TResult : struct, IJoinResult<TValue>
		=> Unsafe.AsRef(in builder).ExecuteCoreJoinedTop<TResult>(false, false, skip, take);

	/// <summary>
	///   Executes the sorted, joined query and returns the rows of rank <c>[skip, skip + take)</c>
	///   as a heap-allocated <see cref="QueryResults{T}"/> of cloned rows.
	/// </summary>
	/// <remarks>
	///   A finite <paramref name="take"/> selects the page without materializing and sorting every matched
	///   row; rows and <c>TotalCount</c> match the classic pipeline. Rows that compare equal are ordered by
	///   encounter order, so consecutive pages of an unchanged result partition it without duplicates or
	///   gaps. The unbounded default (<c>take = int.MaxValue</c>) runs the classic full sort, which is
	///   unstable and may order equal rows differently from a finite page over the same rows.
	/// </remarks>
	public static QueryResults<TResult> ExecuteCloned<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>(
		this in CacheQueryBuilderCombined<SortedQuery<TDiscriminator>, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
		int skip = 0, int take = int.MaxValue)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TDiscriminator : struct, IExecutableQuery
		where TResolverChain : struct, IResolvers
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TResult : struct, IJoinResult<TValue>
		=> Unsafe.AsRef(in builder).ExecuteCoreJoinedTop<TResult>(false, true, skip, take);

	/// <summary>
	///   Executes the sorted, joined query and returns the rows of rank <c>[skip, skip + take)</c>
	///   as a pooled <see cref="QueryResults{T}"/> referencing the cached rows; the caller must dispose it.
	/// </summary>
	/// <remarks>
	///   A finite <paramref name="take"/> selects the page without materializing and sorting every matched
	///   row; rows and <c>TotalCount</c> match the classic pipeline. Rows that compare equal are ordered by
	///   encounter order, so consecutive pages of an unchanged result partition it without duplicates or
	///   gaps. The unbounded default (<c>take = int.MaxValue</c>) runs the classic full sort, which is
	///   unstable and may order equal rows differently from a finite page over the same rows.
	/// </remarks>
	public static QueryResults<TResult> ExecutePooled<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>(
		this in CacheQueryBuilderCombined<SortedQuery<TDiscriminator>, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
		int skip = 0, int take = int.MaxValue)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TDiscriminator : struct, IExecutableQuery
		where TResolverChain : struct, IResolvers
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TResult : struct, IJoinResult<TValue>
		=> Unsafe.AsRef(in builder).ExecuteCoreJoinedTop<TResult>(true, false, skip, take);

	/// <summary>
	///   Executes the sorted, joined query and returns the rows of rank <c>[skip, skip + take)</c>
	///   as a pooled <see cref="QueryResults{T}"/> of cloned rows; the caller must dispose it.
	/// </summary>
	/// <remarks>
	///   A finite <paramref name="take"/> selects the page without materializing and sorting every matched
	///   row; rows and <c>TotalCount</c> match the classic pipeline. Rows that compare equal are ordered by
	///   encounter order, so consecutive pages of an unchanged result partition it without duplicates or
	///   gaps. The unbounded default (<c>take = int.MaxValue</c>) runs the classic full sort, which is
	///   unstable and may order equal rows differently from a finite page over the same rows.
	/// </remarks>
	public static QueryResults<TResult> ExecutePooledCloned<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TResult>(
		this in CacheQueryBuilderCombined<SortedQuery<TDiscriminator>, TExecutor, TKey, TValue, TResolverChain, TResult> builder,
		int skip = 0, int take = int.MaxValue)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TDiscriminator : struct, IExecutableQuery
		where TResolverChain : struct, IResolvers
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		where TResult : struct, IJoinResult<TValue>
		=> Unsafe.AsRef(in builder).ExecuteCoreJoinedTop<TResult>(true, true, skip, take);
}
public static class CacheQueryBuilderCombinedExecuteSimpleExtensions {
	// Non-join builders (TResult pinned to TValue): no narrowing to run, so Count reports
	// the same candidate count Execute would materialize — CountCoreSimple is correct here.
	public static int Count<TDiscriminator, TExecutor, TKey, TValue, TResolver>(
		this in CacheQueryBuilderCombined<SortedQuery<TDiscriminator>, TExecutor, TKey, TValue, Resolvers<TResolver>, TValue> builder)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TDiscriminator : struct, IExecutableQuery
		where TResolver : struct, IJoinResolver
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		=> Unsafe.AsRef(in builder).CountCoreSimple();

	public static int Count<TDiscriminator, TExecutor, TKey, TValue, TResolver>(
		this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolver>, TValue> builder)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TDiscriminator : struct, IExecutableQuery
		where TResolver : struct, IJoinResolver
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		=> Unsafe.AsRef(in builder).CountCoreSimple();

	// ── Sorted simple terminals: transparently bounded ───────────────────────────
	// With a bounded take, the [skip, skip+take) page is selected without a full sort — a heap of
	// size skip+take for a small page, collect-and-introselect for a large one (see
	// ExecuteCoreSimpleTop). Rows and TotalCount match the classic full-sort pipeline; finite pages
	// break ties by encounter order. Unbounded take runs the classic pipeline unchanged.

	/// <summary>
	///   Executes the sorted query and returns the rows of rank <c>[skip, skip + take)</c>
	///   as a heap-allocated <see cref="QueryResults{T}"/> referencing the cached rows.
	/// </summary>
	/// <remarks>
	///   A finite <paramref name="take"/> selects the page without materializing and sorting every matched
	///   row; rows and <c>TotalCount</c> match the classic pipeline. Rows that compare equal are ordered by
	///   encounter order, so consecutive pages of an unchanged result partition it without duplicates or
	///   gaps. The unbounded default (<c>take = int.MaxValue</c>) runs the classic full sort, which is
	///   unstable and may order equal rows differently from a finite page over the same rows.
	/// </remarks>
	public static QueryResults<TValue> Execute<TDiscriminator, TExecutor, TKey, TValue, TResolver>(
		this in CacheQueryBuilderCombined<SortedQuery<TDiscriminator>, TExecutor, TKey, TValue, Resolvers<TResolver>, TValue> builder,
		int skip = 0, int take = int.MaxValue)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TDiscriminator : struct, IExecutableQuery
		where TResolver : struct, IJoinResolver
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		=> Unsafe.AsRef(in builder).ExecuteCoreSimpleTop(ref builder._resolverChain.Resolver, false, false, skip, take);

	/// <summary>
	///   Executes the sorted query and returns the rows of rank <c>[skip, skip + take)</c>
	///   as a heap-allocated <see cref="QueryResults{T}"/> of cloned rows.
	/// </summary>
	/// <remarks>
	///   A finite <paramref name="take"/> selects the page without materializing and sorting every matched
	///   row; rows and <c>TotalCount</c> match the classic pipeline. Rows that compare equal are ordered by
	///   encounter order, so consecutive pages of an unchanged result partition it without duplicates or
	///   gaps. The unbounded default (<c>take = int.MaxValue</c>) runs the classic full sort, which is
	///   unstable and may order equal rows differently from a finite page over the same rows.
	/// </remarks>
	public static QueryResults<TValue> ExecuteCloned<TDiscriminator, TExecutor, TKey, TValue, TResolver>(
		this in CacheQueryBuilderCombined<SortedQuery<TDiscriminator>, TExecutor, TKey, TValue, Resolvers<TResolver>, TValue> builder,
		int skip = 0, int take = int.MaxValue)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TDiscriminator : struct, IExecutableQuery
		where TResolver : struct, IJoinResolver
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		=> Unsafe.AsRef(in builder).ExecuteCoreSimpleTop(ref builder._resolverChain.Resolver,false, true, skip, take);

	/// <summary>
	///   Executes the sorted query and returns the rows of rank <c>[skip, skip + take)</c>
	///   as a pooled <see cref="QueryResults{T}"/> referencing the cached rows; the caller must dispose it.
	/// </summary>
	/// <remarks>
	///   A finite <paramref name="take"/> selects the page without materializing and sorting every matched
	///   row; rows and <c>TotalCount</c> match the classic pipeline. Rows that compare equal are ordered by
	///   encounter order, so consecutive pages of an unchanged result partition it without duplicates or
	///   gaps. The unbounded default (<c>take = int.MaxValue</c>) runs the classic full sort, which is
	///   unstable and may order equal rows differently from a finite page over the same rows.
	/// </remarks>
	public static QueryResults<TValue> ExecutePooled<TDiscriminator, TExecutor, TKey, TValue, TResolver>(
		this in CacheQueryBuilderCombined<SortedQuery<TDiscriminator>, TExecutor, TKey, TValue, Resolvers<TResolver>, TValue> builder,
		int skip = 0, int take = int.MaxValue)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TDiscriminator : struct, IExecutableQuery
		where TResolver : struct, IJoinResolver
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		=> Unsafe.AsRef(in builder).ExecuteCoreSimpleTop(ref builder._resolverChain.Resolver,true, false, skip, take);

	/// <summary>
	///   Executes the sorted query and returns the rows of rank <c>[skip, skip + take)</c>
	///   as a pooled <see cref="QueryResults{T}"/> of cloned rows; the caller must dispose it.
	/// </summary>
	/// <remarks>
	///   A finite <paramref name="take"/> selects the page without materializing and sorting every matched
	///   row; rows and <c>TotalCount</c> match the classic pipeline. Rows that compare equal are ordered by
	///   encounter order, so consecutive pages of an unchanged result partition it without duplicates or
	///   gaps. The unbounded default (<c>take = int.MaxValue</c>) runs the classic full sort, which is
	///   unstable and may order equal rows differently from a finite page over the same rows.
	/// </remarks>
	public static QueryResults<TValue> ExecutePooledCloned<TDiscriminator, TExecutor, TKey, TValue, TResolver>(
		this in CacheQueryBuilderCombined<SortedQuery<TDiscriminator>, TExecutor, TKey, TValue, Resolvers<TResolver>, TValue> builder,
		int skip = 0, int take = int.MaxValue)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TDiscriminator : struct, IExecutableQuery
		where TResolver : struct, IJoinResolver
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		=> Unsafe.AsRef(in builder).ExecuteCoreSimpleTop(ref builder._resolverChain.Resolver,true, true, skip, take);

	public static QueryResults<TValue> Execute<TDiscriminator, TExecutor, TKey, TValue, TResolver>(
		this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolver>, TValue> builder,
		int skip = 0, int take = int.MaxValue)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TDiscriminator : struct, IExecutableQuery
		where TResolver : struct, IJoinResolver
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		=> Unsafe.AsRef(in builder).ExecuteCoreSimple(ref builder._resolverChain.Resolver, false, false, skip, take);

	public static QueryResults<TValue> ExecuteCloned<TDiscriminator, TExecutor, TKey, TValue, TResolver>(
		this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue,  Resolvers<TResolver>, TValue> builder,
		int skip = 0, int take = int.MaxValue)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TDiscriminator : struct, IExecutableQuery
		where TResolver : struct, IJoinResolver
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		=> Unsafe.AsRef(in builder).ExecuteCoreSimple(ref builder._resolverChain.Resolver,false, true, skip, take);

	public static QueryResults<TValue> ExecutePooled<TDiscriminator, TExecutor, TKey, TValue, TResolver>(
		this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue,  Resolvers<TResolver>, TValue> builder,
		int skip = 0, int take = int.MaxValue)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TDiscriminator : struct, IExecutableQuery
		where TResolver : struct, IJoinResolver
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		=> Unsafe.AsRef(in builder).ExecuteCoreSimple(ref builder._resolverChain.Resolver,true, false, skip, take);

	public static QueryResults<TValue> ExecutePooledCloned<TDiscriminator, TExecutor, TKey, TValue, TResolver>(
		this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue,  Resolvers<TResolver>, TValue> builder,
		int skip = 0, int take = int.MaxValue)
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TDiscriminator : struct, IExecutableQuery
		where TResolver : struct, IJoinResolver
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
		=> Unsafe.AsRef(in builder).ExecuteCoreSimple(ref builder._resolverChain.Resolver,true, true, skip, take);

}


// public static class CacheQueryBuilderCombinedJoinLevel1Extensions {
//
// 	/// <summary>Join one-to-one via reverse index (level 1 → 2).</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, TRightValue?>>
// 		JoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1>> builder,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			CacheKeyValueIndex<TRightKey, TRightValue, TKey> rightIndex,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IBaseJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TRightKey, TRightValue>(rightCache, rightIndex, rightQueryFilter);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
//
// 	/// <summary>Join one-to-one via forward FK selector (level 1 → 2).</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, TRightValue?>>
// 		JoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1>> builder,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			Func<TValue, TRightKey> foreignKeySelector,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IBaseJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TRightKey, TRightValue>(rightCache, foreignKeySelector, rightQueryFilter);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
//
// 	/// <summary>Join one-to-many via reverse list index (level 1 → 2).</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, ManyResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, QueryResults<TRightValue>>>
// 		JoinMany<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1>> builder,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			CacheKeyValueListIndex<TRightKey, TRightValue, TKey> rightIndex,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IBaseJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new ManyResolver<TKey, TValue, TRightKey, TRightValue>(rightCache, rightIndex, rightQueryFilter);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, ManyResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, QueryResults<TRightValue>>>(
// 			new Resolvers<TResolverChain, ManyResolver<TKey, TValue, TRightKey, TRightValue>>(builder._resolverChain, resolver), true);
// 	}
//
// 	/// <summary>Inner join one-to-one via reverse index (level 1 → 2), filtering out nulls.</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, TRightValue?>>
// 		InnerJoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1>> builder,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			CacheKeyValueIndex<TRightKey, TRightValue, TKey> rightIndex,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IInnerJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TRightKey, TRightValue>(rightCache, rightIndex, rightQueryFilter, inner: true);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
//
// 	/// <summary>Inner join one-to-one via forward FK selector (level 1 → 2), filtering out nulls.</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, TRightValue?>>
// 		InnerJoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1>> builder,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			Func<TValue, TRightKey> foreignKeySelector,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IInnerJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TRightKey, TRightValue>(rightCache, foreignKeySelector, rightQueryFilter, inner: true);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
//
// 	/// <summary>Join one-to-one via left index + foreign key selector (level 1 → 2).</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>, JoinResult<TValue, T1, TRightValue?>>
// 		JoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, TIndexKey, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1>> builder,
// 			CacheKeyValueIndex<TIndexKey, TKey, TKey> leftIndex,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			Func<TIndexKey, TRightKey> foreignKeySelector,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IBaseJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TIndexKey : notnull
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>(rightCache, leftIndex, foreignKeySelector, rightQueryFilter);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>, JoinResult<TValue, T1, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
//
// 	/// <summary>Inner join one-to-one via left index + foreign key selector (level 1 → 2), filtering out nulls.</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>, JoinResult<TValue, T1, TRightValue?>>
// 		InnerJoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, TIndexKey, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1>> builder,
// 			CacheKeyValueIndex<TIndexKey, TKey, TKey> leftIndex,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			Func<TIndexKey, TRightKey> foreignKeySelector,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IInnerJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TIndexKey : notnull
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>(rightCache, leftIndex, foreignKeySelector, rightQueryFilter, inner: true);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>, JoinResult<TValue, T1, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
// }
// public static class CacheQueryBuilderCombinedJoinLevel2Extensions {
//
// 	/// <summary>Join one-to-one via reverse index (level 2 → 3).</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, TRightValue?>>
// 		JoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2>> builder,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			CacheKeyValueIndex<TRightKey, TRightValue, TKey> rightIndex,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IBaseJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TRightKey, TRightValue>(rightCache, rightIndex, rightQueryFilter);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
//
// 	/// <summary>Join one-to-one via forward FK selector (level 2 → 3).</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, TRightValue?>>
// 		JoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2>> builder,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			Func<TValue, TRightKey> foreignKeySelector,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IBaseJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TRightKey, TRightValue>(rightCache, foreignKeySelector, rightQueryFilter);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
//
// 	/// <summary>Join one-to-many via reverse list index (level 2 → 3).</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, ManyResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, QueryResults<TRightValue>>>
// 		JoinMany<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2>> builder,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			CacheKeyValueListIndex<TRightKey, TRightValue, TKey> rightIndex,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IBaseJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new ManyResolver<TKey, TValue, TRightKey, TRightValue>(rightCache, rightIndex, rightQueryFilter);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, ManyResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, QueryResults<TRightValue>>>(
// 			new Resolvers<TResolverChain, ManyResolver<TKey, TValue, TRightKey, TRightValue>>(builder._resolverChain, resolver), true);
// 	}
//
// 	/// <summary>Inner join one-to-one via reverse index (level 2 → 3), filtering out nulls.</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, TRightValue?>>
// 		InnerJoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2>> builder,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			CacheKeyValueIndex<TRightKey, TRightValue, TKey> rightIndex,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IInnerJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TRightKey, TRightValue>(rightCache, rightIndex, rightQueryFilter, inner: true);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
//
// 	/// <summary>Inner join one-to-one via forward FK selector (level 2 → 3), filtering out nulls.</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, TRightValue?>>
// 		InnerJoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2>> builder,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			Func<TValue, TRightKey> foreignKeySelector,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IInnerJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TRightKey, TRightValue>(rightCache, foreignKeySelector, rightQueryFilter, inner: true);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
//
// 	/// <summary>Join one-to-one via left index + foreign key selector (level 2 → 3).</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, TRightValue?>>
// 		JoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, TIndexKey, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2>> builder,
// 			CacheKeyValueIndex<TIndexKey, TKey, TKey> leftIndex,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			Func<TIndexKey, TRightKey> foreignKeySelector,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IBaseJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TIndexKey : notnull
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>(rightCache, leftIndex, foreignKeySelector, rightQueryFilter);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
//
// 	/// <summary>Inner join one-to-one via left index + foreign key selector (level 2 → 3), filtering out nulls.</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, TRightValue?>>
// 		InnerJoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, TIndexKey, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2>> builder,
// 			CacheKeyValueIndex<TIndexKey, TKey, TKey> leftIndex,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			Func<TIndexKey, TRightKey> foreignKeySelector,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IInnerJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TIndexKey : notnull
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>(rightCache, leftIndex, foreignKeySelector, rightQueryFilter, inner: true);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
// }
// public static class CacheQueryBuilderCombinedJoinLevel3Extensions {
//
// 	/// <summary>Join one-to-one via reverse index (level 3 → 4).</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, TRightValue?>>
// 		JoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, T3, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2, T3>> builder,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			CacheKeyValueIndex<TRightKey, TRightValue, TKey> rightIndex,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IBaseJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TRightKey, TRightValue>(rightCache, rightIndex, rightQueryFilter);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
//
// 	/// <summary>Join one-to-one via forward FK selector (level 3 → 4).</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, TRightValue?>>
// 		JoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, T3, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2, T3>> builder,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			Func<TValue, TRightKey> foreignKeySelector,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IBaseJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TRightKey, TRightValue>(rightCache, foreignKeySelector, rightQueryFilter);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
//
// 	/// <summary>Join one-to-many via reverse list index (level 3 → 4).</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, ManyResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, QueryResults<TRightValue>>>
// 		JoinMany<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, T3, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2, T3>> builder,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			CacheKeyValueListIndex<TRightKey, TRightValue, TKey> rightIndex,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IBaseJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new ManyResolver<TKey, TValue, TRightKey, TRightValue>(rightCache, rightIndex, rightQueryFilter);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, ManyResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, QueryResults<TRightValue>>>(
// 			new Resolvers<TResolverChain, ManyResolver<TKey, TValue, TRightKey, TRightValue>>(builder._resolverChain, resolver), true);
// 	}
//
// 	/// <summary>Inner join one-to-one via reverse index (level 3 → 4), filtering out nulls.</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, TRightValue?>>
// 		InnerJoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, T3, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2, T3>> builder,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			CacheKeyValueIndex<TRightKey, TRightValue, TKey> rightIndex,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IInnerJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TRightKey, TRightValue>(rightCache, rightIndex, rightQueryFilter, inner: true);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
//
// 	/// <summary>Inner join one-to-one via forward FK selector (level 3 → 4), filtering out nulls.</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, TRightValue?>>
// 		InnerJoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, T3, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2, T3>> builder,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			Func<TValue, TRightKey> foreignKeySelector,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IInnerJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TRightKey, TRightValue>(rightCache, foreignKeySelector, rightQueryFilter, inner: true);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
//
// 	/// <summary>Join one-to-one via left index + foreign key selector (level 3 → 4).</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, TRightValue?>>
// 		JoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, T3, TIndexKey, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2, T3>> builder,
// 			CacheKeyValueIndex<TIndexKey, TKey, TKey> leftIndex,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			Func<TIndexKey, TRightKey> foreignKeySelector,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IBaseJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TIndexKey : notnull
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>(rightCache, leftIndex, foreignKeySelector, rightQueryFilter);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
//
// 	/// <summary>Inner join one-to-one via left index + foreign key selector (level 3 → 4), filtering out nulls.</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, TRightValue?>>
// 		InnerJoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, T3, TIndexKey, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2, T3>> builder,
// 			CacheKeyValueIndex<TIndexKey, TKey, TKey> leftIndex,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			Func<TIndexKey, TRightKey> foreignKeySelector,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IInnerJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TIndexKey : notnull
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>(rightCache, leftIndex, foreignKeySelector, rightQueryFilter, inner: true);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
// }
// public static class CacheQueryBuilderCombinedJoinLevel4Extensions {
//
// 	/// <summary>Join one-to-one via reverse index (level 4 → 5).</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, T4, TRightValue?>>
// 		JoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, T3, T4, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2, T3, T4>> builder,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			CacheKeyValueIndex<TRightKey, TRightValue, TKey> rightIndex,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IBaseJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TRightKey, TRightValue>(rightCache, rightIndex, rightQueryFilter);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, T4, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
//
// 	/// <summary>Join one-to-one via forward FK selector (level 4 → 5).</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, T4, TRightValue?>>
// 		JoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, T3, T4, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2, T3, T4>> builder,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			Func<TValue, TRightKey> foreignKeySelector,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IBaseJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TRightKey, TRightValue>(rightCache, foreignKeySelector, rightQueryFilter);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, T4, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
//
// 	/// <summary>Join one-to-many via reverse list index (level 4 → 5).</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, ManyResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, T4, QueryResults<TRightValue>>>
// 		JoinMany<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, T3, T4, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2, T3, T4>> builder,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			CacheKeyValueListIndex<TRightKey, TRightValue, TKey> rightIndex,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IBaseJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new ManyResolver<TKey, TValue, TRightKey, TRightValue>(rightCache, rightIndex, rightQueryFilter);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, ManyResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, T4, QueryResults<TRightValue>>>(
// 			new Resolvers<TResolverChain, ManyResolver<TKey, TValue, TRightKey, TRightValue>>(builder._resolverChain, resolver), true);
// 	}
//
// 	/// <summary>Inner join one-to-one via reverse index (level 4 → 5), filtering out nulls.</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, T4, TRightValue?>>
// 		InnerJoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, T3, T4, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2, T3, T4>> builder,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			CacheKeyValueIndex<TRightKey, TRightValue, TKey> rightIndex,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IInnerJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TRightKey, TRightValue>(rightCache, rightIndex, rightQueryFilter, inner: true);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, T4, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
//
// 	/// <summary>Inner join one-to-one via forward FK selector (level 4 → 5), filtering out nulls.</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, T4, TRightValue?>>
// 		InnerJoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, T3, T4, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2, T3, T4>> builder,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			Func<TValue, TRightKey> foreignKeySelector,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IInnerJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TRightKey, TRightValue>(rightCache, foreignKeySelector, rightQueryFilter, inner: true);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, T4, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
//
// 	/// <summary>Join one-to-one via left index + foreign key selector (level 4 → 5).</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, T4, TRightValue?>>
// 		JoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, T3, T4, TIndexKey, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2, T3, T4>> builder,
// 			CacheKeyValueIndex<TIndexKey, TKey, TKey> leftIndex,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			Func<TIndexKey, TRightKey> foreignKeySelector,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IBaseJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TIndexKey : notnull
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>(rightCache, leftIndex, foreignKeySelector, rightQueryFilter);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, T4, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
//
// 	/// <summary>Inner join one-to-one via left index + foreign key selector (level 4 → 5), filtering out nulls.</summary>
// 	[MethodImpl(MethodImplOptions.AggressiveInlining)]
// 	public static CacheQueryBuilderCombined
// 		<TDiscriminator, TExecutor, TKey, TValue, Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, T4, TRightValue?>>
// 		InnerJoinOne<TDiscriminator, TExecutor, TResolverChain, TKey, TValue, T1, T2, T3, T4, TIndexKey, TRightKey, TRightValue>(
// 			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, JoinResult<TValue, T1, T2, T3, T4>> builder,
// 			CacheKeyValueIndex<TIndexKey, TKey, TKey> leftIndex,
// 			InMemoryDataCache<TRightKey, TRightValue> rightCache,
// 			Func<TIndexKey, TRightKey> foreignKeySelector,
// 			Func<JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>, JoinedCacheQueryBuilder<TKey, TRightKey, TRightValue>>? rightQueryFilter = null)
// 		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
// 		where TDiscriminator : struct, IInnerJoinable
// 		where TResolverChain : struct, IResolvers
// 		where TKey : notnull, IEquatable<TKey>
// 		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue>
// 		where TIndexKey : notnull
// 		where TRightKey : notnull, IEquatable<TRightKey>
// 		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue> {
// 		var resolver = new JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>(rightCache, leftIndex, foreignKeySelector, rightQueryFilter, inner: true);
// 		return Unsafe.AsRef(in builder).AddResolver<Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>, JoinResult<TValue, T1, T2, T3, T4, TRightValue?>>(
// 			new Resolvers<TResolverChain, JoinOneResolver<TKey, TValue, TIndexKey, TRightKey, TRightValue>>(builder._resolverChain, resolver), false);
// 	}
// }

/// <summary>
/// Extension method that promotes an unpaired <see cref="CacheQueryBuilderCombined{TDiscriminator,TLeftQuery,TLeftKey,TLeftValue,TResolverChain,TResult}"/>
/// to a paired one by seeding the candidate set from a symmetric index.
/// After promotion all subsequent <c>UseIndex</c> calls are intersect-only.
/// </summary>
public static class CacheQueryBuilderCombinedUseIndexAsPairsExtensions {

	/// <summary>
	/// Seeds paired candidates from <paramref name="symIndex"/> for the given
	/// <paramref name="lookupValues"/> and returns a new builder whose executor is
	/// <see cref="PairedCacheQueryBuilderCoreCombined{TLeft,TKey,TValue}"/>.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static CacheQueryBuilderCombined<
		TDiscriminator,
		PairedCacheQueryBuilderCoreCombined<TLeft, TKey, TValue>,
		TKey, TValue, TResolverChain, TResult>
		UseIndexAsPairs<TDiscriminator, TLeft, TResolverChain, TResult, TKey, TValue>(
			this in CacheQueryBuilderCombined<
				TDiscriminator,
				CacheQueryBuilderCoreCombined<TKey, TValue>,
				TKey, TValue, TResolverChain, TResult> builder,
			CacheSymmetricKeyValueListIndex<TKey, TValue, TLeft> symIndex,
			ReadOnlySpan<TLeft> lookupValues)
		where TDiscriminator : struct, IIndexNarrower
		where TResolverChain : struct, IResolvers
		where TLeft : notnull, IEquatable<TLeft>
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>, ICacheClonable<TValue> {

		// Seed the paired candidate set from the symmetric index.
		var pairs = new ValueSet<JoinedKeyPair<TLeft, TKey>, DefaultKeyComparer<JoinedKeyPair<TLeft, TKey>>>();
		symIndex.IntersectValues(lookupValues, ref pairs, add: true);

		// Construct the paired core with the seeded candidates.
		var pairedCore = new PairedCacheQueryBuilderCoreCombined<TLeft, TKey, TValue>(
			builder._leftQuery._dataCache, pairs);

		// Return a new combined builder with TExecutor switched to the paired core.
		return new CacheQueryBuilderCombined<
			TDiscriminator,
			PairedCacheQueryBuilderCoreCombined<TLeft, TKey, TValue>,
			TKey, TValue, TResolverChain, TResult>(
			builder._discriminator,
			pairedCore,
			builder._resolverChain,
			0);
	}
}

#endregion
