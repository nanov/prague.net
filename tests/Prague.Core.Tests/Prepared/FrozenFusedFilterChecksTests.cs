namespace Prague.Core.Tests.Prepared;

using Prague.Core;
using Prague.Core.TypeSystem;
using FilterBuilder = Prague.Core.CacheQueryBuilderCombined<
	Prague.Core.TypeSystem.NonExecutableQuery<Prague.Core.InMemoryDataCache<int, FrozenFusedFilterChecksTests.FcRight>>,
	Prague.Core.PairedCacheQueryBuilderCoreCombined<int, int, FrozenFusedFilterChecksTests.FcRight>,
	int, FrozenFusedFilterChecksTests.FcRight,
	Prague.Core.Resolvers<Prague.Core.BaseResolver<int, FrozenFusedFilterChecksTests.FcRight>>,
	FrozenFusedFilterChecksTests.FcRight>;

// A join filter callback that narrows the right side by index compiles at build into the index's own test on one
// right (FusedRightFilter); a JoinMany and a count join fuse it, a JoinOne keeps its paired read (outer: after the
// pass; inner: replay). Every kind of narrowing the paired core accepts is pinned here against eager, outer and
// inner, before and after the right cache changes under a built query: a check that answered differently from the
// index it stands for would change the rows without failing anything else.
[TestFixture]
public class FrozenFusedFilterChecksTests {
	internal sealed class FcLeft : ICacheEquatable<FcLeft>, ICacheClonable<FcLeft> {
		public int Id { get; init; }

		public bool CacheEquals(FcLeft? other) => other is not null && other.Id == Id;

		public int CacheGetHashCode() => Id;

		public FcLeft Clone() => new() { Id = Id };
	}

	internal sealed class FcRight : ICacheEquatable<FcRight>, ICacheClonable<FcRight> {
		public int Id { get; init; }
		public int Parent { get; init; }
		public int Group { get; init; }
		public int Score { get; init; }
		public int? Bonus { get; init; }
		public bool Flag { get; init; }

		public bool CacheEquals(FcRight? other)
			=> other is not null && other.Id == Id && other.Parent == Parent && other.Group == Group && other.Score == Score && other.Bonus == Bonus && other.Flag == Flag;

		public int CacheGetHashCode() => HashCode.Combine(Id, Parent, Group, Score, Bonus, Flag);

		public FcRight Clone() => new() { Id = Id, Parent = Parent, Group = Group, Score = Score, Bonus = Bonus, Flag = Flag };
	}

	public enum Narrowing {
		UniqueEq,
		UniqueEqMissing,
		UniqueIn,
		UniqueInEmpty,
		ListEq,
		ListIn,
		ListInEmpty,
		ListInProjected,
		Collection,
		RangeClosed,
		RangeOpenBounds,
		KeySet,
		LastUpdatedAfter,
		LastUpdatedBetween,
		OptionalList,
		OptionalUnique,
		OptionalRange,
		TwoNarrowingsAndPredicate,
		Or,
	}

	public enum Join {
		One,
		InnerOne,
		Many,
		InnerMany,
		Count,
		InnerCount,
	}

	private const int Lefts = 60;
	private const int Rights = 50;
	private const long Epoch = 1_000_000L;
	private static readonly int[] Codes = [1003, 1007, 1049, 4242];
	private static readonly int[] NoCodes = [];
	private static readonly int[] Groups = [1, 3];
	private static readonly int[] NoGroups = [];
	private static readonly string[] GroupNames = ["2", "4"];

	private InMemoryDataCache<int, FcLeft> _lefts = null!;
	private CacheKeyValueListIndex<int, FcLeft, int> _leftTag = null!;
	private InMemoryDataCache<int, FcRight> _rights = null!;
	private CacheKeyValueListIndex<int, FcRight, int> _byParent = null!;
	private CacheUniqueIndex<int, FcRight, int> _code = null!;
	private CacheKeyValueListIndex<int, FcRight, int> _group = null!;
	private CacheKeyValueListIndex<int, FcRight, int> _tags = null!;
	private CacheRangeIndex<int, FcRight, int> _score = null!;
	private CacheKeySetIndex<int, FcRight> _flag = null!;
	private LastUpdatedIndex<int> _updated = null!;
	private CacheKeyValueListIndex<int, FcRight, int> _bonus = null!;
	private CacheUniqueIndex<int, FcRight, int> _bonusUnique = null!;
	private CacheRangeIndex<int, FcRight, int> _bonusRange = null!;

