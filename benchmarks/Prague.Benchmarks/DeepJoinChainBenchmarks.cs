namespace Prague.Benchmarks;

using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Prague.Core;

/// <summary>
///   Join chains past five joins, the baseline for the copy work in the join path
///   (docs/superpowers/specs/2026-12-20-unbounded-named-join-results-design.md, "Copies in the join path"). Every
///   other join benchmark stops at three joins, where a row is small; here a row is 9 or 16 slots wide and every row
///   move scales with it.
///   <list type="bullet">
///     <item><c>Deep8</c> / <c>Deep15</c>: orders (list narrowing of 1k) joined to their customer, lines and line count,
///       repeated (one, many, count, …), eager (baseline) against frozen, pooled.</item>
///     <item><c>Deep8_Inner</c>: the same 8 joins, every one inner, eager against frozen (the frozen pipeline prunes
///       each inner slot's misses with a filter pass). Only the first customer join and the first line
///       join drop rows (a quarter each); the six after them run the retain pass and keep every row, so this measures
///       the per-join pass, not progressive compaction.</item>
///     <item><c>Deep8_Sorted</c>: the orders sorted by score first, then one and many joins alternating (only the
///       outer, unfiltered joins follow a sort).</item>
///   </list>
///   Data as <see cref="FrozenFkJoinBenchmarks" />: a quarter of the orders have no customer and a quarter no lines.
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class DeepJoinChainBenchmarks {
	private const int N = 100_000;
	private const int Buckets = 100;

	private DataCacheRegistry _registry = null!;
	private FfkOrderCache _orders = null!;

	private FrozenQuery<int, JoinResult<FfkOrder,
		FfkCustomer?, QueryResults<FfkLine>, JoinCount<FfkLine>,
		FfkCustomer?, QueryResults<FfkLine>, JoinCount<FfkLine>,
		FfkCustomer?, QueryResults<FfkLine>>> _deep8Frozen = null!;

	private FrozenQuery<int, JoinResult<FfkOrder,
		FfkCustomer?, QueryResults<FfkLine>, JoinCount<FfkLine>,
		FfkCustomer?, QueryResults<FfkLine>, JoinCount<FfkLine>,
		FfkCustomer?, QueryResults<FfkLine>, JoinCount<FfkLine>,
		FfkCustomer?, QueryResults<FfkLine>, JoinCount<FfkLine>,
		FfkCustomer?, QueryResults<FfkLine>, JoinCount<FfkLine>>> _deep15Frozen = null!;

	private FrozenQuery<int, JoinResult<FfkOrder,
		FfkCustomer?, QueryResults<FfkLine>, JoinCount<FfkLine>,
		FfkCustomer?, QueryResults<FfkLine>, JoinCount<FfkLine>,
		FfkCustomer?, QueryResults<FfkLine>>> _deep8InnerFrozen = null!;

	// Fields, not constants, so no side gets the argument folded into the query.
	private int _group = 13;

	[GlobalSetup]
	public void Setup() {
		_registry = new DataCacheRegistryBuilder()
			.Register<FfkCustomerCache>()
			.Register<FfkOrderCache>()
			.Register<FfkProfileCache>()
			.Register<FfkLineCache>()
			.Register<FfkTagCache>()
			.Register<FfkDocCache>()
			.Build();
		var customers = _registry.GetCache<FfkCustomerCache>();
		_orders = _registry.GetCache<FfkOrderCache>();
		var lines = _registry.GetCache<FfkLineCache>();

		var rng = new Random(1234);
		for (var i = 0; i < N; i++) {
			var slot = i / Buckets % 4;
			customers.AddOrUpdate(new FfkCustomer { Id = i, Segment = i % Buckets, Region = "EU", Score = rng.Next(int.MaxValue) });
			_orders.AddOrUpdate(new FfkOrder { Id = i, Group = i % Buckets, CustomerId = slot == 3 ? i + N * 10 : i, Score = rng.Next(int.MaxValue) });
			if (slot == 0)
				continue;
			lines.AddOrUpdate(new FfkLine { Id = 2 * i, OrderId = i, Qty = i % 7 });
			lines.AddOrUpdate(new FfkLine { Id = 2 * i + 1, OrderId = i, Qty = i % 11 });
		}

		_deep8Frozen = _orders.Prepare<int>().WithGroup(static g => g)
			.JoinWithFfkCustomer().JoinWithFfkLine().CountJoinWithFfkLine()
			.JoinWithFfkCustomer().JoinWithFfkLine().CountJoinWithFfkLine()
			.JoinWithFfkCustomer().JoinWithFfkLine()
			.BuildFrozen();
		_deep8InnerFrozen = _orders.Prepare<int>().WithGroup(static g => g)
			.InnerJoinWithFfkCustomer().InnerJoinWithFfkLine().InnerCountJoinWithFfkLine()
			.InnerJoinWithFfkCustomer().InnerJoinWithFfkLine().InnerCountJoinWithFfkLine()
			.InnerJoinWithFfkCustomer().InnerJoinWithFfkLine()
			.BuildFrozen();
		_deep15Frozen = _orders.Prepare<int>().WithGroup(static g => g)
			.JoinWithFfkCustomer().JoinWithFfkLine().CountJoinWithFfkLine()
			.JoinWithFfkCustomer().JoinWithFfkLine().CountJoinWithFfkLine()
			.JoinWithFfkCustomer().JoinWithFfkLine().CountJoinWithFfkLine()
			.JoinWithFfkCustomer().JoinWithFfkLine().CountJoinWithFfkLine()
			.JoinWithFfkCustomer().JoinWithFfkLine().CountJoinWithFfkLine()
			.BuildFrozen();
	}

	// ── Deep8 ────────────────────────────────────────────────────────────────────────────────────

	[BenchmarkCategory("Deep8"), Benchmark(Baseline = true)]
	public int Deep8_Eager() {
		using var rows = _orders.Query().WithGroup(_group)
			.JoinWithFfkCustomer().JoinWithFfkLine().CountJoinWithFfkLine()
			.JoinWithFfkCustomer().JoinWithFfkLine().CountJoinWithFfkLine()
			.JoinWithFfkCustomer().JoinWithFfkLine()
			.ExecutePooled();
		return rows.Count;
	}

	[BenchmarkCategory("Deep8"), Benchmark]
	public int Deep8_Frozen() {
		using var rows = _deep8Frozen.ExecutePooled(_group);
		return rows.Count;
	}

	// ── Deep15 ───────────────────────────────────────────────────────────────────────────────────

	[BenchmarkCategory("Deep15"), Benchmark(Baseline = true)]
	public int Deep15_Eager() {
		using var rows = _orders.Query().WithGroup(_group)
			.JoinWithFfkCustomer().JoinWithFfkLine().CountJoinWithFfkLine()
			.JoinWithFfkCustomer().JoinWithFfkLine().CountJoinWithFfkLine()
			.JoinWithFfkCustomer().JoinWithFfkLine().CountJoinWithFfkLine()
			.JoinWithFfkCustomer().JoinWithFfkLine().CountJoinWithFfkLine()
			.JoinWithFfkCustomer().JoinWithFfkLine().CountJoinWithFfkLine()
			.ExecutePooled();
		return rows.Count;
	}

	[BenchmarkCategory("Deep15"), Benchmark]
	public int Deep15_Frozen() {
		using var rows = _deep15Frozen.ExecutePooled(_group);
		return rows.Count;
	}

	// ── Deep8_Inner: every join inner; the first customer and line joins drop rows ─────────────

	[BenchmarkCategory("Deep8_Inner"), Benchmark(Baseline = true)]
	public int Deep8_Inner_Eager() {
		using var rows = _orders.Query().WithGroup(_group)
			.InnerJoinWithFfkCustomer().InnerJoinWithFfkLine().InnerCountJoinWithFfkLine()
			.InnerJoinWithFfkCustomer().InnerJoinWithFfkLine().InnerCountJoinWithFfkLine()
			.InnerJoinWithFfkCustomer().InnerJoinWithFfkLine()
			.ExecutePooled();
		return rows.Count;
	}

	[BenchmarkCategory("Deep8_Inner"), Benchmark]
	public int Deep8_Inner_Frozen() {
		using var rows = _deep8InnerFrozen.ExecutePooled(_group);
		return rows.Count;
	}

	// ── Deep8_Sorted: sort, then joins that carry the order ─────────────────────────────────────

	[BenchmarkCategory("Deep8_Sorted"), Benchmark(Baseline = true)]
	public int Deep8_Sorted_Eager() {
		using var rows = _orders.Query().WithGroup(_group).Sort(new FfkOrderByScoreTies())
			.JoinWithFfkCustomer().JoinWithFfkLine().JoinWithFfkCustomer().JoinWithFfkLine()
			.JoinWithFfkCustomer().JoinWithFfkLine().JoinWithFfkCustomer().JoinWithFfkLine()
			.ExecutePooled();
		return rows.Count;
	}
}
