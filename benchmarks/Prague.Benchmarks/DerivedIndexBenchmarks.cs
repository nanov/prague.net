namespace Prague.Benchmarks;

using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Prague.Core;

[DataCache]
public partial class DibExplicit {
	[DataCacheKey] public int Id { get; set; }

	[DataCacheIndex(DataCacheIndexType.Unique)]
	public int Code { get; set; }

	[DataCacheIndex(DataCacheIndexType.Many)]
	public int Group { get; set; }

	[DataCacheIndex(DataCacheIndexType.Range)]
	public long Starts { get; set; }

	[DataCacheHasValueIndex]
	public long? ClosedAt { get; set; }

	[DataCacheValueIndex(CompareOp.GreaterThan, 0)]
	public int Stock { get; set; }

	[DataCacheNoValueIndex(CompareOp.Equal, "Club")]
	public string Venue { get; set; } = "";

	[DataCacheIndex(DataCacheIndexType.Many)]
	public List<int> Tags { get; set; } = new();
}

[DataCache(DeriveIndexes = true)]
public partial class DibDerived {
	[DataCacheKey] public int Id { get; set; }

	[DataCacheUnique]
	public int Code { get; set; }

	public int Group { get; set; }

	public long Starts { get; set; }

	public long? ClosedAt { get; set; }

	public int Stock { get; set; }

	public string Venue { get; set; } = "";

	public List<int> Tags { get; set; } = new();
}

