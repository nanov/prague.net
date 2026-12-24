namespace Prague.Benchmarks;

using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Prague.Core;

/// <summary>
///   A left-symmetric <c>JoinOne</c> that is NOT the first inner join of its eager chain — the shapes no other
///   class covers. A first inner join reserves the rows; a later join through the left's own index meets rows
///   that already carry their left. Written for the change that (1) answers a later UNFILTERED inner
///   left-symmetric join per row instead of seeding a pair set and fanning out over the index buckets, and
///   (2) lets every per-row lookup of this family fall back to the lookup key of the bound left when the
///   index no longer lists it. Each scenario is its own category; the A/B is this class on the old build
///   against this class on the new one.
///   <list type="bullet">
///     <item><c>LaterInner_LeftSym_SmallBuckets</c> — one bucket of fixtures → <c>InnerJoinOne</c> PK-to-PK (nine in ten match) → <c>InnerJoinOne</c> through the country index (900 values: buckets of a few lefts).</item>
///     <item><c>LaterInner_LeftSym_LargeBuckets</c> — the same, through the sport-type index (30 values: buckets far larger than the row set's share of them).</item>
///     <item><c>LaterInner_LeftSym_Filtered</c> — the small-bucket chain with a <c>Where</c> filter callback on the second join: it keeps its pair set and is the control.</item>
///     <item><c>LaterInner_LeftSym_Selector</c> — the small-bucket chain through a key selector that folds ten countries onto one region: the join-time selector, once per distinct lookup key on the pair-set path, once per row on the per-row one.</item>
///     <item><c>InnerThenOuter_LeftSym</c> — the first inner join, then an OUTER unfiltered left-symmetric join: the per-row fill, over rows an inner join reserved.</item>
///   </list>
///   Every body executes pooled and disposes.
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class LaterJoinLeftSymBenchmarks {
	private const int SportTypeCount = 30;
	private const int CountryCount = 900;
	private const int Buckets = 5;
	private const int RegionFold = 10;

	[Params(1_000, 10_000)]
	public int N { get; set; }

	private InMemoryDataCache<int, JosFixture> _fixtures = null!;
	private CacheKeyValueListIndex<int, JosFixture, int> _fixtureByBucket = null!;
	private CacheSymmetricKeyValueListIndex<int, JosFixture, int> _bySportType = null!;
	private CacheSymmetricKeyValueListIndex<int, JosFixture, int> _byCountry = null!;
	private InMemoryDataCache<int, JosRef> _sportTypes = null!;
	private InMemoryDataCache<int, JosRef> _countries = null!;
	private InMemoryDataCache<int, JosRef> _details = null!;
	private InMemoryDataCache<int, JosRef> _regions = null!;

	// A field, not a constant, so the argument is not folded into the query.
	private int _bucket = 3;

	[GlobalSetup]
	public void Setup() {
		// The indexes first: an index registered on a filled cache starts empty (no backfill).
		_fixtures = new InMemoryDataCache<int, JosFixture>();
		_fixtureByBucket = _fixtures.CacheKeyValueListIndex<int>(static (_, v) => v.Bucket);
		_bySportType = _fixtures.CacheSymmetricKeyValueListIndex<int>(static (_, v) => v.SportTypeId);
		_byCountry = _fixtures.CacheSymmetricKeyValueListIndex<int>(static (_, v) => v.CountryId);
		_sportTypes = new InMemoryDataCache<int, JosRef>();
		_countries = new InMemoryDataCache<int, JosRef>();
		_details = new InMemoryDataCache<int, JosRef>();
		// Ten countries fold onto one region; every tenth region is missing.
		_regions = new InMemoryDataCache<int, JosRef>();
		for (var i = 0; i < CountryCount / RegionFold; i++) {
			if (i % 10 != 9)
				_regions.AddOrUpdate(i, new JosRef { Id = i, Name = "r", Flag = i % 2 == 0 });
		}

		for (var i = 0; i < SportTypeCount; i++)
			_sportTypes.AddOrUpdate(i, new JosRef { Id = i, Name = "s", Flag = i % 2 == 0 });
		// Every tenth country is missing, so the second join drops rows too.
		for (var i = 0; i < CountryCount; i++) {
			if (i % 10 != 9)
				_countries.AddOrUpdate(i, new JosRef { Id = i, Name = "c", Flag = i % 2 == 0 });
		}

		var rng = new Random(1234);
		for (var i = 0; i < N; i++) {
			_fixtures.AddOrUpdate(i, new JosFixture {
				Id = i, Bucket = i % Buckets, SportTypeId = rng.Next(SportTypeCount), CountryId = rng.Next(CountryCount), LeagueId = 0,
				StatsId = i, Score = rng.Next(int.MaxValue),
			});
			// Nine in ten: i / Buckets keeps the misses inside every bucket instead of in one of them.
			if (i / Buckets % 10 != 9)
				_details.AddOrUpdate(i, new JosRef { Id = i, Name = "d", Flag = i % 2 == 0 });
		}
	}

	[BenchmarkCategory("LaterInner_LeftSym_SmallBuckets"), Benchmark]
	public int LaterInner_LeftSym_SmallBuckets() {
		using var r = _fixtures.Query().UseIndex(_fixtureByBucket, _bucket).InnerJoinOne(_details).InnerJoinOne(_byCountry, _countries).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("LaterInner_LeftSym_LargeBuckets"), Benchmark]
	public int LaterInner_LeftSym_LargeBuckets() {
		using var r = _fixtures.Query().UseIndex(_fixtureByBucket, _bucket).InnerJoinOne(_details).InnerJoinOne(_bySportType, _sportTypes).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("LaterInner_LeftSym_Filtered"), Benchmark]
	public int LaterInner_LeftSym_Filtered() {
		using var r = _fixtures.Query().UseIndex(_fixtureByBucket, _bucket).InnerJoinOne(_details)
			.InnerJoinOne(_byCountry, _countries, static q => q.Where(static c => c.Flag)).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("InnerThenOuter_LeftSym"), Benchmark]
	public int InnerThenOuter_LeftSym() {
		using var r = _fixtures.Query().UseIndex(_fixtureByBucket, _bucket).InnerJoinOne(_details).JoinOne(_byCountry, _countries).ExecutePooled();
		return r.Count;
	}

	[BenchmarkCategory("LaterInner_LeftSym_Selector"), Benchmark]
	public int LaterInner_LeftSym_Selector() {
		using var r = _fixtures.Query().UseIndex(_fixtureByBucket, _bucket).InnerJoinOne(_details)
			.InnerJoinOne(_byCountry, static (int country) => country / RegionFold, _regions).ExecutePooled();
		return r.Count;
	}
}
