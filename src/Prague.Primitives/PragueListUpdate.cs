namespace Prague.Core;

using System.Collections;
using System.Diagnostics;
using System.Runtime.CompilerServices;

/// <summary>
///   The editable list of an update model, the counterpart of <see cref="PragueList{T}" />. A write takes its array for
///   the cached row (<see cref="PragueCollectionsMarshal.TakeArray{T}" />), which a <see cref="List{T}" /> does not allow.
/// </summary>
/// <remarks>
///   The indexer and <c>foreach</c> return references, so an element that is a struct can be edited in place. Such a
///   reference points into the old array once an add has made the list grow, and into the cached row once a write has
///   taken the array: do not keep one past either.
/// </remarks>
[CollectionBuilder(typeof(PragueListUpdate), nameof(PragueListUpdate.Create))]
[DebuggerDisplay("Count = {Count}")]
public sealed class PragueListUpdate<T> : IList<T>, IReadOnlyList<T> {
	private T[]? _items; // null once a write has taken it
	private int _count;

	public PragueListUpdate() => _items = [];

	public PragueListUpdate(int capacity) => _items = capacity == 0 ? [] : new T[capacity];

	/// <summary>A list holding a copy of <paramref name="items" />.</summary>
	public PragueListUpdate(ReadOnlySpan<T> items) {
		_items = items.ToArray();
		_count = items.Length;
	}

	public int Count => AsSpan().Length;

	public ref T this[int index] => ref AsSpan()[index];

	T IList<T>.this[int index] {
		get => this[index];
		set => this[index] = value;
	}

	T IReadOnlyList<T>.this[int index] => this[index];

	bool ICollection<T>.IsReadOnly => false;

	public Span<T> AsSpan() => new(Items, 0, _count);

	/// <summary>The array belongs to a cached row after a write, so a list someone kept can no longer reach it.</summary>
	private T[] Items => _items ?? throw Taken();

	private static InvalidOperationException Taken()
		=> new("A write took this list for the cached row. To edit again, call ToUpdate() on the row, or inside an onWrite callback read the list from the update again.");

	public void Add(T item) {
		var items = Items;
		if (_count == items.Length)
			items = Grow(items, _count + 1);
		items[_count++] = item;
	}

	public void AddRange(ReadOnlySpan<T> items) {
		var own = Items;
		var count = _count + items.Length;
		// The span may be over this list's own array: Grow copies the array and leaves the old one as it was.
		if (count > own.Length)
			own = Grow(own, count);
		items.CopyTo(new Span<T>(own, _count, items.Length));
		_count = count;
	}

	public void Insert(int index, T item) {
		var items = Items;
		ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)index, (uint)_count, nameof(index));
		if (_count == items.Length)
			items = Grow(items, _count + 1);
		Array.Copy(items, index, items, index + 1, _count - index);
		items[index] = item;
		_count++;
	}

	public bool Remove(T item) {
		var index = IndexOf(item);
		if (index < 0)
			return false;
		RemoveAt(index);
		return true;
	}

	public void RemoveAt(int index) {
		var items = Items;
		ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)_count, nameof(index));
		_count--;
		Array.Copy(items, index + 1, items, index, _count - index);
		items[_count] = default!;
	}

	/// <summary>Removes every element <paramref name="match" /> accepts, in one pass, and returns how many went.</summary>
	public int RemoveAll(Predicate<T> match) {
		var items = AsSpan();
		var count = 0;
		foreach (var item in items)
			if (!match(item))
				items[count++] = item;
		items[count..].Clear();
		_count = count;
		return items.Length - count;
	}

	public void Clear() {
		AsSpan().Clear();
		_count = 0;
	}

	public int IndexOf(T item) => Array.IndexOf(Items, item, 0, _count);

	public bool Contains(T item) => IndexOf(item) >= 0;

	public void CopyTo(T[] array, int arrayIndex) => Array.Copy(Items, 0, array, arrayIndex, _count);

	public Enumerator GetEnumerator() => new(this);

	IEnumerator<T> IEnumerable<T>.GetEnumerator() {
		for (var i = 0; i < Count; i++)
			yield return this[i];
	}

	IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable<T>)this).GetEnumerator();

	internal T[]? TakeArray() {
		var items = Items;
		_items = null;
		return _count == 0 ? null : items.Length == _count ? items : items.AsSpan(0, _count).ToArray();
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private T[] Grow(T[] from, int needed) {
		var items = new T[Math.Max(needed, Math.Max(4, from.Length * 2))];
		Array.Copy(from, items, _count);
		return _items = items;
	}

	/// <summary>Follows the list as it is: elements added while it runs are visited.</summary>
	public struct Enumerator {
		private readonly PragueListUpdate<T> _list;
		private int _index;

		internal Enumerator(PragueListUpdate<T> list) {
			_list = list;
			_index = -1;
		}

		public readonly ref T Current => ref _list[_index];

		public bool MoveNext() => ++_index < _list.Count;
	}
}

/// <summary>Creates <see cref="PragueListUpdate{T}" /> values; <c>[a, b, .. rest]</c> compiles to <see cref="Create{T}" />.</summary>
public static class PragueListUpdate {
	/// <summary>Copies <paramref name="items" /> into a new list.</summary>
	public static PragueListUpdate<T> Create<T>(ReadOnlySpan<T> items) => new(items);
}
