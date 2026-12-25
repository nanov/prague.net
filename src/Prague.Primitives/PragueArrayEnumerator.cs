namespace Prague.Core;

/// <summary>
///   The <c>foreach</c> enumerator of <see cref="PragueList{T}" /> and <see cref="PragueArray{T}" />. A plain struct and not a
///   span enumerator, so a loop body may <c>await</c> or <c>yield</c>.
/// </summary>
public struct PragueArrayEnumerator<T> {
	private readonly T[] _items;
	private int _index;

	internal PragueArrayEnumerator(T[]? items) {
		_items = items ?? [];
		_index = -1;
	}

	public readonly ref readonly T Current => ref new ReadOnlySpan<T>(_items)[_index];

	public bool MoveNext() => ++_index < _items.Length;
}