/// <summary>
///   Explicit attribute indexes (baseline) vs indexes derived from the queries, on the same model and data. Each
///   category pairs the explicit query with its derived twin. Frozen bodies run pooled and dispose the result.
///   Both sides build the same indexes; the derived eager window and <c>WithoutX(constant)</c> look their key set up
///   per call. A few-ns gap on <c>Unique</c> is per-type (a second explicit cache measured as slow as the derived one).
///
///   100k rows: Group = Id % 100, Starts = Id * 10, ClosedAt on a quarter, Stock &gt; 0 on 40%, Venue "Club" on a
///   quarter, two tags per row (50 + 7 distinct). <c>Write</c> updates 1k rows per op, every indexed member but
///   the unique <c>Code</c> changing.
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class DerivedIndexBenchmarks {
	private const int N = 100_000;
	private const int WriteBatch = 1_000;
	private static readonly string[] Venues = ["Club", "Hall", "Arena", "Park"];

	private DibExplicitCache _explicit = null!;
	private DibDerivedCache _derived = null!;

	private FrozenQuery<int, DibExplicit> _uniqueExplicit = null!;
	private FrozenQuery<int, DibDerived> _uniqueDerived = null!;
	private FrozenQuery<int, DibExplicit> _manyExplicit = null!;
	private FrozenQuery<int, DibDerived> _manyDerived = null!;
	private FrozenQuery<(long lo, long hi), DibExplicit> _rangeExplicit = null!;
	private FrozenQuery<(long lo, long hi), DibDerived> _rangeDerived = null!;
	private FrozenQuery<NoArgs, DibExplicit> _hasValueExplicit = null!;
	private FrozenQuery<NoArgs, DibDerived> _hasValueDerived = null!;
	private FrozenQuery<int, DibExplicit> _valueExplicit = null!;
	private FrozenQuery<int, DibDerived> _valueDerived = null!;
	private FrozenQuery<int, DibExplicit> _notEqualExplicit = null!;
	private FrozenQuery<int, DibDerived> _notEqualDerived = null!;
	private FrozenQuery<int, DibExplicit> _tagExplicit = null!;
	private FrozenQuery<int, DibDerived> _tagDerived = null!;

	private int _code = 42_042;
	private int _group = 13;
	private (long lo, long hi) _range = (500_000, 510_000);
	private int _tag = 21;
	private int _generation;

	[GlobalSetup]
	public void Setup() {
		_explicit = new DibExplicitCache();
		_derived = new DibDerivedCache();
		for (var i = 0; i < N; i++) {
			_explicit.AddOrUpdate(Explicit(i, 0));
			_derived.AddOrUpdate(Derived(i, 0));
		}

		_uniqueExplicit = _explicit.Prepare<int>().WithCode(static c => c).BuildFrozen();
		_uniqueDerived = _derived.Prepare<int>().WithCode(static c => c).BuildFrozen();
		_manyExplicit = _explicit.Prepare<int>().WithGroup(static g => g).BuildFrozen();
		_manyDerived = _derived.Prepare<int>().WithGroup(static g => g).BuildFrozen();
		_rangeExplicit = _explicit.Prepare<(long lo, long hi)>().WithStarts(static (rb, a) => rb.Gte(a.lo).Lt(a.hi)).BuildFrozen();
		_rangeDerived = _derived.Prepare<(long lo, long hi)>().WithStarts(static (rb, a) => rb.Gte(a.lo).Lt(a.hi)).BuildFrozen();
		_hasValueExplicit = _explicit.Prepare().WithClosedAt().BuildFrozen();
		_hasValueDerived = _derived.Prepare().WithClosedAt().BuildFrozen();
		// The value and not-equal shapes narrow by Group too, so the result stays ~1k rows and the step itself shows.
		_valueExplicit = _explicit.Prepare<int>().WithGroup(static g => g).WithStockGreaterThan0().BuildFrozen();
		_valueDerived = _derived.Prepare<int>().WithGroup(static g => g).WithStock(static rb => rb.Gt(0)).BuildFrozen();
		_notEqualExplicit = _explicit.Prepare<int>().WithGroup(static g => g).WithVenueNotEqualClub().BuildFrozen();
		_notEqualDerived = _derived.Prepare<int>().WithGroup(static g => g).WithoutVenue("Club").BuildFrozen();
		_tagExplicit = _explicit.Prepare<int>().WithTags(static t => t).BuildFrozen();
		_tagDerived = _derived.Prepare<int>().WithTags(static t => t).BuildFrozen();
	}

	private static DibExplicit Explicit(int i, int gen) => new() {
		Id = i,
		Code = i,
		Group = (i + gen) % 100,
		Starts = (i + gen) * 10L,
		ClosedAt = (i + gen) % 4 == 0 ? i : null,
		Stock = (i + gen) % 10 - 5,
		Venue = Venues[(i + gen) % 4],
		Tags = [(i + gen) % 50, (i + gen) % 7 + 100]
	};

	private static DibDerived Derived(int i, int gen) => new() {
		Id = i,
		Code = i,
		Group = (i + gen) % 100,
		Starts = (i + gen) * 10L,
		ClosedAt = (i + gen) % 4 == 0 ? i : null,
		Stock = (i + gen) % 10 - 5,
		Venue = Venues[(i + gen) % 4],
		Tags = [(i + gen) % 50, (i + gen) % 7 + 100]
	};

	// ── frozen ────────────────────────────────────────────────────────────────────

	[BenchmarkCategory("Unique"), Benchmark(Baseline = true)]
	public int Unique_Explicit() {
		using var r = _uniqueExplicit.ExecutePooled(_code);
		return r.Count;
	}

	[BenchmarkCategory("Unique"), Benchmark]
	public int Unique_Derived() {
		using var r = _uniqueDerived.ExecutePooled(_code);
		return r.Count;
	}

	[BenchmarkCategory("Many"), Benchmark(Baseline = true)]
	public int Many_Explicit() {
		using var r = _manyExplicit.ExecutePooled(_group);
		return r.Count;
	}

	[BenchmarkCategory("Many"), Benchmark]
	public int Many_Derived() {
		using var r = _manyDerived.ExecutePooled(_group);
		return r.Count;
	}

	[BenchmarkCategory("Range"), Benchmark(Baseline = true)]
	public int Range_Explicit() {
		using var r = _rangeExplicit.ExecutePooled(_range);
		return r.Count;
	}

	[BenchmarkCategory("Range"), Benchmark]
	public int Range_Derived() {
		using var r = _rangeDerived.ExecutePooled(_range);
		return r.Count;
	}

	[BenchmarkCategory("HasValue"), Benchmark(Baseline = true)]
	public int HasValue_Explicit() {
		using var r = _hasValueExplicit.ExecutePooled(default);
		return r.Count;
	}

	[BenchmarkCategory("HasValue"), Benchmark]
	public int HasValue_Derived() {
		using var r = _hasValueDerived.ExecutePooled(default);
		return r.Count;
	}

	[BenchmarkCategory("ValueIndex"), Benchmark(Baseline = true)]
	public int ValueIndex_Explicit() {
		using var r = _valueExplicit.ExecutePooled(_group);
		return r.Count;
	}

	[BenchmarkCategory("ValueIndex"), Benchmark]
	public int ValueIndex_Derived() {
		using var r = _valueDerived.ExecutePooled(_group);
		return r.Count;
	}

	[BenchmarkCategory("NotEqual"), Benchmark(Baseline = true)]
	public int NotEqual_Explicit() {
		using var r = _notEqualExplicit.ExecutePooled(_group);
		return r.Count;
	}

	[BenchmarkCategory("NotEqual"), Benchmark]
	public int NotEqual_Derived() {
		using var r = _notEqualDerived.ExecutePooled(_group);
		return r.Count;
	}

	[BenchmarkCategory("Collection"), Benchmark(Baseline = true)]
	public int Collection_Explicit() {
		using var r = _tagExplicit.ExecutePooled(_tag);
		return r.Count;
	}

	[BenchmarkCategory("Collection"), Benchmark]
	public int Collection_Derived() {
		using var r = _tagDerived.ExecutePooled(_tag);
		return r.Count;
	}

	// ── eager: the derived window and not-equal look their index up per call ──────

	[BenchmarkCategory("EagerMany"), Benchmark(Baseline = true)]
	public int EagerMany_Explicit() {
		using var r = _explicit.Query().WithGroup(_group).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("EagerMany"), Benchmark]
	public int EagerMany_Derived() {
		using var r = _derived.Query().WithGroup(_group).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("EagerValueIndex"), Benchmark(Baseline = true)]
	public int EagerValueIndex_Explicit() {
		using var r = _explicit.Query().WithGroup(_group).WithStockGreaterThan0().ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("EagerValueIndex"), Benchmark]
	public int EagerValueIndex_Derived() {
		using var r = _derived.Query().WithGroup(_group).WithStock(static rb => rb.Gt(0)).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("EagerNotEqual"), Benchmark(Baseline = true)]
	public int EagerNotEqual_Explicit() {
		using var r = _explicit.Query().WithGroup(_group).WithVenueNotEqualClub().ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("EagerNotEqual"), Benchmark]
	public int EagerNotEqual_Derived() {
		using var r = _derived.Query().WithGroup(_group).WithoutVenue("Club").ExecutePooled();
		return r.Count;
	}

	// ── write: every indexed member but Code changes on 1k rows ────────────────────────────

	[BenchmarkCategory("Write"), Benchmark(Baseline = true, OperationsPerInvoke = WriteBatch)]
	public void Write_Explicit() {
		var gen = ++_generation;
		var start = gen * WriteBatch % N;
		for (var i = start; i < start + WriteBatch; i++)
			_explicit.AddOrUpdate(Explicit(i, Shift(gen)));
	}

	[BenchmarkCategory("Write"), Benchmark(OperationsPerInvoke = WriteBatch)]
	public void Write_Derived() {
		var gen = ++_generation;
		var start = gen * WriteBatch % N;
		for (var i = start; i < start + WriteBatch; i++)
			_derived.AddOrUpdate(Derived(i, Shift(gen)));
	}

	// A row comes round every N / WriteBatch = 100 generations, a multiple of most members' moduli: shifted by the
	// generation alone it would be rewritten unchanged. One more per round moves it by 101.
	private static int Shift(int gen) => gen + gen / (N / WriteBatch);
}
