namespace Prague.Core;

using System.Runtime.CompilerServices;
using Collections;

/// <summary>An instance of a join row, to call its members where the type is not known to be one.</summary>
internal static class JoinRowSort<TRow> {
	/// <summary>Boxed once. Null for a type that is no join row, which a sort of joined rows never has.</summary>
	public static readonly IJoinResult Row = (default(TRow) as IJoinResult)!;
}

/// <summary>
///   A sort in the middle of a join chain: the rows are <typeparamref name="TFullResult" />, the comparer takes
///   <typeparamref name="TPrefix" />, the row as it was when the query sorted it.
/// </summary>
internal static class RowPrefix<TFullResult, TPrefix>
	where TFullResult : struct, IJoinResult
	where TPrefix : struct, IJoinResult {
	/// <summary>
	///   Where in the longer row a whole shorter one lies, in bytes; -1 when it does not. The runtime orders the fields of each
	///   row type itself, so this is measured, not assumed. A <see cref="Joined{TPrevious, TSlot}" /> holds the shorter row as a
	///   field, at any depth; a <c>JoinResult</c> has the same positions unless a later slot is a reference and an earlier
	///   one is not.
	/// </summary>
	internal static readonly nint Offset = Measure();

	/// <summary><typeparamref name="TRow" /> is <typeparamref name="TPrefix" />, as the sorter knows it: without the constraints.</summary>
	internal static void Sort<TKey, TRow, TComparer>(ref ValueDictionary<TKey, TFullResult, DefaultKeyComparer<TKey>> results, TComparer comparer, int skip, int take)
		where TKey : IEquatable<TKey>
		where TComparer : IComparer<TRow> {
		var offset = Offset;
		if (offset >= 0)
			results.SortAndCrop(new InPlace<TRow, TComparer>(comparer, offset), skip, take);
		else
			SortByCopies<TKey, TRow, TComparer>(ref results, comparer, skip, take);
	}

	/// <summary>Each shorter row is put together once, not in every comparison.</summary>
	private static void SortByCopies<TKey, TRow, TComparer>(ref ValueDictionary<TKey, TFullResult, DefaultKeyComparer<TKey>> results, TComparer comparer, int skip, int take)
		where TKey : IEquatable<TKey>
		where TComparer : IComparer<TRow> {
		var count = results.Count;
		if (count <= 0)
			return;

		var buffer = PragueArrayPool<TPrefix>.Pool.Rent(count);
		try {
			var prefixes = buffer.AsSpan(0, count);
			var rows = results.ValuesMutable;
			for (var i = 0; i < rows.Length; i++)
				rows[i].CopyPrefixTo(ref prefixes[i]);
			StableSort.SortInPlaceBy(rows, results.KeysMutable, prefixes, new InPlaceSelf<TRow, TComparer>(comparer));
		} finally {
			PragueArrayPool<TPrefix>.Pool.Return(buffer, RuntimeHelpers.IsReferenceOrContainsReferences<TPrefix>());
		}
		results.CropSorted(skip, take);
	}

	private static nint Measure() {
		TFullResult full = default;
		TPrefix prefix = default;
		var offset = PositionOf(ref full, 0) - PositionOf(ref prefix, 0);
		if (offset < 0 || offset + Unsafe.SizeOf<TPrefix>() > Unsafe.SizeOf<TFullResult>())
			return -1;
		for (var slot = 1; slot <= TPrefix.Joins; slot++)
			if (PositionOf(ref full, slot) - PositionOf(ref prefix, slot) != offset)
				return -1;
		return offset;
	}

	private static nint PositionOf<TRow>(ref TRow row, int slot) where TRow : struct, IJoinResult
		=> Unsafe.ByteOffset(ref Unsafe.As<TRow, byte>(ref row), ref slot == 0 ? ref row.UnsafeGetLeft<byte>() : ref row.TUnsafeGetValAt<byte>(slot));

	private struct InPlace<TRow, TComparer>(TComparer comparer, nint offset) : IInComparer<TFullResult>
		where TComparer : IComparer<TRow> {
		private TComparer _comparer = comparer;
		private readonly nint _offset = offset; // here, not read from the static: that is a lookup in code shared by reference types

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public int Compare(in TFullResult x, in TFullResult y)
			=> _comparer.Compare(
				Unsafe.As<TFullResult, TRow>(ref Unsafe.AddByteOffset(ref Unsafe.AsRef(in x), _offset)),
				Unsafe.As<TFullResult, TRow>(ref Unsafe.AddByteOffset(ref Unsafe.AsRef(in y), _offset)));
	}

	private struct InPlaceSelf<TRow, TComparer>(TComparer comparer) : IInComparer<TPrefix>
		where TComparer : IComparer<TRow> {
		private TComparer _comparer = comparer;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public int Compare(in TPrefix x, in TPrefix y)
			=> _comparer.Compare(Unsafe.As<TPrefix, TRow>(ref Unsafe.AsRef(in x)), Unsafe.As<TPrefix, TRow>(ref Unsafe.AsRef(in y)));
	}
}
