namespace Prague.Core;

using System.ComponentModel;

/// <summary>
///   The derived indexes of a cache with <c>[DataCache(DeriveIndexes = true)]</c>. Every member is cold: indexes are
///   added while the cache is constructed, and a prepared query looks its index up once, when it is built.
/// </summary>
public sealed partial class InMemoryDataCache<TKey, TValue> {
	private Dictionary<(string Member, DerivedIndexUse Use), object>? _derivedIndexes;
	private List<(string Member, object Window, ICountableCacheIndex Index)>? _derivedWindows;
	private List<(string Member, object Value, CacheKeySetIndex<TKey, TValue> Index)>? _derivedNotEqual;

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
	///   Adds a range index over <paramref name="member" /> that holds only the rows inside the constant window, unless
	///   the cache already has one for that window. <paramref name="hasValue" /> is null for a non-nullable member.
	/// </summary>
	[EditorBrowsable(EditorBrowsableState.Never)]
	public void TryAddDerivedWindow<TIndexKey>(string member, RangeValueType lowerType, TIndexKey lower, RangeValueType upperType,
		TIndexKey upper, Func<TKey, TValue, TIndexKey> indexer, Func<TKey, TValue, bool>? hasValue)
		where TIndexKey : IComparable<TIndexKey> {
		var window = new RangeWindow<TIndexKey>(lowerType, lower, upperType, upper);
		var windows = _derivedWindows ??= new();
		foreach (var entry in windows)
			if (entry.Member == member && entry.Window.Equals(window))
				return;
		Func<TKey, TValue, bool> inWindow = hasValue is null
			? (key, value) => window.Contains(indexer(key, value))
			: (key, value) => hasValue(key, value) && window.Contains(indexer(key, value));
		windows.Add((member, window, OptionalRangeIndex(indexer, inWindow)));
	}

	/// <summary>
	///   The index a range with fixed bounds over <paramref name="member" /> runs on, decided when the query is built: the
	///   window index for exactly those bounds if one was derived, else the member's range index (which throws if
	///   missing).
	/// </summary>
	[EditorBrowsable(EditorBrowsableState.Never)]
	public CacheRangeIndex<TKey, TValue, TIndexKey>? FindDerivedWindow<TIndexKey, TQueryBuilder>(string member,
		Func<RangeQueryBuilder<TIndexKey>, TQueryBuilder> rangeBuilder)
		where TIndexKey : IComparable<TIndexKey>
		where TQueryBuilder : struct, IRangeQueryBuilder<TIndexKey> {
		if (_derivedWindows is null)
			return null;
		rangeBuilder(new()).Deconstruct(out var g, out var l);
		var window = new RangeWindow<TIndexKey>(g.Type, g.Value, l.Type, l.Value);
		foreach (var entry in _derivedWindows)
			if (entry.Member == member && entry.Window.Equals(window))
				return (CacheRangeIndex<TKey, TValue, TIndexKey>)entry.Index;
		return null;
	}

	/// <summary>
	///   Adds the key set of the rows whose <paramref name="member" /> is not <paramref name="value" /> (null rows
	///   included), unless the cache already has it. <paramref name="hasValue" /> is null for a non-nullable member.
	/// </summary>
	[EditorBrowsable(EditorBrowsableState.Never)]
	public void TryAddDerivedNotEqual<TIndexKey>(string member, TIndexKey value, Func<TKey, TValue, TIndexKey> indexer,
		Func<TKey, TValue, bool>? hasValue) {
		var sets = _derivedNotEqual ??= new();
		foreach (var entry in sets)
			if (entry.Member == member && entry.Value is TIndexKey known && EqualityComparer<TIndexKey>.Default.Equals(known, value))
				return;
		Func<TKey, TValue, bool> differs = hasValue is null
			? (key, row) => !EqualityComparer<TIndexKey>.Default.Equals(indexer(key, row), value)
			: (key, row) => !hasValue(key, row) || !EqualityComparer<TIndexKey>.Default.Equals(indexer(key, row), value);
		sets.Add((member, value!, AddKeySetIndex(differs)));
	}

