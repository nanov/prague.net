namespace Prague.Core;

using System.Collections;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

/// <summary>
///   A read-only list for cached types: one array, no interface call on <see cref="Count" />, the indexer or
///   <c>foreach</c>. <c>default</c> is the empty list. Its mutable counterpart is <see cref="List{T}" />, which
///   <see cref="ToList" /> returns.
/// </summary>
/// <remarks>
///   It cannot be written through, but it does not freeze its elements: an element with setters can still be changed.
///   Converting it to <see cref="IReadOnlyList{T}" /> boxes it. Two lists are equal when they share one array;
///   compare <see cref="AsSpan" /> to compare elements.
/// </remarks>
[CollectionBuilder(typeof(PragueList), nameof(PragueList.Create))]
[DebuggerDisplay("Count = {Count}")]
public readonly struct PragueList<T> : IReadOnlyList<T>, IEquatable<PragueList<T>> {
	private readonly T[]? _items;

	/// <summary>Takes the array as it is; null and empty both become <c>default</c>.</summary>
	internal PragueList(T[]? items) => _items = items is { Length: > 0 } ? items : null;

	internal T[]? Items => _items;

	public int Count => _items is null ? 0 : _items.Length;

	public bool IsEmpty => _items is null;

	// Through the span: default(PragueList<T>) then fails as an index out of range, not as a null reference.
	public ref readonly T this[int index] => ref AsSpan()[index];

	T IReadOnlyList<T>.this[int index] => this[index];

	public ReadOnlySpan<T> AsSpan() => new(_items);

	public ReadOnlyMemory<T> AsMemory() => new(_items);

	/// <summary>A new list with the same elements.</summary>
	public List<T> ToList() {
		var list = new List<T>(Count);
		CollectionsMarshal.SetCount(list, Count);
		AsSpan().CopyTo(CollectionsMarshal.AsSpan(list));
		return list;
	}

	/// <summary>A new array with the same elements.</summary>
	public T[] ToArray() => AsSpan().ToArray();

	public PragueArrayEnumerator<T> GetEnumerator() => new(_items);

	IEnumerator<T> IEnumerable<T>.GetEnumerator() => ((IEnumerable<T>)(_items ?? [])).GetEnumerator();

	IEnumerator IEnumerable.GetEnumerator() => (_items ?? []).GetEnumerator();

	public bool Equals(PragueList<T> other) => ReferenceEquals(_items, other._items);

	public override bool Equals(object? obj) => obj is PragueList<T> other && Equals(other);

	public override int GetHashCode() => _items is null ? 0 : RuntimeHelpers.GetHashCode(_items);

	public static bool operator ==(PragueList<T> left, PragueList<T> right) => left.Equals(right);

	public static bool operator !=(PragueList<T> left, PragueList<T> right) => !left.Equals(right);
}

/// <summary>Creates <see cref="PragueList{T}" /> values; <c>[a, b, .. rest]</c> compiles to <see cref="Create{T}" />.</summary>
public static class PragueList {
	/// <summary>Copies <paramref name="items" /> into a new list.</summary>
	public static PragueList<T> Create<T>(ReadOnlySpan<T> items) => items.IsEmpty ? default : new(items.ToArray());
}
