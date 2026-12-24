namespace Prague.Core;

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Collections;

/// <summary>
///   How the eager indexed-inner phase reads a left value at the moment it reserves a result row
///   (<c>Unsafe{Right}BindingAccessor</c>, emitted by <c>JoinResults.tt</c>). A row and its left are created
///   together, so a left removed after its row exists stays in the result of the query that matched it, and
///   a row can never be handed out with a default <c>Left</c>. The strategy is a struct type argument picked
///   once per execution — unfiltered, filtered, or none — so the reservation carries no per-row choice.
/// </summary>
internal interface ILeftRead<TKey, TValue> {
	/// <summary><see langword="false" /> for <see cref="NoLeftRead{TKey,TValue}" /> alone; JIT-folded.</summary>
	static abstract bool Binds { get; }

	bool TryRead(TKey key, [MaybeNullWhen(false)] out TValue value);
}

/// <summary>The left store's point read: the left as it is at the reservation.</summary>
internal readonly struct LeftRead<TKey, TValue> : ILeftRead<TKey, TValue>
	where TKey : notnull {
	private readonly ConcurrentCacheStore<TKey, TValue> _store;

	public LeftRead(ConcurrentCacheStore<TKey, TValue> store) => _store = store;

	public static bool Binds => true;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool TryRead(TKey key, [MaybeNullWhen(false)] out TValue value) => _store.TryGetValue(key, out value);
}

/// <summary>
///   The point read under the left query's <c>Where</c>: the value that goes into the row is the value the
///   predicate accepted, which is what the base read's own predicate pass guaranteed before.
/// </summary>
internal readonly struct FilteredLeftRead<TKey, TValue> : ILeftRead<TKey, TValue>
	where TKey : notnull {
	private readonly ConcurrentCacheStore<TKey, TValue> _store;
	private readonly Predicate<TValue> _filter;

	public FilteredLeftRead(ConcurrentCacheStore<TKey, TValue> store, Predicate<TValue> filter) {
		_store = store;
		_filter = filter;
	}

	public static bool Binds => true;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool TryRead(TKey key, [MaybeNullWhen(false)] out TValue value) => _store.TryGetValue(key, out value) && _filter(value);
}

/// <summary>
///   No read: the inner phase of a <c>Count()</c>, which only narrows the candidates and never hands a row
///   out. With it the processor builds the plain accessors for every resolver and this is never called.
/// </summary>
internal readonly struct NoLeftRead<TKey, TValue> : ILeftRead<TKey, TValue> {
	public static bool Binds => false;

	public bool TryRead(TKey key, [MaybeNullWhen(false)] out TValue value) {
		value = default;
		return false;
	}
}