	[SetUp]
	public void SetUp() {
		_lefts = new InMemoryDataCache<int, FcLeft>();
		_leftTag = _lefts.CacheKeyValueListIndex<int>(static (id, _) => id % 4);
		for (var i = 0; i < Lefts; i++)
			_lefts.AddOrUpdate(i, new FcLeft { Id = i });

		_rights = new InMemoryDataCache<int, FcRight>();
		_byParent = _rights.CacheKeyValueListIndex<int>(static (_, r) => r.Parent);
		_code = _rights.AddKeyValueIndex<int>(static (id, _) => 1000 + id);
		_group = _rights.CacheKeyValueListIndex<int>(static (_, r) => r.Group);
		_tags = _rights.CacheCollectionKeyValueListIndex<int>(static (_, r) => [r.Group, 10 + r.Score % 4]);
		_score = _rights.CacheRangeIndex<int>(static (_, r) => r.Score);
		_flag = _rights.AddKeySetIndex(static (_, r) => r.Flag);
		_updated = new LastUpdatedIndex<int>();
		_rights.CacheLastUpdatedIndex(_updated, static (id, _) => id);
		_bonus = _rights.OptionalKeyValueListIndex<int>(static (_, r) => r.Bonus.GetValueOrDefault(), static (_, r) => r.Bonus.HasValue);
		// Unique over the rows that have a bonus: every bonus value below is distinct per row.
		_bonusUnique = _rights.OptionalKeyValueIndex<int>(static (id, r) => r.Bonus.GetValueOrDefault() * 100 + id, static (_, r) => r.Bonus.HasValue);
		_bonusRange = _rights.OptionalRangeIndex<int>(static (_, r) => r.Bonus.GetValueOrDefault(), static (_, r) => r.Bonus.HasValue);
		for (var i = 0; i < Rights; i++)
			_rights.AddOrUpdate(i, MakeRight(i, i % 5), Epoch + i * 1000L);
	}

	private static FcRight MakeRight(int id, int group)
		=> new() { Id = id, Parent = id % 20, Group = group, Score = id * 7 % 50, Bonus = id % 4 == 0 ? null : id % 3, Flag = id % 2 == 0 };

	private static IEnumerable<TestCaseData> Cases() {
		foreach (var narrowing in Enum.GetValues<Narrowing>())
			foreach (var join in Enum.GetValues<Join>())
				yield return new TestCaseData(narrowing, join).SetArgDisplayNames(narrowing.ToString(), join.ToString());
	}

	[TestCaseSource(nameof(Cases))]
	public void FusedFilter_MatchesEager_BeforeAndAfterTheRightCacheChanges(Narrowing narrowing, Join join) {
		var query = Build(narrowing, join);
		// A JoinOne narrowed by an index keeps its paired read: an outer one after the pass, an inner one by replay.
		// Every JoinMany and count join fuses, and so does an empty list In, which narrows nothing (eager returns
		// without touching the candidates). An Or written on the Core builder is a set operation: no join fuses it.
		var narrows = narrowing != Narrowing.ListInEmpty;
		var (executor, joins) = (join, narrows) switch {
			(Join.InnerOne, true) => ("Replay", null),
			(Join.One, true) => ("Pipeline", "fused: 0, unfused: 1"),
			_ when narrowing == Narrowing.Or => ("Pipeline", "fused: 0, unfused: 1"),
			_ => ("Pipeline", "fused: 1, unfused: 0"),
		};
		Assert.That(query.Executor, Is.EqualTo(executor));
		if (joins is not null)
			Assert.That(query.Explain, Does.Contain(joins));
		AssertParity(query, "built");

		// A right moves into and out of every narrowing after the build: a group that did not exist (its bucket
		// is created now), a score, a bonus that turns null, a flag, a fresh timestamp, and a removed row.
		_rights.AddOrUpdate(7, MakeRight(7, 9), Epoch + 90_000L);
		_rights.AddOrUpdate(12, new FcRight { Id = 12, Parent = 12, Group = 1, Score = 26, Bonus = null, Flag = true }, Epoch + 3_500L);
		_rights.AddOrUpdate(13, new FcRight { Id = 13, Parent = 13, Group = 3, Score = 11, Bonus = 2, Flag = false }, Epoch + 25_000L);
		_rights.Remove(21);
		AssertParity(query, "after writes");
	}

