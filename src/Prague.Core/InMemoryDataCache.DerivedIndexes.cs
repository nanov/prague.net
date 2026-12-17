namespace Prague.Core;

using System.ComponentModel;

/// <summary>
///   The derived indexes of a cache with <c>[DataCache(DeriveIndexes = true)]</c>. Every member is cold: indexes are
///   added while the cache is constructed, and a prepared query looks its index up once, when it is built.
/// </summary>
public sealed partial class InMemoryDataCache<TKey, TValue> {
	private Dictionary<(string Member, DerivedIndexUse Use), object>? _derivedIndexes;

	/// <summary>
	///   Adds the index <paramref name="create" /> makes for <paramref name="member" />, unless the cache already has
	///   one for that member and use: two executables in one process may both register a set for the same cache.
	/// </summary>
	[EditorBrowsable(EditorBrowsableState.Never)]
	public void TryAddDerivedIndex<TIndex>(string member, DerivedIndexUse use, Func<InMemoryDataCache<TKey, TValue>, TIndex> create)
		where TIndex : class {
		var indexes = _derivedIndexes ??= new();
		if (!indexes.ContainsKey((member, use)))
			indexes[(member, use)] = create(this);
	}

	[EditorBrowsable(EditorBrowsableState.Never)]
	public bool HasDerivedIndex(string member, DerivedIndexUse use)
		=> _derivedIndexes?.ContainsKey((member, use)) == true;

	/// <summary>
	///   The derived index for <paramref name="member" />. Throws when the executable that hosts the cache was
	///   compiled without seeing a query that uses it, e.g. one in an assembly it does not reference.
	/// </summary>
	[EditorBrowsable(EditorBrowsableState.Never)]
	public TIndex GetDerivedIndex<TIndex>(string member, DerivedIndexUse use, string cacheName)
		where TIndex : class
		=> _derivedIndexes is not null && _derivedIndexes.TryGetValue((member, use), out var index)
			? (TIndex)index
			: throw MissingDerivedIndex(member, use, cacheName);

	/// <summary>
	///   A many index over a nullable member: rows whose member is null are not in it. Its probes go through the
	///   bucket, never the selector, so a null row cannot read as the selector's fallback value.
	/// </summary>
	[EditorBrowsable(EditorBrowsableState.Never)]
	public CacheKeyValueListIndex<TKey, TValue, TIndexKey> OptionalKeyValueListIndex<TIndexKey>(
		Func<TKey, TValue, TIndexKey> indexer, Func<TKey, TValue, bool> hasValue)
		where TIndexKey : notnull {
		var index = new CacheKeyValueListIndex<TKey, TValue, TIndexKey>(indexer) { IsOptional = true };
		AddMaintained(new OptionalMemberIndex<TKey, TValue>(index, hasValue));
		return index;
	}

	/// <summary>A unique index over a nullable member: rows whose member is null are not in it.</summary>
	[EditorBrowsable(EditorBrowsableState.Never)]
	public CacheUniqueIndex<TKey, TValue, TIndexKey> OptionalKeyValueIndex<TIndexKey>(
		Func<TKey, TValue, TIndexKey> indexer, Func<TKey, TValue, bool> hasValue)
		where TIndexKey : IEquatable<TIndexKey> {
		var index = new CacheUniqueIndex<TKey, TValue, TIndexKey>(indexer);
		AddMaintained(new OptionalMemberIndex<TKey, TValue>(index, hasValue));
		return index;
	}

	/// <summary>
	///   A range index over a nullable member: rows whose member is null are not in it, and a frozen plan's
	///   value-side probe checks <paramref name="hasValue" /> before it compares (decided when the plan is built).
	/// </summary>
	[EditorBrowsable(EditorBrowsableState.Never)]
	public CacheRangeIndex<TKey, TValue, TIndexKey> OptionalRangeIndex<TIndexKey>(
		Func<TKey, TValue, TIndexKey> indexer, Func<TKey, TValue, bool> hasValue)
		where TIndexKey : IComparable<TIndexKey> {
		var index = new CacheRangeIndex<TKey, TValue, TIndexKey>(indexer) { HasKey = hasValue };
		AddMaintained(new OptionalMemberIndex<TKey, TValue>(index, hasValue));
		return index;
	}

