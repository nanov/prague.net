namespace Prague.Core;

using System.ComponentModel;
using System.Runtime.CompilerServices;
using Collections;

/// <summary>
///   A join row of any depth: the row before this join, and what this join added. The first join of a query gives a
///   <see cref="JoinResult{TLeft, T1}" />, each one after it wraps the row so far, so
///   <c>orders.Query().JoinWithCustomer().JoinWithOrderLine()</c> is a
///   <c>Joined&lt;JoinResult&lt;Order, Customer?&gt;, QueryResults&lt;OrderLine&gt;&gt;</c>. Generated properties name
///   the tables (<c>row.Order</c>, <c>row.Customer</c>, <c>row.OrderLines</c>).
/// </summary>
/// <remarks>As large as the flat <c>JoinResult</c> of the same tables: a nested struct field adds no size and no indirection. The order of the fields in memory is the runtime's.</remarks>
public readonly struct Joined<TPrevious, TSlot> : IJoinResult
	where TPrevious : struct, IJoinResult {
	/// <summary>The row before this join.</summary>
	public readonly TPrevious Previous;

	/// <summary>What this join added: the matching row, or <see cref="QueryResults{T}" /> of them.</summary>
	public readonly TSlot? Slot;

	static int IJoinResult.Joins {
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get => TPrevious.Joins + 1;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	ref T IJoinResult.UnsafeGetLeft<T>() => ref Unsafe.AsRef(in Previous).UnsafeGetLeft<T>();

	ref T IJoinResult.TUnsafeGetValAt<T>(int index) {
		if (index == TPrevious.Joins + 1)
			return ref Unsafe.As<TSlot, T>(ref Unsafe.AsRef(in Slot)!);
		return ref Unsafe.AsRef(in Previous).TUnsafeGetValAt<T>(index);
	}

	void IJoinResult.SortByPrefix<TKey, TFullResult, TSorted, TComparer>(ref ValueDictionary<TKey, TFullResult, DefaultKeyComparer<TKey>> results, TComparer comparer, int skip, int take)
		=> results.SortAndCrop(new PrefixComparer<TFullResult, Joined<TPrevious, TSlot>, TSorted, TComparer>(comparer), skip, take);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void IJoinResult.CopyPrefixTo<TPrefix>(ref TPrefix prefix) {
		if (typeof(TPrefix) == typeof(TPrevious)) {
			prefix = Unsafe.As<TPrevious, TPrefix>(ref Unsafe.AsRef(in Previous));
			return;
		}
		Unsafe.AsRef(in Previous).CopyPrefixTo(ref prefix);
		if (TPrefix.Joins > TPrevious.Joins)
			prefix.TUnsafeGetValAt<TSlot?>(TPrevious.Joins + 1) = Slot;
	}
}

/// <summary>
///   <see cref="Joined{TPrevious, TSlot}" /> for a table that two foreign keys link to: <typeparamref name="TLink" /> says
///   which one this join went through. Without it an order's buyer and its seller would be the same type, and
///   <c>row.Seller</c> would compile on a row that holds the buyer.
/// </summary>
/// <remarks><typeparamref name="TLink" /> is a name only: no value of it exists, and the layout is that of the row without it.</remarks>
public readonly struct Joined<TPrevious, TSlot, TLink> : IJoinResult
	where TPrevious : struct, IJoinResult
	where TLink : struct {
	/// <summary>The row before this join.</summary>
	public readonly TPrevious Previous;

	/// <summary>What this join added: the matching row, or <see cref="QueryResults{T}" /> of them.</summary>
	public readonly TSlot? Slot;

	static int IJoinResult.Joins {
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get => TPrevious.Joins + 1;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	ref T IJoinResult.UnsafeGetLeft<T>() => ref Unsafe.AsRef(in Previous).UnsafeGetLeft<T>();

	ref T IJoinResult.TUnsafeGetValAt<T>(int index) {
		if (index == TPrevious.Joins + 1)
			return ref Unsafe.As<TSlot, T>(ref Unsafe.AsRef(in Slot)!);
		return ref Unsafe.AsRef(in Previous).TUnsafeGetValAt<T>(index);
	}

	void IJoinResult.SortByPrefix<TKey, TFullResult, TSorted, TComparer>(ref ValueDictionary<TKey, TFullResult, DefaultKeyComparer<TKey>> results, TComparer comparer, int skip, int take)
		=> results.SortAndCrop(new PrefixComparer<TFullResult, Joined<TPrevious, TSlot, TLink>, TSorted, TComparer>(comparer), skip, take);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void IJoinResult.CopyPrefixTo<TPrefix>(ref TPrefix prefix) {
		if (typeof(TPrefix) == typeof(TPrevious)) {
			prefix = Unsafe.As<TPrevious, TPrefix>(ref Unsafe.AsRef(in Previous));
			return;
		}
		Unsafe.AsRef(in Previous).CopyPrefixTo(ref prefix);
		if (TPrefix.Joins > TPrevious.Joins)
			prefix.TUnsafeGetValAt<TSlot?>(TPrevious.Joins + 1) = Slot;
	}
}

/// <summary>
///   The row a query starts from, before any join, where the first join is a <see cref="Joined{TPrevious, TSlot, TLink}" />.
/// </summary>
public readonly struct JoinRoot<TRow> : IJoinResult {
	/// <summary>The cache's row.</summary>
	public readonly TRow Row;

	static int IJoinResult.Joins => 0;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	ref T IJoinResult.UnsafeGetLeft<T>() => ref Unsafe.As<TRow, T>(ref Unsafe.AsRef(in Row));

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	ref T IJoinResult.TUnsafeGetValAt<T>(int index) => ref Unsafe.As<TRow, T>(ref Unsafe.AsRef(in Row));

	void IJoinResult.SortByPrefix<TKey, TFullResult, TSorted, TComparer>(ref ValueDictionary<TKey, TFullResult, DefaultKeyComparer<TKey>> results, TComparer comparer, int skip, int take)
		=> results.SortAndCrop(new PrefixComparer<TFullResult, JoinRoot<TRow>, TSorted, TComparer>(comparer), skip, take);

	void IJoinResult.CopyPrefixTo<TPrefix>(ref TPrefix prefix) => prefix.UnsafeGetLeft<TRow>() = Row;
}

/// <summary>An instance of a join row, to call its members where the type is not known to be one.</summary>
internal static class JoinRowSort<TRow> {
	/// <summary>Boxed once. Null for a type that is no join row, which a sort of joined rows never has.</summary>
	public static readonly IJoinResult Row = (default(TRow) as IJoinResult)!;
}

/// <summary>Compares rows by <typeparamref name="TPrefix" />, the shorter row they had when the query sorted them, which is <typeparamref name="TRow" /> to the comparer.</summary>
internal struct PrefixComparer<TFullResult, TPrefix, TRow, TComparer>(TComparer comparer) : IInComparer<TFullResult>
	where TFullResult : struct, IJoinResult
	where TPrefix : struct, IJoinResult
	where TComparer : IComparer<TRow> {
	private TComparer _comparer = comparer;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public int Compare(in TFullResult x, in TFullResult y) {
		TPrefix left = default, right = default;
		Unsafe.AsRef(in x).CopyPrefixTo(ref left);
		Unsafe.AsRef(in y).CopyPrefixTo(ref right);
		return _comparer.Compare(Unsafe.As<TPrefix, TRow>(ref left), Unsafe.As<TPrefix, TRow>(ref right));
	}
}

/// <summary>What generated join methods are written with; not meant to be called by hand.</summary>
/// <remarks>
///   A join appends one resolver to the chain and one slot to the row. The chain side is generic in what came before,
///   the row side is only a type, so a generated join works at every depth by presenting the query as one that has not
///   joined yet (<see cref="BeforeJoin" />), calling the ordinary first-join method, and putting the real row type back
///   (AfterJoin).
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class PragueJoins {
	/// <summary>The query with its row type set back to the plain cache row, which is what the first-join methods extend.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TValue>
		BeforeJoin<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TRow>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TRow> builder)
		where TDiscriminator : struct
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>
		where TResolverChain : struct, IResolvers
		where TRow : struct, IJoinResult
		=> Unsafe.AsRef(in builder).AddResolver<TResolverChain, TValue>(builder._resolverChain, false);

	/// <summary>
	///   The query after a join made through <see cref="BeforeJoin" />, its row type now <paramref name="before" />'s row with
	///   the new slot. <paramref name="before" /> is read for its type only.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TJoinedChain, Joined<TRow, TSlot>>
		AfterJoin<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TJoinedChain, TRow, TSlot>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TJoinedChain, JoinResult<TValue, TSlot>> joined,
			in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TRow> before)
		where TDiscriminator : struct
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>
		where TResolverChain : struct, IResolvers
		where TJoinedChain : struct, IResolvers
		where TRow : struct, IJoinResult
		=> Unsafe.AsRef(in joined).AddResolver<TJoinedChain, Joined<TRow, TSlot>>(joined._resolverChain, false);

	/// <summary>AfterJoin with the name of the link the join went through; <paramref name="link" /> is read for its type only.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TJoinedChain, Joined<TRow, TSlot, TLink>>
		AfterJoin<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TJoinedChain, TRow, TSlot, TLink>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TJoinedChain, JoinResult<TValue, TSlot>> joined,
			in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TResolverChain, TRow> before,
			TLink link)
		where TDiscriminator : struct
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>
		where TResolverChain : struct, IResolvers
		where TJoinedChain : struct, IResolvers
		where TRow : struct, IJoinResult
		where TLink : struct
		=> Unsafe.AsRef(in joined).AddResolver<TJoinedChain, Joined<TRow, TSlot, TLink>>(joined._resolverChain, false);

	/// <summary>The query after its first join, its row type naming the link the join went through.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TJoinedChain, Joined<JoinRoot<TValue>, TSlot, TLink>>
		AfterFirstJoin<TDiscriminator, TExecutor, TKey, TValue, TJoinedChain, TSlot, TLink>(
			this in CacheQueryBuilderCombined<TDiscriminator, TExecutor, TKey, TValue, TJoinedChain, JoinResult<TValue, TSlot>> joined,
			TLink link)
		where TDiscriminator : struct
		where TExecutor : struct, ICandidatesExecutor<TKey, TValue>
		where TKey : notnull, IEquatable<TKey>
		where TValue : ICacheEquatable<TValue>
		where TJoinedChain : struct, IResolvers
		where TLink : struct
		=> Unsafe.AsRef(in joined).AddResolver<TJoinedChain, Joined<JoinRoot<TValue>, TSlot, TLink>>(joined._resolverChain, false);
}
