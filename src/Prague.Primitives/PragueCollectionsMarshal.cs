namespace Prague.Core;

/// <summary>
///   Moves an array into and out of <see cref="PragueList{T}" /> and <see cref="PragueArray{T}" /> without a copy, for
///   serializers and generated code. Whoever holds the array can change what readers see: hand it over and drop it.
/// </summary>
public static class PragueCollectionsMarshal {
	/// <summary>Wraps <paramref name="items" />; the caller must not write to it afterwards.</summary>
	public static PragueList<T> AsPragueList<T>(T[]? items) => new(items);

	/// <summary>Wraps <paramref name="items" />; the caller must not write to it afterwards.</summary>
	public static PragueArray<T> AsPragueArray<T>(T[]? items) => new(items);

	/// <summary>The array behind <paramref name="list" />, empty for an empty list. Read it, never write to it.</summary>
	public static T[] AsArray<T>(PragueList<T> list) => list.Items ?? [];

	/// <summary>The array behind <paramref name="array" />, empty for an empty one. Read it, never write to it.</summary>
	public static T[] AsArray<T>(PragueArray<T> array) => array.Items ?? [];

	/// <summary>
	///   Hands the array of an edited list to a row, without a copy unless the list has spare slots. Null for an
	///   empty list.
	/// </summary>
	/// <remarks>The list cannot be used afterwards: every member of it throws. A reference or span taken from it earlier still points into the row, so do not keep one.</remarks>
	public static T[]? TakeArray<T>(PragueListUpdate<T> list) => list.TakeArray();
}
