namespace Prague.Core;

using System.Buffers;
using System.Collections;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Collections;
using Utils;

/// <summary>
/// Non-generic interface for query results that can be enumerated as objects and disposed.
/// </summary>
public interface IQueryResults : IDisposable {
	int Count { get; }
	IEnumerable<object> AsEnumerable();

	// Default-implemented so existing implementors stay source-compatible.
	bool Truncated => false;
}

[DebuggerDisplay("Count = {Count}")]
public readonly struct QueryResults<T> : IList<T>, IReadOnlyList<T>, IDisposable, IQueryResults {
	public static QueryResults<T> Empty { get; } = new([]);

	private readonly T[]? _array;
	private readonly int _offset;
	private readonly int _capacity;
	private readonly int _count;
	private readonly int _totalCount;
	private readonly bool _isPooled;
	// Sits next to _isPooled so it lands in that bool's tail padding — QueryResultsSizeTests pins
	// sizeof(QueryResults<T>) so this stays free.
	private readonly bool _truncated;
	private readonly ArrayPool<T>? _pool;
	private readonly QueryResultsDisposer _disposer;

	internal QueryResults(int totalCount) {
		_array = Array.Empty<T>();
		_offset = 0;
		_capacity = 0;
		_isPooled = false;
		_totalCount = totalCount;
	}

	internal QueryResults(int capacity, bool shouldPool) {
		_array = shouldPool ? PragueArrayPool<T>.Pool.Rent(capacity) : new T[capacity];
		_offset = 0;
		_capacity = _array.Length;
		_isPooled = shouldPool;
		_pool = shouldPool ? PragueArrayPool<T>.Pool : null;
	}

	internal QueryResults(int capacity, ArrayPool<T> pool) {
		_array = pool.Rent(capacity);
		_offset = 0;
		_capacity = _array.Length;
		_isPooled = true;
		_pool = pool;
	}

	private QueryResults(T[] array, bool isPooled = false) {
		_array = array;
		_offset = 0;
		_capacity = array.Length;
		_isPooled = isPooled;
	}

	private QueryResults(T[] array, int offset, int count, int actualCount, bool isPooled = false) {
		// Negative values discovered though conversion to high values when converted to unsigned
		if ((uint)offset > (uint)array.Length || (uint)count > (uint)(array.Length - offset))
			throw RangeException(array, offset, count);

		_array = array;
		_isPooled = isPooled;
		_offset = offset;
		_capacity = count;
		_count = actualCount;
		_totalCount = actualCount;
	}

	private QueryResults(int capacity, int offset, int count, int totalCount, bool shouldPool) {
		_array = shouldPool ? PragueArrayPool<T>.Pool.Rent(capacity) : new T[capacity];
		_offset = offset;
		_count = count;
		_totalCount = totalCount;
		_capacity = _array.Length;
		_isPooled = shouldPool;
		_pool = shouldPool ? PragueArrayPool<T>.Pool : null;
	}

	private QueryResults(int capacity, int offset, int count, int totalCount, ArrayPool<T> pool) {
		_array = pool.Rent(capacity);
		_offset = offset;
		_count = count;
		_totalCount = totalCount;
		_capacity = _array.Length;
		_isPooled = true;
		_pool = pool;
	}

	private static Exception RangeException(T[] array, int offset, int count) {
		if (offset < 0)
			return new ArgumentOutOfRangeException(nameof(offset), "Must be positive");
		if (count < 0)
			return new ArgumentOutOfRangeException(nameof(count), "Must be positive");

		Debug.Assert(array.Length - offset < count);
		return new ArgumentException("Offset out of array bounds");
	}

	public int Count => _count;
	public int TotalCount => _totalCount;

	/// <summary>
	/// True when at least one row was dropped because the slot was already full. Only reachable
	/// when the cache is written while the query runs, and never for a non-joined result. Callers
	/// that would rather fail than serve a short list can branch on it.
	/// </summary>
	public bool Truncated => _truncated;

	public T this[int index] {
		get => (uint)index >= (uint)_count
			? throw new ArgumentOutOfRangeException(nameof(index))
			: _array![_offset + index];
		set {
			if ((uint)index >= (uint)_count)
				throw new ArgumentOutOfRangeException(nameof(index));
			_array![_offset + index] = value;
		}
	}

	internal static QueryResults<T> EmptyWithTotalCount(int totalCount) {
		return totalCount is 0 ? Empty : new QueryResults<T>(totalCount);
	}

	/// <summary>
	/// Creates a QueryResults from an existing array. Used by join builders that manage their own arrays.
	/// </summary>
	internal static QueryResults<T> FromArray(T[] array, int offset, int count, int totalCount, bool isPooled) {
		return new QueryResults<T>(array, offset, count, totalCount, isPooled, PragueArrayPool<T>.Pool, default);
	}

	/// <summary>
	/// Creates a QueryResults from an existing array with a disposer. Used by unified join builders.
	/// </summary>
	internal static QueryResults<T> FromArray(T[] array, int offset, int count, int totalCount, bool isPooled, in QueryResultsDisposer disposer) {
		return new QueryResults<T>(array, offset, count, totalCount, isPooled, PragueArrayPool<T>.Pool, in disposer);
	}

	private QueryResults(T[] array, int offset, int count, int totalCount, bool isPooled, ArrayPool<T>? pool, in QueryResultsDisposer disposer) {
		if ((uint)offset > (uint)array.Length || (uint)count > (uint)(array.Length - offset))
			throw RangeException(array, offset, count);

		_array = array;
		_offset = offset;
		_capacity = count;
		_count = count;
		_totalCount = totalCount;
		_isPooled = isPooled;
		_pool = pool;
		_disposer = disposer;
	}

	public Enumerator GetEnumerator() {
		return new Enumerator(this);
	}

	public void Dispose() {
		// Write-through (same trick as the _array null-out below): Dispose zeroes the
		// disposer's entry count in place, so a second Dispose of this instance cannot
		// re-return the registered child buffers. A plain call on the readonly field
		// would mutate a defensive copy and lose the guard.
		Unsafe.AsRef(in _disposer).Dispose();

		if (!_isPooled || _array is null || _array.Length is 0)
			return;

		(_pool ?? PragueArrayPool<T>.Pool).Return(_array, RuntimeHelpers.IsReferenceOrContainsReferences<T>());
		Unsafe.AsRef<T[]?>(in _array) = null;
	}

	public override int GetHashCode() {
		return _array is null ? 0 : HashCode.Combine(_offset, _count, _array.GetHashCode());
	}

	public override bool Equals(object? obj) {
		return obj is QueryResults<T> other && Equals(other);
	}

	public bool Equals(QueryResults<T> other) {
		return _array == other._array && _offset == other._offset && _count == other._count;
	}

	public void CopyTo(T[] destination) {
		CopyTo(destination, 0);
	}

	public void CopyTo(T[] destination, int destinationIndex) {
		Array.Copy(_array!, _offset, destination, destinationIndex, _count);
	}

	public void CopyTo(QueryResults<T> destination) {
		destination.SetEmptyIfNotInitilized();

		if (_count > destination._count)
			throw new IndexOutOfRangeException();

		Array.Copy(_array!, _offset, destination._array!, destination._offset, _count);
	}

	[MethodImpl(MethodImplOptions.AggressiveOptimization)]
	public QueryResults<TMapped> Map<TMapped>(Func<T, TMapped> mapper) {
		if (_count == 0)
			return QueryResults<TMapped>.Empty;
		var results = new QueryResults<TMapped>(_capacity, 0, _count, _totalCount, _isPooled);
		QueryResultMarshal.Map(AsSpan(), results.AsSpan(), mapper);
		Dispose();
		return results;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public QueryResults<T> Slice(int index) {
		return (uint)index > (uint)_count
			? throw new ArgumentOutOfRangeException(nameof(index))
			: new QueryResults<T>(_array!, _offset + index, _count - index, _count - index, _isPooled);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public QueryResults<T> Slice(int index, int count) {
		if ((uint)index > (uint)_count || (uint)count > (uint)(_count - index))
			throw new ArgumentOutOfRangeException(nameof(index));

		return new QueryResults<T>(_array!, _offset + index, count, count, _isPooled);
	}

	public void SliceLeaveTotalCount(int index, int count) {
		if ((uint)index > (uint)_count || (uint)count > (uint)(_count - index))
			throw new ArgumentOutOfRangeException(nameof(index));

		Unsafe.AsRef(in _offset) = _offset + index;
		Unsafe.AsRef(in _capacity) = count;
		Unsafe.AsRef(in _count) = count;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Sort<TComparer>(TComparer comparer) where TComparer : IComparer<T> {
		StableSort.Sort(AsSpan(), comparer);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Memory<T> AsMemory() {
		if (_array is null || _count is 0)
			return Memory<T>.Empty;

		return new Memory<T>(_array!, _offset, _count);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Span<T> AsSpan() {
		return new Span<T>(_array!, _offset, _count);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void CloneElements<TCloner>(TCloner cloner) where TCloner : struct, ICloner<T> {
		var span = AsSpan();
		QueryResultMarshal.CloneInPlace(span, cloner);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void CloneElements() {
		if (!typeof(T).IsAssignableTo(typeof(ICacheClonable<T>)))
			return;
		CloneElements(default(UnsafeCacheClonableCloner<T>));
	}

	// A join slot is a fixed partition of one shared buffer, so it cannot grow. A resolver that
	// sized the slot from a live index count can deliver more rows than it reserved (the index is
	// written concurrently); the query must still not fail — see context/joins.md, "Concurrency".
	// The row is dropped, the result is marked Truncated and the drop is counted.
	internal int UnsafeAdd(T item) {
		if (_count == _capacity)
			return DropOverflowRow();
		_array![_offset + _count] = item;
		var count = _count;
		Unsafe.AsRef(in _count) += 1;
		Unsafe.AsRef(in _totalCount) += 1;
		return count;
	}

	// Cold half of the fast/slow split — NoInlining keeps it out of UnsafeAdd's inlined frame.
	[MethodImpl(MethodImplOptions.NoInlining)]
	private int DropOverflowRow() {
		Unsafe.AsRef(in _truncated) = true;
		QueryResultsDiagnostics.RecordDroppedRow();
		QueryResultsDiagnostics.AssertNoSlotOverflow(_count, _capacity);
		return -1;
	}

	internal void UnsafeSetTotal(int total) {
		Unsafe.AsRef(in _totalCount) = total;
	}

	internal void SetPendingCapacity(int capacity) {
		Unsafe.AsRef(in _capacity) = capacity;
	}

	/// <summary>A slot filled as one contiguous run by the frozen <c>JoinMany</c> fill: capacity, count and total are the run's length; <see cref="AssignSharedBuffer" /> then gives it the buffer.</summary>
	internal void SetFilled(int count) {
		Unsafe.AsRef(in _capacity) = count;
		Unsafe.AsRef(in _count) = count;
		Unsafe.AsRef(in _totalCount) = count;
	}

	internal int AssignSharedBuffer(T[] sharedArray, int offset) {
		if (_capacity is 0) {
			Unsafe.AsRef(in _array) = Array.Empty<T>();
			return offset;
		}

		Unsafe.AsRef(in _array) = sharedArray;
		Unsafe.AsRef(in _offset) = offset;
		return offset + _capacity;
	}

	public T[] ToArray() {
		if (_array is null)
			return Array.Empty<T>();

		if (!_isPooled && _offset == 0 && _count == _array.Length)
			return _array;

		var array = new T[_count];
		Array.Copy(_array, _offset, array, 0, _count);
		Dispose();
		return array;
	}

	public T[] ToPooledArray() {
		return ToPooledArray(PragueArrayPool<T>.Pool);
	}

	public T[] ToPooledArray(ArrayPool<T> pool) {
		if (_array is null)
			return Array.Empty<T>();

		if (_isPooled && ReferenceEquals(pool, _pool ?? PragueArrayPool<T>.Pool) && _offset == 0) {
			var arr = _array;
			Unsafe.AsRef<T[]?>(in _array) = null;
			return arr;
		}

		var array = pool.Rent(_count); // new T[_count];
		Array.Copy(_array, _offset, array, 0, _count);
		Dispose();
		return array;
	}

	[MethodImpl(MethodImplOptions.AggressiveOptimization)]
	public List<T> ToList() {
		if (_array is null)
			return new List<T>();

		if (_offset == 0 && _count == _array.Length) {
			var s = new List<T>(_array);
			Dispose();
			return s;
		}

		var span = AsSpan();
		var list = new List<T>(span.Length);
		CollectionsMarshal.SetCount(list, span.Length);
		span.CopyTo(CollectionsMarshal.AsSpan(list));
		Dispose();
		return list;
	}

	[MethodImpl(MethodImplOptions.AggressiveOptimization)]
	public HashSet<T> ToHashSet() {
		if (_array is null)
			return new HashSet<T>();

		if (_offset == 0 && _count == _array.Length) {
			var s = new HashSet<T>(_array);
			Dispose();
			return s;
		}

		var span = AsSpan();
		var set = new HashSet<T>(span.Length);
		ref var searchSpace = ref MemoryMarshal.GetReference(span);
		for (var i = 0; i < span.Length; i++)
			set.Add(Unsafe.Add(ref searchSpace, i));
		Dispose();
		return set;
	}

	[MethodImpl(MethodImplOptions.AggressiveOptimization)]
	public Dictionary<TKey, T> ToDictionary<TKey>(Func<T, TKey> keySelector) where TKey : notnull {
		if (_array is null)
			return new Dictionary<TKey, T>();

		var span = AsSpan();
		var dictionary = new Dictionary<TKey, T>(span.Length);
		ref var searchSpace = ref MemoryMarshal.GetReference(span);
		for (var i = 0; i < span.Length; i++) {
			ref var item = ref Unsafe.Add(ref searchSpace, i);
			var key = keySelector(item);
			ref var valueRef = ref CollectionsMarshal.GetValueRefOrAddDefault(dictionary, key, out var exists);

			if (exists)
				throw new ArgumentException($"An item with the same key has already been added. Key: {key}");

			valueRef = item;
		}

		Dispose();
		return dictionary;
	}

	[MethodImpl(MethodImplOptions.AggressiveOptimization)]
	public Dictionary<TKey, TValue> ToDictionary<TKey, TValue>(Func<T, TKey> keySelector, Func<T, TValue> valueSelector)
		where TKey : notnull {
		if (_array is null)
			return new Dictionary<TKey, TValue>();

		var span = AsSpan();
		var dictionary = new Dictionary<TKey, TValue>(span.Length);
		ref var searchSpace = ref MemoryMarshal.GetReference(span);
		for (var i = 0; i < span.Length; i++) {
			ref var item = ref Unsafe.Add(ref searchSpace, i);
			var key = keySelector(item);
			ref var valueRef = ref CollectionsMarshal.GetValueRefOrAddDefault(dictionary, key, out var exists);

			if (exists)
				throw new ArgumentException($"An item with the same key has already been added. Key: {key}");

			valueRef = valueSelector(item);
		}

		Dispose();
		return dictionary;
	}

	public static bool operator ==(QueryResults<T> a, QueryResults<T> b) {
		return a.Equals(b);
	}

	public static bool operator !=(QueryResults<T> a, QueryResults<T> b) {
		return !(a == b);
	}

	public static implicit operator ReadOnlySpan<T>(in QueryResults<T> results) {
		return results.AsSpan();
	}

	T IList<T>.this[int index] {
		get {
			if (index < 0 || index >= _count)
				throw new ArgumentOutOfRangeException(nameof(index));

			return _array![_offset + index];
		}

		set {
			if (index < 0 || index >= _count)
				throw new ArgumentOutOfRangeException(nameof(index));

			_array![_offset + index] = value;
		}
	}

	int IList<T>.IndexOf(T item) {
		var index = Array.IndexOf(_array!, item, _offset, _count);
		Debug.Assert(index < 0 || (index >= _offset && index < _offset + _count));
		return index >= 0 ? index - _offset : -1;
	}

	void IList<T>.Insert(int index, T item) {
		throw new NotSupportedException();
	}

	void IList<T>.RemoveAt(int index) {
		throw new NotSupportedException();
	}

	T IReadOnlyList<T>.this[int index] {
		get {
			if (index < 0 || index >= _count)
				throw new ArgumentOutOfRangeException(nameof(index));

			return _array![_offset + index];
		}
	}

	bool ICollection<T>.IsReadOnly => true;

	void ICollection<T>.Add(T item) {
		throw new NotSupportedException();
	}

	void ICollection<T>.Clear() {
		throw new NotSupportedException();
	}

	bool ICollection<T>.Contains(T item) {
		var index = Array.IndexOf(_array!, item, _offset, _count);
		Debug.Assert(index < 0 || (index >= _offset && index < _offset + _count));
		return index >= 0;
	}

	bool ICollection<T>.Remove(T item) {
		throw new NotSupportedException();
	}

	IEnumerator<T> IEnumerable<T>.GetEnumerator() {
		return new Enumerator(this);
	}

	IEnumerator IEnumerable.GetEnumerator() {
		return ((IEnumerable<T>)this).GetEnumerator();
	}

	IEnumerable<object> IQueryResults.AsEnumerable() {
		for (var i = 0; i < _count; i++)
			yield return _array![_offset + i]!;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void SetEmptyIfNotInitilized() {
		if (_array == null)
			Unsafe.AsRef(in _array) = Array.Empty<T>();
	}

	public struct Enumerator : IEnumerator<T> {
		private readonly T[]? _array;
		private readonly int _start;
		private readonly int _end; // cache Offset + Count, since it's a little slow
		private int _current;

		internal Enumerator(QueryResults<T> arraySegment) {
			var array = arraySegment._array ?? Array.Empty<T>();
			Debug.Assert(arraySegment._offset >= 0);
			Debug.Assert(arraySegment._count >= 0);
			Debug.Assert(arraySegment._offset + arraySegment._count <= array.Length);

			_array = array;
			_start = arraySegment._offset;
			_end = arraySegment._offset + arraySegment._count;
			_current = arraySegment._offset - 1;
		}

		public bool MoveNext() {
			if (_current >= _end)
				return false;
			_current++;
			return _current < _end;
		}

		public ref T Current {
			get {
				if (_current < _start)
					throw new InvalidOperationException("Not started?");
				if (_current >= _end)
					throw new InvalidOperationException("Ended?");
				return ref _array![_current];
			}
		}

		// Explicit: IEnumerator<T>.Current is by-value; the by-ref Current above is what foreach binds to.
		T IEnumerator<T>.Current => Current;

		object? IEnumerator.Current => Current;

		void IEnumerator.Reset() {
			_current = _start - 1;
		}

		public void Dispose() {
		}
	}
}

/// <summary>
/// Caches one <see cref="ArrayPool{T}.Return"/> delegate per closed element type so registering a
/// pooled buffer with a <see cref="QueryResultsDisposer"/> allocates no per-call closure — the
/// delegate is created once at type init and the buffer is passed as the (already-allocated) state.
/// </summary>
internal static class PragueArrayReturn<T> {
	internal static readonly Action<Array> Return = static a =>
		PragueArrayPool<T>.Pool.Return((T[])a, RuntimeHelpers.IsReferenceOrContainsReferences<T>());
}

/// <summary>
/// Collects pooled child buffers rented during a join so they are returned to the pool exactly once
/// when the owning <see cref="QueryResults{T}"/> is disposed. The disposer type cannot be statically
/// determined at the join builder level (the right value types vary per resolver), so buffers are
/// stored type-erased as <see cref="Array"/> alongside their cached per-type returner — see
/// <see cref="PragueArrayReturn{T}"/>. Capacity is the number of Many joins in the chain.
///
/// A <see langword="struct"/> embedded by value in <see cref="QueryResults{T}"/> so the common pooled
/// join carries no extra heap object: the first <see cref="InlineCapacity"/> buffers live in the inline
/// storage and only deeper chains (manyCount &gt; InlineCapacity) rent the single <c>_overflow</c> array.
/// <c>default</c> is inert (<see cref="IsActive"/> is <see langword="false"/>, <see cref="Dispose"/> a
/// no-op) — that replaces the old null sentinel.
/// </summary>
public struct QueryResultsDisposer {
	// Single knob: two pooled buffers inline (two JoinMany slots); a chain holding more rents the overflow array from
	// a pool and returns it on Dispose, so a deep pooled chain allocates nothing per execution either.
	internal const int InlineCapacity = 2;

	private struct PooledBufferEntry {
		internal Array Buffer;
		internal Action<Array> Returner;
	}

	[InlineArray(InlineCapacity)]
	private struct InlineEntries {
		private PooledBufferEntry _e0;
	}

	private InlineEntries _inline;
	private PooledBufferEntry[]? _overflow; // rented from the pool only when capacity > InlineCapacity
	private int _count;
	private readonly bool _active;

	// capacity is the chain's Many-join count — the exact upper bound on registered buffers
	// (a Many join with no matched lefts rents nothing, so registrations never exceed it).
	public QueryResultsDisposer(int capacity) {
		_active = true;
		_overflow = capacity > InlineCapacity ? ArrayPool<PooledBufferEntry>.Shared.Rent(capacity - InlineCapacity) : null;
	}

	/// <summary>True only for a disposer built for pooling — gates whether buffers are registered (replaces the old null check).</summary>
	public readonly bool IsActive => _active;

	/// <summary>Register a pooled buffer to be returned to <see cref="ArrayPool{T}.Shared"/> on dispose.</summary>
	public void AddPooledBuffer<T>(T[] buffer)
		=> AddEntry(new PooledBufferEntry { Buffer = buffer, Returner = PragueArrayReturn<T>.Return });

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void AddEntry(PooledBufferEntry entry) {
		if (_count < InlineCapacity) {
			_inline[_count] = entry;
		} else {
			var oi = _count - InlineCapacity;
			// Nested joins register more buffers than the outer chain's Many count (one shared
			// partition per nesting level + each level's absorbed inner buffers), so grow on demand.
			// Non-nested queries size _overflow exactly at construction and never reach this.
			if (_overflow is null || oi >= _overflow.Length)
				GrowOverflow(oi + 1);
			_overflow![oi] = entry;
		}
		_count++;
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private void GrowOverflow(int min) {
		var size = _overflow is null ? Math.Max(min, InlineCapacity) : Math.Max(min, _overflow.Length * 2);
		var grown = ArrayPool<PooledBufferEntry>.Shared.Rent(size);
		if (_overflow is not null) {
			Array.Copy(_overflow, grown, _count - InlineCapacity);
			ReturnOverflow(_overflow, _count - InlineCapacity);
		}
		_overflow = grown;
	}

	/// <summary>
	/// Moves another disposer's registered buffers into this one (transferring ownership), so a
	/// nested join's inner pooled buffers are returned exactly once when the OUTER result is
	/// disposed. The source disposer must NOT be disposed afterwards (its entries now live here).
	/// </summary>
	internal void Absorb(in QueryResultsDisposer other) {
		if (!other._active)
			return;
		for (var i = 0; i < other._count; i++) {
			ref readonly var e = ref i < InlineCapacity ? ref other._inline[i] : ref other._overflow![i - InlineCapacity];
			AddEntry(e);
		}
	}

	public void Dispose() {
		// Fire-once: zero the count up front and drop each entry's buffer root after
		// returning it, so a re-Dispose (or a Dispose of a copy taken afterwards) can
		// never hand the same buffer to the pool twice.
		var count = _count;
		var overflow = _overflow;
		_overflow = null;
		if (count == 0) {
			if (overflow is not null)
				ArrayPool<PooledBufferEntry>.Shared.Return(overflow);
			return;
		}
		_count = 0;
		for (var i = 0; i < count; i++) {
			ref var entry = ref i < InlineCapacity ? ref _inline[i] : ref overflow![i - InlineCapacity];
			entry.Returner(entry.Buffer);
			entry = default;
		}
		// Every used entry was cleared above, so nothing the next renter sees roots a buffer.
		if (overflow is not null)
			ArrayPool<PooledBufferEntry>.Shared.Return(overflow);
	}

	// The used entries are cleared before the array goes back, so it roots no buffer while pooled.
	private static void ReturnOverflow(PooledBufferEntry[] overflow, int used) {
		Array.Clear(overflow, 0, used);
		ArrayPool<PooledBufferEntry>.Shared.Return(overflow);
	}
}