	/// <summary>A bucket that does not exist when the query is built is found once a right creates it: the check holds no bucket.</summary>
	[Test]
	public void ListCheck_SeesABucketCreatedAfterTheBuild() {
		var frozen = _lefts.Prepare<int, FcLeft, int>().UseIndex(_leftTag, static t => t).InnerJoinMany(_rights, _byParent, q => q.UseIndex(_group, 9)).BuildFrozen();
		Assert.That(frozen.Explain(), Does.Contain("fused: 1, unfused: 0"));
		using (var none = frozen.ExecutePooled(1))
			Assert.That(none.Count, Is.Zero);
		_rights.AddOrUpdate(5, MakeRight(5, 9), Epoch);
		using var one = frozen.ExecutePooled(1);
		Assert.That(Rows(one, Many), Is.EqualTo(new[] { (5, "5") }));
	}

	/// <summary>
	///   A fused filter is built once, at build: a pooled execution and a count of every fused join shape allocate
	///   nothing, as the unfiltered fused joins do (<c>FrozenPipelineAllocationTests</c>).
	/// </summary>
	[Test]
	public void FusedFilter_PooledExecutionAndCount_AllocateNothing() {
		var prepared = _lefts.Prepare<int, FcLeft, int>().UseIndex(_leftTag, static t => t);
		var one = prepared.InnerJoinOne(_rights, static q => q.Where(static r => r.Id >= 0)).BuildFrozen();
		var many = prepared.InnerJoinMany(_rights, _byParent, q => q.UseIndex(_flag).Where(static r => r.Id >= 0)).BuildFrozen();
		var counted = prepared.InnerCountJoin(_rights, _byParent, q => q.UseIndex(_bonus, 1)).BuildFrozen();
		Assert.That(new[] { one.Explain(), many.Explain(), counted.Explain() }, Has.All.Contain("fused: 1, unfused: 0"));
		var bytes = new[] {
			Measure(() => { using var rows = one.ExecutePooled(1); }), Measure(() => one.Count(1)),
			Measure(() => { using var rows = many.ExecutePooled(1); }), Measure(() => many.Count(1)),
			Measure(() => { using var rows = counted.ExecutePooled(1); }), Measure(() => counted.Count(1)),
		};
		TestContext.Out.WriteLine("bytes per 1000 executions: " + string.Join(", ", bytes));
#if !DEBUG
		Assert.That(bytes, Has.All.Zero, "0 B per pooled execution and count in Release");
#endif
	}

	private const int Iterations = 1_000;

	private static long Measure(Action body) {
		for (var i = 0; i < Iterations; i++) body();
		var best = long.MaxValue;
		for (var pass = 0; pass < 3; pass++) {
			var before = GC.GetAllocatedBytesForCurrentThread();
			for (var i = 0; i < Iterations; i++) body();
			best = Math.Min(best, GC.GetAllocatedBytesForCurrentThread() - before);
		}

		return best;
	}

	/// <summary>One case, its joined rows read as (left id, right side as text) on both sides.</summary>
	private sealed record Case(string Executor, string Explain, Func<int, (int, string)[]> Frozen, Func<int, int> FrozenCount, Func<int, (int, string)[]> Eager);

