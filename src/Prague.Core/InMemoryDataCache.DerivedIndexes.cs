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

	private static InvalidOperationException MissingDerivedIndex(string member, DerivedIndexUse use, string cacheName)
		=> new($"{cacheName} has no {use} index on {member}. Its indexes are generated in the executable from the "
			+ "prepared queries it sees: write the query as one Prepare()...BuildFrozen() expression, in a project the "
			+ "executable references, or declare the index with [DataCacheIndex].");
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
