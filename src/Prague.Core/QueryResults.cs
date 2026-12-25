namespace Prague.Core;

using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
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
		ArrayStore.Set(_array!, _offset + _count, item);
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
	// Single knob: two pooled buffers inline (two JoinMany slots); a chain holding more leases its overflow entries
	// from a pool and returns them on Dispose, so a deep pooled chain allocates nothing per execution either.
	internal const int InlineCapacity = 2;

	private struct PooledBufferEntry {
		internal Array Buffer;
		internal Action<Array> Returner;
	}

	[InlineArray(InlineCapacity)]
	private struct InlineEntries {
		private PooledBufferEntry _e0;
	}

	/// <summary>
	///   The overflow entries of one execution. A disposer is a struct inside a struct, so stale copies of a result
	///   hold the same lease: the generation, bumped on release, tells the copy that still owns it from one taken
	///   before a Dispose. A stale copy's Dispose is then a no-op instead of returning another execution's buffers.
	/// </summary>
	private sealed class OverflowLease {
		private const int PoolCap = 64;
		private static readonly ConcurrentQueue<OverflowLease> Pool = new();

		internal PooledBufferEntry[] Entries;
		// ushort, so the disposer's copy fits in padding beside _active: QueryResults (and with it every joined row
		// slot) keeps its size. A stale copy is misread only if disposed exactly 65,536 reuses of this lease later.
		internal ushort Generation;

		private OverflowLease(int size) => Entries = new PooledBufferEntry[size];

		internal static OverflowLease Rent(int size) {
			if (Pool.TryDequeue(out var lease)) {
				if (lease.Entries.Length < size)
					lease.Entries = new PooledBufferEntry[size];
				return lease;
			}
			return new(size);
		}

		// The used entries are cleared first, so a pooled lease roots no buffer; the bump retires every copy's claim.
		internal void Release(int used) {
			Array.Clear(Entries, 0, used);
			Generation++;
			if (Pool.Count < PoolCap)
				Pool.Enqueue(this);
		}
	}

	private InlineEntries _inline;
	private OverflowLease? _overflow; // leased only when the chain holds more than InlineCapacity buffers
	private int _count;
	private ushort _generation;
	private readonly bool _active;

	// capacity is the chain's Many-join count — the exact upper bound on registered buffers
	// (a Many join with no matched lefts rents nothing, so registrations never exceed it).
	public QueryResultsDisposer(int capacity) {
		_active = true;
		if (capacity > InlineCapacity) {
			_overflow = OverflowLease.Rent(capacity - InlineCapacity);
			_generation = _overflow.Generation;
		}
	}

	/// <summary>True only for a disposer built for pooling — gates whether buffers are registered (replaces the old null check).</summary>
	public readonly bool IsActive => _active;

	// False for a copy taken before the lease was released: that copy owns nothing any more.
	private readonly bool OwnsOverflow => _overflow is not null && _overflow.Generation == _generation;

	/// <summary>Register a pooled buffer to be returned to <see cref="ArrayPool{T}.Shared"/> on dispose.</summary>
	public void AddPooledBuffer<T>(T[] buffer)
		=> AddEntry(new PooledBufferEntry { Buffer = buffer, Returner = PragueArrayReturn<T>.Return });

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void AddEntry(PooledBufferEntry entry) {
		Debug.Assert(_overflow is null || OwnsOverflow, "a buffer registered on a disposed, absorbed or stale disposer");
		if (_count < InlineCapacity) {
			_inline[_count] = entry;
		} else {
			var oi = _count - InlineCapacity;
			// Nested joins register more buffers than the outer chain's Many count (one shared
			// partition per nesting level + each level's absorbed inner buffers), so grow on demand.
			// Non-nested queries size the lease exactly at construction and never reach this.
			if (_overflow is null || oi >= _overflow.Entries.Length)
				GrowOverflow(oi + 1);
			_overflow!.Entries[oi] = entry;
		}
		_count++;
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private void GrowOverflow(int min) {
		if (_overflow is null) {
			_overflow = OverflowLease.Rent(Math.Max(min, InlineCapacity));
			_generation = _overflow.Generation;
			return;
		}
		// The lease stays this disposer's; only its entries array grows.
		var grown = new PooledBufferEntry[Math.Max(min, _overflow.Entries.Length * 2)];
		Array.Copy(_overflow.Entries, grown, _count - InlineCapacity);
		_overflow.Entries = grown;
	}

	/// <summary>
	/// Moves another disposer's registered buffers into this one (transferring ownership), so a
	/// nested join's inner pooled buffers are returned exactly once when the OUTER result is
	/// disposed. The source's lease goes back to the pool here, which retires the source: a later
	/// Dispose of it is a no-op for a deep chain, and must not happen in any case.
	/// </summary>
	internal void Absorb(in QueryResultsDisposer other) {
		if (!other._active)
			return;
		var lease = other.OwnsOverflow ? other._overflow : null;
		if (other._overflow is not null && lease is null)
			return; // a stale copy: its entries belong to someone else now
		for (var i = 0; i < other._count; i++) {
			ref readonly var e = ref i < InlineCapacity ? ref other._inline[i] : ref lease!.Entries[i - InlineCapacity];
			AddEntry(e);
		}
		lease?.Release(Math.Max(0, other._count - InlineCapacity));
	}

	public void Dispose() {
		// Fire-once: zero the count up front and drop each entry's buffer root after
		// returning it, so a re-Dispose of this copy never hands a buffer back twice.
		// A copy whose lease was released elsewhere owns nothing and returns nothing. A
		// shallow chain has no lease, so its stale copies cannot be told apart: dispose once.
		var lease = _overflow;
		_overflow = null;
		if (lease is not null && lease.Generation != _generation) {
			_count = 0;
			return;
		}
		var count = _count;
		_count = 0;
		for (var i = 0; i < count; i++) {
			ref var entry = ref i < InlineCapacity ? ref _inline[i] : ref lease!.Entries[i - InlineCapacity];
			entry.Returner(entry.Buffer);
			if (i < InlineCapacity)
				entry = default;
		}
		lease?.Release(Math.Max(0, count - InlineCapacity));
	}
}
