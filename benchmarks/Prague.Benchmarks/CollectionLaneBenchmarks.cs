namespace Prague.Benchmarks;

using System.Collections;
using System.Collections.Frozen;
using System.Collections.Immutable;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Prague.Core;

/// <summary>
///   A multi-value lane fed from a collection against the same lane fed from an array, on the raw
///   <see cref="InMemoryDataCache{TKey,TValue}" /> (no codegen: the generated <c>With…</c> collection
///   overload only checks for null / empty and forwards to this <c>UseIndex</c>). The array row is the
///   baseline: it binds the span overload, the path every multi-value lane took before
///   <c>UseIndex(index, IReadOnlyCollection&lt;T&gt;)</c> existed. Every body executes pooled and disposes
///   the result, so the per-op figure is one query.
///
///   Rows, per category:
///   <list type="bullet">
///     <item><c>Array</c> (baseline) and <c>List</c>: the overloads that were already there.</item>
///     <item><c>HashSet</c>, <c>FrozenSet</c>, <c>ImmutableArray</c>: copied through <c>ICollection&lt;T&gt;.CopyTo</c> into a pooled buffer.</item>
///     <item><c>ArrayAsCollection</c>: an array behind the interface, read in place.</item>
///     <item><c>Walked</c>: a collection that is <c>IReadOnlyCollection&lt;T&gt;</c> and nothing else, so it is enumerated through the interface.</item>
///     <item><c>HashSet_ToArray</c>: what a caller had to write before the overload existed.</item>
///   </list>
///
///   Expected: the copied and in-place rows within noise of the baseline with equal allocations — the
///   copy is one pass over <c>Values</c> elements next to <c>Values</c> index probes; <c>Walked</c> pays one
///   boxed enumerator per call; <c>HashSet_ToArray</c> pays an array of <c>Values</c> elements per call.
///
///   100k rows. <c>UniqueIn</c> probes a unique index (one row per value); <c>ListIn</c> a list index with
///   buckets of 4 (four rows per value). Values are distinct and scattered across the cache.
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class CollectionLaneBenchmarks {
	private const int N = 100_000;
	private const int BucketSize = 4;

	// Co-prime with N and with N / BucketSize, so the picked values never repeat within a set.
	private const int Stride = 7919;

	[Params(4, 64, 1024)] public int Values { get; set; }

	private InMemoryDataCache<int, PqbItem> _items = null!;
	private CacheUniqueIndex<int, PqbItem, int> _byCode = null!;
	private CacheKeyValueListIndex<int, PqbItem, int> _byLane = null!;

	// Arguments are fields, not constants, so nothing about them is folded into the query.
	private Shapes _codes = null!;
	private Shapes _lanes = null!;

	/// <summary>One set of values in every shape a caller can hold it in.</summary>
	private sealed class Shapes(int[] values) {
		public readonly int[] Array = values;
		public readonly List<int> List = [.. values];
		public readonly HashSet<int> HashSet = [.. values];
		public readonly FrozenSet<int> FrozenSet = values.ToFrozenSet();

		// Boxed once here: passing the struct itself would box it at every call, a cost of the call site
		// rather than of the overload.
		public readonly IReadOnlyCollection<int> ImmutableArray = values.ToImmutableArray();
		public readonly IReadOnlyCollection<int> ArrayAsCollection = values;
		public readonly IReadOnlyCollection<int> Walked = new WalkedOnly(values);
	}

	private sealed class WalkedOnly(int[] items) : IReadOnlyCollection<int> {
		public int Count => items.Length;
		public IEnumerator<int> GetEnumerator() => ((IEnumerable<int>)items).GetEnumerator();
		IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
	}

	[GlobalSetup]
	public void Setup() {
		_items = new InMemoryDataCache<int, PqbItem>();
		_byCode = _items.AddKeyValueIndex<int>(static (_, v) => v.Code);
		_byLane = _items.CacheKeyValueListIndex<int>(static (_, v) => v.Lane);
		for (var i = 0; i < N; i++)
			_items.AddOrUpdate(i, new PqbItem { Id = i, Code = 1000 + i, Lane = i / BucketSize });

		var codes = new int[Values];
		var lanes = new int[Values];
		for (var i = 0; i < Values; i++) {
			codes[i] = 1000 + (int)((long)i * Stride % N);
			lanes[i] = (int)((long)i * Stride % (N / BucketSize));
		}

		_codes = new Shapes(codes);
		_lanes = new Shapes(lanes);

		// A lane that matched nothing would still produce a row, and a fast one: fail the setup instead.
		ExpectRows(Values, UniqueIn_Array(), UniqueIn_List(), UniqueIn_HashSet(), UniqueIn_FrozenSet(), UniqueIn_ImmutableArray(),
			UniqueIn_ArrayAsCollection(), UniqueIn_Walked(), UniqueIn_HashSet_ToArray());
		ExpectRows(Values * BucketSize, ListIn_Array(), ListIn_List(), ListIn_HashSet(), ListIn_FrozenSet(), ListIn_ImmutableArray(),
			ListIn_ArrayAsCollection(), ListIn_Walked(), ListIn_HashSet_ToArray());
	}

	private static void ExpectRows(int expected, params ReadOnlySpan<int> actual) {
		foreach (var rows in actual)
			if (rows != expected)
				throw new InvalidOperationException($"a lane returned {rows} rows, expected {expected}");
	}

	// ── unique index: one row per value ───────────────────────────────────────────

	[BenchmarkCategory("UniqueIn"), Benchmark(Baseline = true)]
	public int UniqueIn_Array() {
		using var r = _items.Query().UseIndex(_byCode, _codes.Array).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("UniqueIn"), Benchmark]
	public int UniqueIn_List() {
		using var r = _items.Query().UseIndex(_byCode, _codes.List).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("UniqueIn"), Benchmark]
	public int UniqueIn_HashSet() {
		using var r = _items.Query().UseIndex(_byCode, _codes.HashSet).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("UniqueIn"), Benchmark]
	public int UniqueIn_FrozenSet() {
		using var r = _items.Query().UseIndex(_byCode, _codes.FrozenSet).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("UniqueIn"), Benchmark]
	public int UniqueIn_ImmutableArray() {
		using var r = _items.Query().UseIndex(_byCode, _codes.ImmutableArray).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("UniqueIn"), Benchmark]
	public int UniqueIn_ArrayAsCollection() {
		using var r = _items.Query().UseIndex(_byCode, _codes.ArrayAsCollection).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("UniqueIn"), Benchmark]
	public int UniqueIn_Walked() {
		using var r = _items.Query().UseIndex(_byCode, _codes.Walked).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("UniqueIn"), Benchmark]
	public int UniqueIn_HashSet_ToArray() {
		using var r = _items.Query().UseIndex(_byCode, _codes.HashSet.ToArray()).ExecutePooled();
		return r.Count;
	}

	// ── list index: four rows per value ───────────────────────────────────────────

	[BenchmarkCategory("ListIn"), Benchmark(Baseline = true)]
	public int ListIn_Array() {
		using var r = _items.Query().UseIndex(_byLane, _lanes.Array).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("ListIn"), Benchmark]
	public int ListIn_List() {
		using var r = _items.Query().UseIndex(_byLane, _lanes.List).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("ListIn"), Benchmark]
	public int ListIn_HashSet() {
		using var r = _items.Query().UseIndex(_byLane, _lanes.HashSet).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("ListIn"), Benchmark]
	public int ListIn_FrozenSet() {
		using var r = _items.Query().UseIndex(_byLane, _lanes.FrozenSet).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("ListIn"), Benchmark]
	public int ListIn_ImmutableArray() {
		using var r = _items.Query().UseIndex(_byLane, _lanes.ImmutableArray).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("ListIn"), Benchmark]
	public int ListIn_ArrayAsCollection() {
		using var r = _items.Query().UseIndex(_byLane, _lanes.ArrayAsCollection).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("ListIn"), Benchmark]
	public int ListIn_Walked() {
		using var r = _items.Query().UseIndex(_byLane, _lanes.Walked).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("ListIn"), Benchmark]
	public int ListIn_HashSet_ToArray() {
		using var r = _items.Query().UseIndex(_byLane, _lanes.HashSet.ToArray()).ExecutePooled();
		return r.Count;
	}
}
