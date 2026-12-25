namespace Prague.Core;

using System.Runtime.CompilerServices;
using Collections;

/// <summary>
///   Where a joined table sits inside a result row. The offset is the same for every row of a type, so a resolver asks
///   the row type for it once per execution and then reaches the slot of each row by adding it. Asking per row costs a
///   walk through the links of a linked row (measured at 4 times the whole query at 8 joins).
/// </summary>
internal static class SlotOffset {
	/// <summary>The byte offset of the slot at <paramref name="position" />; position 0 is the left row, 1 the first join.</summary>
	[MethodImpl(MethodImplOptions.NoInlining)]
	public static nint Of<TRow>(int position) where TRow : IJoinResult {
		TRow row = default!;
		return Unsafe.ByteOffset(ref Unsafe.As<TRow, byte>(ref row), ref row.TUnsafeGetValAt<byte>(position));
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static ref TSlot At<TRow, TSlot>(ref TRow row, nint offset)
		=> ref Unsafe.As<byte, TSlot>(ref Unsafe.AddByteOffset(ref Unsafe.As<TRow, byte>(ref row), offset));
}

/// <summary>One joined table's slot across every row of the result map: how a join resolver reads and fills its column.</summary>
internal ref struct SlotAccessor<TKey, TJoinResult>
	: IUnsafeValueAccessor<TKey>
	where TKey : IEquatable<TKey>
	where TJoinResult : IJoinResult {

	private ref ValueDictionary<TKey, TJoinResult, DefaultKeyComparer<TKey>> _results;
	private readonly nint _offset;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public SlotAccessor(ref ValueDictionary<TKey, TJoinResult, DefaultKeyComparer<TKey>> results, int position) {
		_results = ref results;
		_offset = SlotOffset.Of<TJoinResult>(position);
	}

	public ReadOnlySpan<TKey> Keys => _results.Keys;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public ref TValue GetValueRef<TValue>(TKey key) {
		ref var v = ref _results.GetValueRef(key);
		if (Unsafe.IsNullRef(ref v))
			return ref Unsafe.NullRef<TValue>()!;
		return ref SlotOffset.At<TJoinResult, TValue>(ref v, _offset);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public ref TValue GetValueRefOrAddDefault<TValue>(TKey key, out bool exists) {
		ref var v = ref _results.GetValueRefOrAddDefault(key, out exists);
		return ref SlotOffset.At<TJoinResult, TValue>(ref v, _offset);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public ref TRightValue GetValueRef<TKey1, TRightValue>(TKey1 key) where TKey1 : IEquatable<TKey1>
		=> ref GetValueRef<TRightValue>(Unsafe.As<TKey1, TKey>(ref key));

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public ref TRightValue GetValueRefOrAddDefault<TKey1, TRightValue>(TKey1 key, out bool exists) where TKey1 : IEquatable<TKey1>
		=> ref GetValueRefOrAddDefault<TRightValue>(Unsafe.As<TKey1, TKey>(ref key), out exists);

	public ReadOnlySpan<TKey1> GetKeys<TKey1>() where TKey1 : IEquatable<TKey1> {
		var keys = _results.Keys;
		return Unsafe.As<ReadOnlySpan<TKey>, ReadOnlySpan<TKey1>>(ref keys);
	}

	/// <summary>This accessor's slot of the row at <paramref name="index" /> — the row order is <see cref="GetKeys{TKey1}" />'s. The fused JoinOne fill's per-row write (frozen pipeline design §7.1).</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public ref TRightValue GetSlotAt<TRightValue>(int index)
		=> ref SlotOffset.At<TJoinResult, TRightValue>(ref _results.ValuesMutable[index], _offset);

	/// <summary>Drops the rows whose slot is <see langword="null"/> / <c>default</c> — an inner fused join's misses — keeping the order of the rest.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void PruneNullSlots<TRightValue>()
		=> _results.Filter(new SlotNonNullFilter<TKey, TJoinResult, TRightValue>(_offset));

	/// <summary>Drops the rows whose slot is an empty <see cref="QueryResults{TInnerValue}"/> — an inner <c>JoinMany</c>'s lefts without a right after the frozen pipeline's post-pass fill (design §7.2 as implemented) — keeping the order of the rest.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void PruneEmptyManySlots<TInnerValue>()
		=> _results.Filter(new SlotNonEmptyManyFilter<TKey, TJoinResult, TInnerValue>(_offset));

	/// <summary>Drops the rows whose <see cref="int"/> slot is <c>0</c> — an inner count join's lefts without a right in the frozen pipeline — keeping the order of the rest.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void PruneZeroCountSlots()
		=> _results.Filter(new SlotNonZeroCountFilter<TKey, TJoinResult>(_offset));

	/// <summary>
	/// Count-join analog of <see cref="RetainNonEmptyManySlots"/>: drops result-map entries where this
	/// accessor's <see cref="int"/> slot is <c>0</c>, then narrows
	/// <paramref name="candidates"/> to the surviving keys. Used by <c>InnerCountJoin</c>. Struct-dispatched
	/// filter — zero allocation.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void RetainNonZeroCountSlots<TKey1>(ref ValueSet<TKey1, DefaultKeyComparer<TKey1>> candidates) where TKey1 : IEquatable<TKey1> {
		_results.Filter(new SlotNonZeroCountFilter<TKey, TJoinResult>(_offset));
		var keys = _results.Keys;
		Unsafe.As<ValueSet<TKey1, DefaultKeyComparer<TKey1>>, ValueSet<TKey, DefaultKeyComparer<TKey>>>(ref candidates).IntersectWith(keys);
	}

	/// <summary>
	/// Drops result-map entries where this accessor's slot is
	/// <see langword="null"/> / <c>default</c>, then narrows <paramref name="candidates"/>
	/// to the surviving keys. Used by inner-join resolvers (notably LeftSym fan-out) to
	/// prune stale slots from prior chained resolvers without per-pair miss callbacks.
	/// Struct-dispatched filter — JIT inlines the Keep check; zero heap allocation.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void RetainNonNullSlots<TKey1, TRightValue>(ref ValueSet<TKey1, DefaultKeyComparer<TKey1>> candidates) where TKey1 : IEquatable<TKey1> {
		_results.Filter(new SlotNonNullFilter<TKey, TJoinResult, TRightValue>(_offset));
		var keys = _results.Keys;
		Unsafe.As<ValueSet<TKey1, DefaultKeyComparer<TKey1>>, ValueSet<TKey, DefaultKeyComparer<TKey>>>(ref candidates).IntersectWith(keys);
	}

	/// <summary>
	/// The inner post-walk by key: drops result-map entries whose key <paramref name="keep"/> rejects, then
	/// narrows <paramref name="candidates"/> to the surviving keys — <see cref="RetainNonNullSlots"/> for a slot
	/// that cannot be null (a struct right value). Struct-dispatched filter; the slot is not read.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void RetainRows<TKey1, TKeep>(TKeep keep, ref ValueSet<TKey1, DefaultKeyComparer<TKey1>> candidates)
		where TKey1 : IEquatable<TKey1>
		where TKeep : struct, IRowKeyPredicate<TKey1> {
		_results.Filter(new RowKeyFilter<TKey, TJoinResult, TKey1, TKeep>(keep));
		var keys = _results.Keys;
		Unsafe.As<ValueSet<TKey1, DefaultKeyComparer<TKey1>>, ValueSet<TKey, DefaultKeyComparer<TKey>>>(ref candidates).IntersectWith(keys);
	}

	/// <summary>
	/// The first inner join's post-walk: narrows <paramref name="candidates"/> to the result keys without a
	/// filter pass — every row the first inner join created is a match.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void NarrowCandidatesToRows<TKey1>(ref ValueSet<TKey1, DefaultKeyComparer<TKey1>> candidates) where TKey1 : IEquatable<TKey1> {
		var keys = _results.Keys;
		Unsafe.As<ValueSet<TKey1, DefaultKeyComparer<TKey1>>, ValueSet<TKey, DefaultKeyComparer<TKey>>>(ref candidates).IntersectWith(keys);
	}