	/// <summary>
	///   Lists the derived indexes in <paramref name="statistics" />, named as the explicit index would be
	///   (<c>StatusIndex</c>, <c>StartsRangeIndex</c>). Key sets are left out, as explicit ones are.
	/// </summary>
	[EditorBrowsable(EditorBrowsableState.Never)]
	public void AddDerivedIndexStatistics(DataCacheStatistics statistics) {
		if (_derivedIndexes is null)
			return;
		foreach (var ((member, use), index) in _derivedIndexes) {
			if (index is not ICountableCacheIndex countable || index is CacheKeySetIndex<TKey, TValue>)
				continue;
			if (use == DerivedIndexUse.Range)
				statistics.AddIndex(member + "RangeIndex", DataCacheIndexType.Range, countable);
			else
				statistics.AddIndex(member + "Index", index is IUniqueCacheIndex ? DataCacheIndexType.Unique : DataCacheIndexType.Many, countable);
		}
	}

	private void AddMaintained(ICacheIndex<TKey, TValue> index) {
		var len = _indeces.Length;
		Array.Resize(ref _indeces, len + 1);
		_indeces[len] = index;
	}

	private static InvalidOperationException MissingDerivedIndex(string member, DerivedIndexUse use, string cacheName)
		=> new($"{cacheName} has no {use} index on {member}. Its indexes are generated in the executable from the "
			+ $"With{member} calls it sees at compile time: call it from a project the executable references, or declare "
			+ "the index with [DataCacheIndex].");
}

/// <summary>
///   The derived index sets registered for <typeparamref name="TCache" />. The executable's generated code registers
///   them from a module initializer, before any cache is constructed; the cache's constructor applies them.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class DerivedIndexes<TCache> where TCache : class {
	private static readonly Lock _gate = new();
	private static Action<TCache>[] _sets = [];

	public static void Register(Action<TCache> addIndexes) {
		lock (_gate) {
			var sets = _sets;
			Array.Resize(ref sets, sets.Length + 1);
			sets[^1] = addIndexes;
			Volatile.Write(ref _sets, sets);
		}
	}

	public static void Apply(TCache cache) {
		foreach (var addIndexes in Volatile.Read(ref _sets))
			addIndexes(cache);
	}
}

/// <summary>
///   Maintains an index over a nullable member: a row whose member is null is never handed to the inner index,
///   whose selector therefore only reads present values. An update moves a row in, out, or within the index.
/// </summary>
internal sealed class OptionalMemberIndex<TKey, TValue> : ICacheIndex<TKey, TValue> {
	private readonly ICacheIndex<TKey, TValue> _inner;
	private readonly Func<TKey, TValue, bool> _hasValue;

	internal OptionalMemberIndex(ICacheIndex<TKey, TValue> inner, Func<TKey, TValue, bool> hasValue) {
		_inner = inner;
		_hasValue = hasValue;
	}

	void ICacheIndex<TKey, TValue>.Add(TKey key, int keyHash, TValue value, long timestampMs) {
		if (_hasValue(key, value))
			_inner.Add(key, keyHash, value, timestampMs);
	}

	void ICacheIndex<TKey, TValue>.Remove(TKey key, int keyHash, TValue value, long timestampMs) {
		if (_hasValue(key, value))
			_inner.Remove(key, keyHash, value, timestampMs);
	}

	void ICacheIndex<TKey, TValue>.Update(TKey key, int keyHash, TValue originalValue, TValue newValue, long timestampMs) {
		var had = _hasValue(key, originalValue);
		var has = _hasValue(key, newValue);
		if (had && has)
			_inner.Update(key, keyHash, originalValue, newValue, timestampMs);
		else if (has)
			_inner.Add(key, keyHash, newValue, timestampMs);
		else if (had)
			_inner.Remove(key, keyHash, originalValue, timestampMs);
	}
}