	private Case Build(Narrowing narrowing, Join inner) {
		return narrowing switch {
			Narrowing.UniqueEq => Pair(inner, q => q.UseIndex(_code, 1007)),
			Narrowing.UniqueEqMissing => Pair(inner, q => q.UseIndex(_code, 4242)),
			Narrowing.UniqueIn => Pair(inner, q => q.UseIndex(_code, (ReadOnlySpan<int>)Codes)),
			Narrowing.UniqueInEmpty => Pair(inner, q => q.UseIndex(_code, (ReadOnlySpan<int>)NoCodes)),
			Narrowing.ListEq => Pair(inner, q => q.UseIndex(_group, 2)),
			Narrowing.ListIn => Pair(inner, q => q.UseIndex(_group, (ReadOnlySpan<int>)Groups)),
			Narrowing.ListInEmpty => Pair(inner, q => q.UseIndex(_group, (ReadOnlySpan<int>)NoGroups)),
			Narrowing.ListInProjected => Pair(inner, q => q.UseIndex(_group, (ReadOnlySpan<string>)GroupNames, static s => int.Parse(s))),
			Narrowing.Collection => Pair(inner, q => q.UseIndex(_tags, 11)),
			Narrowing.RangeClosed => Pair(inner, q => q.UseIndex(_score, static rb => rb.Gte(10).Lte(30))),
			Narrowing.RangeOpenBounds => Pair(inner, q => q.UseIndex(_score, static rb => rb.Gt(14).Lt(35))),
			Narrowing.KeySet => Pair(inner, q => q.UseIndex(_flag)),
			Narrowing.LastUpdatedAfter => Pair(inner, q => q.UseIndex(_updated, Epoch + 20_000L)),
			Narrowing.LastUpdatedBetween => Pair(inner, q => q.UseIndex(_updated, Epoch + 3_000L, Epoch + 30_000L)),
			Narrowing.OptionalList => Pair(inner, q => q.UseIndex(_bonus, 0)),
			Narrowing.OptionalUnique => Pair(inner, q => q.UseIndex(_bonusUnique, 213)),
			Narrowing.OptionalRange => Pair(inner, q => q.UseIndex(_bonusRange, static rb => rb.Lte(1))),
			Narrowing.TwoNarrowingsAndPredicate => Pair(inner, q => q.UseIndex(_group, (ReadOnlySpan<int>)Groups).Where(static r => r.Score > 5).UseIndex(_flag)),
			Narrowing.Or => Pair(inner, q => q.Or(b => b.UseIndex(_group, 1), b => b.UseIndex(_score, static rb => rb.Lt(10)))),
			_ => throw new ArgumentOutOfRangeException(nameof(narrowing)),
		};

		Case Pair(Join join, Func<FilterBuilder, FilterBuilder> filter) {
			var prepared = _lefts.Prepare<int, FcLeft, int>().UseIndex(_leftTag, static t => t);
			return join switch {
				Join.One => Make(prepared.JoinOne(_rights, filter).BuildFrozen(), t => _lefts.Query().UseIndex(_leftTag, t).JoinOne(_rights, filter).ExecutePooled(), One),
				Join.InnerOne => Make(prepared.InnerJoinOne(_rights, filter).BuildFrozen(), t => _lefts.Query().UseIndex(_leftTag, t).InnerJoinOne(_rights, filter).ExecutePooled(), One),
				Join.Many => Make(prepared.JoinMany(_rights, _byParent, filter).BuildFrozen(), t => _lefts.Query().UseIndex(_leftTag, t).JoinMany(_rights, _byParent, filter).ExecutePooled(), Many),
				Join.InnerMany => Make(prepared.InnerJoinMany(_rights, _byParent, filter).BuildFrozen(),
					t => _lefts.Query().UseIndex(_leftTag, t).InnerJoinMany(_rights, _byParent, filter).ExecutePooled(), Many),
				Join.Count => Make(prepared.CountJoin(_rights, _byParent, filter).BuildFrozen(), t => _lefts.Query().UseIndex(_leftTag, t).CountJoin(_rights, _byParent, filter).ExecutePooled(), Counted),
				_ => Make(prepared.InnerCountJoin(_rights, _byParent, filter).BuildFrozen(),
					t => _lefts.Query().UseIndex(_leftTag, t).InnerCountJoin(_rights, _byParent, filter).ExecutePooled(), Counted),
			};
		}
	}

	private static Case Make<TRow>(FrozenQuery<int, TRow> frozen, Func<int, QueryResults<TRow>> eager, Func<TRow, (int, string)> project)
		=> new(frozen.Plan.Executor, frozen.Explain(), t => Rows(frozen.ExecutePooled(t), project), t => frozen.Count(t), t => Rows(eager(t), project));

	// A joined row as (left id, its right side as text): one right's id, a JoinMany slot's sorted ids, a count.
	private static (int, string) One(JoinResult<FcLeft, FcRight?> row) => (row.Left.Id, row.Right?.Id.ToString() ?? "-");

	private static (int, string) Many(JoinResult<FcLeft, QueryResults<FcRight>> row) {
		var ids = new int[row.Right.Count];
		for (var i = 0; i < ids.Length; i++)
			ids[i] = row.Right[i].Id;
		Array.Sort(ids);
		return (row.Left.Id, string.Join(",", ids));
	}

	private static (int, string) Counted<T>(JoinResult<FcLeft, JoinCount<T>> row) => (row.Left.Id, row.Right.ToString());

	private static void AssertParity(Case query, string tag) {
		for (var t = 0; t < 4; t++) {
			var expected = query.Eager(t);
			Assert.That(query.Frozen(t), Is.EquivalentTo(expected), $"{tag}, tag {t}");
			Assert.That(query.FrozenCount(t), Is.EqualTo(expected.Length), $"{tag}, tag {t}: Count");
		}
	}

	private static (int, string)[] Rows<TRow>(QueryResults<TRow> rows, Func<TRow, (int, string)> project) {
		using (rows) {
			var result = new (int, string)[rows.Count];
			for (var i = 0; i < rows.Count; i++)
				result[i] = project(rows[i]);
			return result;
		}
	}
}