	/// <summary>Drops the rows whose key <paramref name="keep"/> rejects, keeping the order of the rest — <see cref="PruneNullSlots"/> for a struct right value.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void PruneRows<TKey1, TKeep>(TKeep keep)
		where TKey1 : IEquatable<TKey1>
		where TKeep : struct, IRowKeyPredicate<TKey1>
		=> _results.Filter(new RowKeyFilter<TKey, TJoinResult, TKey1, TKeep>(keep));

	/// <summary>
	/// JoinMany analog of <see cref="RetainNonNullSlots"/>: drops result-map entries
	/// where this accessor's slot is an empty <see cref="QueryResults{TInnerValue}"/>
	/// (Count == 0 — either no rights matched the leftKey, or filter rejected them all),
	/// then narrows <paramref name="candidates"/> to surviving keys. Used by InnerJoinMany.
	/// Struct-dispatched filter — zero allocation.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void RetainNonEmptyManySlots<TKey1, TInnerValue>(ref ValueSet<TKey1, DefaultKeyComparer<TKey1>> candidates) where TKey1 : IEquatable<TKey1> {
		_results.Filter(new SlotNonEmptyManyFilter<TKey, TJoinResult, TInnerValue>(_offset));
		var keys = _results.Keys;
		Unsafe.As<ValueSet<TKey1, DefaultKeyComparer<TKey1>>, ValueSet<TKey, DefaultKeyComparer<TKey>>>(ref candidates).IntersectWith(keys);
	}
}

internal readonly struct SlotNonNullFilter<TKey, TJoinResult, TRightValue>(nint offset)
	: ValueDictionary<TKey, TJoinResult, DefaultKeyComparer<TKey>>.IValueDictionaryFilter<TKey, TJoinResult>
	where TKey : IEquatable<TKey>
	where TJoinResult : IJoinResult {
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool Keep(TKey key, ref TJoinResult value)
		=> SlotOffset.At<TJoinResult, TRightValue>(ref value, offset) is not null;
}

internal readonly struct SlotNonEmptyManyFilter<TKey, TJoinResult, TInnerValue>(nint offset)
	: ValueDictionary<TKey, TJoinResult, DefaultKeyComparer<TKey>>.IValueDictionaryFilter<TKey, TJoinResult>
	where TKey : IEquatable<TKey>
	where TJoinResult : IJoinResult {
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool Keep(TKey key, ref TJoinResult value)
		=> SlotOffset.At<TJoinResult, QueryResults<TInnerValue>>(ref value, offset).Count > 0;
}

internal readonly struct SlotNonZeroCountFilter<TKey, TJoinResult>(nint offset)
	: ValueDictionary<TKey, TJoinResult, DefaultKeyComparer<TKey>>.IValueDictionaryFilter<TKey, TJoinResult>
	where TKey : IEquatable<TKey>
	where TJoinResult : IJoinResult {
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool Keep(TKey key, ref TJoinResult value)
		=> SlotOffset.At<TJoinResult, int>(ref value, offset) != 0;
}