	/// <summary>The key set for <c>WithoutX(value)</c>; throws when no query compiled into the executable used that constant.</summary>
	[EditorBrowsable(EditorBrowsableState.Never)]
	public CacheKeySetIndex<TKey, TValue> GetDerivedNotEqual<TIndexKey>(string member, TIndexKey value, string cacheName) {
		if (_derivedNotEqual is not null)
			foreach (var entry in _derivedNotEqual)
				if (entry.Member == member && entry.Value is TIndexKey known && EqualityComparer<TIndexKey>.Default.Equals(known, value))
					return entry.Index;
		throw new InvalidOperationException($"{cacheName} has no index for Without{member}({value}). Its indexes are generated in the "
			+ $"executable from the Without{member} calls it sees at compile time, each with a constant argument: pass a constant, "
			+ "from a project the executable references.");
	}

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
	///   (<c>StatusIndex</c>, <c>StartsRangeIndex</c>), a window as a value index would be (<c>StockGreaterThan0Index</c>).
	///   Key sets are left out, as explicit ones are.
	/// </summary>
	[EditorBrowsable(EditorBrowsableState.Never)]
	public void AddDerivedIndexStatistics(DataCacheStatistics statistics) {
		foreach (var ((member, use), index) in _derivedIndexes ?? new()) {
			if (index is not ICountableCacheIndex countable || index is CacheKeySetIndex<TKey, TValue>)
				continue;
			if (use is DerivedIndexUse.Range)
				statistics.AddIndex(member + "RangeIndex", DataCacheIndexType.Range, countable);
			else
				statistics.AddIndex(member + "Index", index is IUniqueCacheIndex ? DataCacheIndexType.Unique : DataCacheIndexType.Many, countable);
		}
		if (_derivedWindows is not null)
			foreach (var (member, window, index) in _derivedWindows)
				statistics.AddIndex(member + window + "Index", DataCacheIndexType.Range, index);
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

/// <summary>The constant bounds of a derived window; an open bound's value is ignored.</summary>
internal readonly struct RangeWindow<TIndexKey> : IEquatable<RangeWindow<TIndexKey>> where TIndexKey : IComparable<TIndexKey> {
	private readonly RangeValueType _lowerType;
	private readonly TIndexKey _lower;
	private readonly RangeValueType _upperType;
	private readonly TIndexKey _upper;

	internal RangeWindow(RangeValueType lowerType, TIndexKey lower, RangeValueType upperType, TIndexKey upper) {
		_lowerType = lowerType;
		_lower = lowerType == RangeValueType.None ? default! : lower;
		_upperType = upperType;
		_upper = upperType == RangeValueType.None ? default! : upper;
	}

	internal bool Contains(TIndexKey value) {
		if (_lowerType != RangeValueType.None) {
			var c = value.CompareTo(_lower);
			if (c < 0 || (c == 0 && _lowerType == RangeValueType.Than))
				return false;
		}
		if (_upperType != RangeValueType.None) {
			var c = value.CompareTo(_upper);
			if (c > 0 || (c == 0 && _upperType == RangeValueType.Than))
				return false;
		}
		return true;
	}

	public bool Equals(RangeWindow<TIndexKey> other)
		=> _lowerType == other._lowerType && _upperType == other._upperType
			&& EqualityComparer<TIndexKey>.Default.Equals(_lower, other._lower)
			&& EqualityComparer<TIndexKey>.Default.Equals(_upper, other._upper);

	public override bool Equals(object? obj) => obj is RangeWindow<TIndexKey> other && Equals(other);

	public override int GetHashCode() => HashCode.Combine(_lowerType, _lower, _upperType, _upper);

	/// <summary>The name a value index would get: <c>GreaterThan0</c>, <c>GreaterThanOrEqual10LessThan20</c>.</summary>
	public override string ToString() => Bound(_lowerType, "GreaterThan", _lower) + Bound(_upperType, "LessThan", _upper);

	private static string Bound(RangeValueType type, string name, TIndexKey value)
		=> type switch {
			RangeValueType.Than => name + value,
			RangeValueType.ThanOrEqual => name + "OrEqual" + value,
			_ => ""
		};
}
