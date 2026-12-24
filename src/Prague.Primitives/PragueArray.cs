namespace Prague.Core;

using System.Collections;
using System.Diagnostics;
using System.Runtime.CompilerServices;

/// <summary>
///   A read-only array for cached types, <c>PragueArray&lt;byte&gt;</c> for a binary member above all. <c>default</c> is
///   the empty array. Its mutable counterpart is a <c>T[]</c>, which <see cref="ToArray" /> returns.
/// </summary>
/// <remarks>The same storage and the same rules as <see cref="PragueList{T}" />.</remarks>
[CollectionBuilder(typeof(PragueArray), nameof(PragueArray.Create))]
[DebuggerDisplay("Length = {Length}")]
public readonly struct PragueArray<T> : IReadOnlyList<T>, IEquatable<PragueArray<T>> {
	private readonly T[]? _items;

	/// <summary>Takes the array as it is; null and empty both become <c>default</c>.</summary>
	internal PragueArray(T[]? items) => _items = items is { Length: > 0 } ? items : null;

	internal T[]? Items => _items;

	public int Length => _items is null ? 0 : _items.Length;

	public bool IsEmpty => _items is null;

	int IReadOnlyCollection<T>.Count => Length;

	// Through the span: default(PragueArray<T>) then fails as an index out of range, not as a null reference.
	public ref readonly T this[int index] => ref AsSpan()[index];

	T IReadOnlyList<T>.this[int index] => this[index];

	public ReadOnlySpan<T> AsSpan() => new(_items);

	public ReadOnlyMemory<T> AsMemory() => new(_items);

	/// <summary>A new array with the same elements.</summary>
	public T[] ToArray() => AsSpan().ToArray();

	public PragueArrayEnumerator<T> GetEnumerator() => new(_items);

	IEnumerator<T> IEnumerable<T>.GetEnumerator() => ((IEnumerable<T>)(_items ?? [])).GetEnumerator();

	IEnumerator IEnumerable.GetEnumerator() => (_items ?? []).GetEnumerator();

	public bool Equals(PragueArray<T> other) => ReferenceEquals(_items, other._items);

	public override bool Equals(object? obj) => obj is PragueArray<T> other && Equals(other);

	public override int GetHashCode() => _items is null ? 0 : RuntimeHelpers.GetHashCode(_items);

	public static implicit operator ReadOnlySpan<T>(PragueArray<T> array) => array.AsSpan();

	public static bool operator ==(PragueArray<T> left, PragueArray<T> right) => left.Equals(right);

	public static bool operator !=(PragueArray<T> left, PragueArray<T> right) => !left.Equals(right);
}

/// <summary>Creates <see cref="PragueArray{T}" /> values; <c>[a, b, .. rest]</c> compiles to <see cref="Create{T}" />.</summary>
public static class PragueArray {
	/// <summary>Copies <paramref name="items" /> into a new array.</summary>
	public static PragueArray<T> Create<T>(ReadOnlySpan<T> items) => items.IsEmpty ? default : new(items.ToArray());
}
