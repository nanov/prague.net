namespace Prague.Core.Tests.Query;

using System.Collections;
using System.Collections.Frozen;
using System.Collections.Immutable;
using Prague.Core;
using Prague.Core.Tests.Infrastructure;
using static Prague.Core.Tests.Prepared.PreparedQueryDifferentialTests;

/// <summary>
///   <c>UseIndex(index, IReadOnlyCollection&lt;T&gt;)</c> is the span overload fed from a collection: an array
///   or a List is read in place, anything else is copied into a pooled buffer first. Every test here
///   therefore asserts against the span overload over the same values, in the same order.
/// </summary>
[TestFixture]
// Reads the pool ledger and a thread-wide allocation counter.
[NonParallelizable]
public class UseIndexCollectionTests {
	private const int N = 240;

	private InMemoryDataCache<int, PqItem> _cache = null!;
	private CacheUniqueIndex<int, PqItem, int> _byCode = null!;
	private CacheKeyValueListIndex<int, PqItem, int> _byGroup = null!;

	[SetUp]
	public void SetUp() {
		_cache = new InMemoryDataCache<int, PqItem>();
		_byCode = _cache.AddKeyValueIndex<int>(static (_, v) => v.Code);
		_byGroup = _cache.CacheKeyValueListIndex<int>(static (_, v) => v.Group);
		for (var i = 0; i < N; i++)
			_cache.AddOrUpdate(i, new PqItem { Id = i, Code = 1000 + i, Group = i % 7, Flag = i % 3 == 0 });
	}

	// A collection that is IReadOnlyCollection<T> and nothing else, so it can only be walked. Its Count can
	// be made to under-report, which is what forces the walk to grow its buffer.
	private sealed class ReadOnlyOnly(int[] items, int? reportedCount = null) : IReadOnlyCollection<int> {
		public int Count => reportedCount ?? items.Length;
		public IEnumerator<int> GetEnumerator() => ((IEnumerable<int>)items).GetEnumerator();
		IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
	}

	private sealed class ThrowsOnCopy : ICollection<int>, IReadOnlyCollection<int> {
		public int Count => 4;
		public bool IsReadOnly => true;
		public void CopyTo(int[] array, int arrayIndex) => throw new InvalidOperationException("changed");
		public IEnumerator<int> GetEnumerator() => throw new InvalidOperationException("changed");
		IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
		public void Add(int item) => throw new NotSupportedException();
		public void Clear() => throw new NotSupportedException();
		public bool Contains(int item) => false;
		public bool Remove(int item) => throw new NotSupportedException();
	}

	private sealed class ThrowsOnWalk : IReadOnlyCollection<int> {
		public int Count => 1;

		public IEnumerator<int> GetEnumerator() {
			yield return 1;
			yield return 3;
			throw new InvalidOperationException("changed");
		}

		IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
	}

	// Every way the overload reads a collection: in place, through CopyTo, by walking it.
	private static IEnumerable<TestCaseData> Shapes() {
		static TestCaseData Shape(string name, Func<int[], IReadOnlyCollection<int>> make) => new TestCaseData(make).SetArgDisplayNames(name);

		yield return Shape("array", static v => v);
		yield return Shape("List", static v => new List<int>(v));
		yield return Shape("HashSet", static v => new HashSet<int>(v));
		yield return Shape("SortedSet", static v => new SortedSet<int>(v));
		yield return Shape("FrozenSet", static v => v.ToFrozenSet());
		yield return Shape("ImmutableHashSet", static v => v.ToImmutableHashSet());
		yield return Shape("ImmutableArray", static v => v.ToImmutableArray());
		yield return Shape("ImmutableList", static v => v.ToImmutableList());
		yield return Shape("Dictionary.Keys", static v => v.Distinct().ToDictionary(static k => k, static k => k).Keys);
		yield return Shape("ReadOnlyCollection", static v => new List<int>(v).AsReadOnly());
		yield return Shape("walked", static v => new ReadOnlyOnly(v));
		yield return Shape("walked, Count under-reports", static v => new ReadOnlyOnly(v, reportedCount: 1));
	}

	// Duplicates and values no entity carries, as the span overload's own tests use.
	private static readonly int[] Groups = [3, 1, 6, 1, 99];
	private static readonly int[] Codes = [1003, 1010, 1017, 1010, 5000];

	[TestCaseSource(nameof(Shapes))]
	public void ListIndex_LikeTheSpanOverload(Func<int[], IReadOnlyCollection<int>> shape) {
		var groups = shape(Groups);
		var expected = groups.ToArray();

		AssertSame(_cache.Query().UseIndex(_byGroup, expected.AsSpan()).Execute(), _cache.Query().UseIndex(_byGroup, groups).Execute());
		Assert.That(_cache.Query().UseIndex(_byGroup, groups).Count(), Is.GreaterThan(0));
	}

	[TestCaseSource(nameof(Shapes))]
	public void UniqueIndex_LikeTheSpanOverload(Func<int[], IReadOnlyCollection<int>> shape) {
		var codes = shape(Codes);
		var expected = codes.ToArray();

		AssertSame(_cache.Query().UseIndex(_byCode, expected.AsSpan()).Execute(), _cache.Query().UseIndex(_byCode, codes).Execute());
		Assert.That(_cache.Query().UseIndex(_byCode, codes).Count(), Is.EqualTo(3));
	}

	[TestCaseSource(nameof(Shapes))]
	public void AsALaterNarrower_AndInsideOr_LikeTheSpanOverload(Func<int[], IReadOnlyCollection<int>> shape) {
		var groups = shape(Groups);
		var codes = shape(Codes);
		var groupSpan = groups.ToArray();
		var codeSpan = codes.ToArray();

		AssertSame(
			_cache.Query().UseIndex(_byGroup, 3).UseIndex(_byCode, codeSpan.AsSpan()).Execute(),
			_cache.Query().UseIndex(_byGroup, 3).UseIndex(_byCode, codes).Execute());
		AssertSame(
			_cache.Query().UseIndex(_byCode, codeSpan.AsSpan()).UseIndex(_byGroup, groupSpan.AsSpan()).Execute(),
			_cache.Query().UseIndex(_byCode, codes).UseIndex(_byGroup, groups).Execute());
		AssertSameRows(
			_cache.Query().UseIndex(_byGroup, groupSpan.AsSpan()).Or(b => b.UseIndex(_byCode, codeSpan.AsSpan()), b => b.UseIndex(_byGroup, 1)).Execute(),
			_cache.Query().UseIndex(_byGroup, groups).Or(b => b.UseIndex(_byCode, codes), b => b.UseIndex(_byGroup, 1)).Execute());
	}

	[TestCaseSource(nameof(Shapes))]
	public void EmptyCollection_BehavesAsAnEmptySpan(Func<int[], IReadOnlyCollection<int>> shape) {
		var none = shape([]);

		Assert.Multiple(() => {
			Assert.That(_cache.Query().UseIndex(_byGroup, none).Count(), Is.EqualTo(_cache.Query().UseIndex(_byGroup, ReadOnlySpan<int>.Empty).Count()), "list, first");
			Assert.That(_cache.Query().UseIndex(_byCode, none).Count(), Is.EqualTo(_cache.Query().UseIndex(_byCode, ReadOnlySpan<int>.Empty).Count()), "unique, first");
			Assert.That(_cache.Query().UseIndex(_byGroup, 3).UseIndex(_byCode, none).Count(), Is.EqualTo(_cache.Query().UseIndex(_byGroup, 3).UseIndex(_byCode, ReadOnlySpan<int>.Empty).Count()), "unique, later");
			Assert.That(_cache.Query().UseIndex(_byGroup, 3).UseIndex(_byGroup, none).Count(), Is.EqualTo(_cache.Query().UseIndex(_byGroup, 3).UseIndex(_byGroup, ReadOnlySpan<int>.Empty).Count()), "list, later");
		});
	}

	// ── Prepared: the collection is bound at build time, so it is copied ─────────

	[TestCaseSource(nameof(Shapes))]
	public void Prepared_LikeEager(Func<int[], IReadOnlyCollection<int>> shape) {
		var groups = shape(Groups);
		var codes = shape(Codes);

		AssertSame(_cache.Query().UseIndex(_byGroup, groups).Execute(), _cache.Prepare().UseIndex(_byGroup, groups).Build().Execute());
		AssertSame(_cache.Query().UseIndex(_byCode, codes).Execute(), _cache.Prepare().UseIndex(_byCode, codes).Build().Execute());
		AssertSameRows(_cache.Query().UseIndex(_byGroup, groups).Execute(), _cache.Prepare().UseIndex(_byGroup, groups).BuildFrozen().Execute());
		AssertSameRows(_cache.Query().UseIndex(_byCode, codes).Execute(), _cache.Prepare().UseIndex(_byCode, codes).BuildFrozen().Execute());
	}

	[Test]
	public void Prepared_CopiesTheCollectionAtBuild() {
		var groups = new HashSet<int> { 3 };
		var codes = new List<int> { 1003 };
		var byGroup = _cache.Prepare().UseIndex(_byGroup, groups).Build();
		var byCode = _cache.Prepare().UseIndex(_byCode, codes).Build();
		var groupRows = byGroup.Count();

		groups.Add(1);
		groups.Add(6);
		codes[0] = 1010;
		codes.Add(1017);

		Assert.Multiple(() => {
			Assert.That(byGroup.Count(), Is.EqualTo(groupRows), "a later change to the set does not reach the prepared query");
			Assert.That(groupRows, Is.EqualTo(_cache.Query().UseIndex(_byGroup, 3).Count()));
			using var rows = byCode.Execute();
			Assert.That(rows.Select(static r => r.Code), Is.EqualTo(new[] { 1003 }));
		});
	}

	// ── Pool balance and allocations ─────────────────────────────────────────────

	[Test]
	public void ReturnsItsBuffer() =>
		LeakAssert.Balanced(() => {
			using var copied = _cache.Query().UseIndex(_byGroup, new HashSet<int>(Groups)).ExecutePooled();
			using var walked = _cache.Query().UseIndex(_byCode, new ReadOnlyOnly(Codes)).ExecutePooled();
			using var grown = _cache.Query().UseIndex(_byGroup, new ReadOnlyOnly(Groups, reportedCount: 1)).ExecutePooled();
			Assert.That(_cache.Prepare().UseIndex(_byGroup, new ReadOnlyOnly(Groups, reportedCount: 1)).Build().Count(), Is.EqualTo(grown.Count));
		});

	[Test]
	public void ReturnsItsBuffer_WhenTheCollectionThrows() =>
		LeakAssert.Balanced(() => {
			Assert.Throws<InvalidOperationException>(() => _cache.Query().UseIndex(_byGroup, new ThrowsOnCopy()).Count());
			Assert.Throws<InvalidOperationException>(() => _cache.Query().UseIndex(_byCode, new ThrowsOnWalk()).Count());
			Assert.Throws<InvalidOperationException>(() => _cache.Prepare().UseIndex(_byGroup, new ThrowsOnWalk()).Build());
		});

	// Relative to the span overload rather than an absolute zero, as the prepared allocation pins are: the
	// collection path may add nothing on top of what the query itself costs.
	[Test]
	public void CopiedCollection_AllocatesNoMoreThanTheSpanOverload() {
		const int iterations = 20_000;
		var groups = new HashSet<int>(Groups);
		var span = groups.ToArray();

		long Measure(Func<int> run) {
			for (var i = 0; i < 2_000; i++) run();
			var best = long.MaxValue;
			for (var window = 0; window < 3; window++) {
				var before = GC.GetAllocatedBytesForCurrentThread();
				for (var i = 0; i < iterations; i++) run();
				best = Math.Min(best, GC.GetAllocatedBytesForCurrentThread() - before);
			}

			return best;
		}

		var viaSpan = Measure(() => _cache.Query().UseIndex(_byGroup, span.AsSpan()).Count());
		var viaCollection = Measure(() => _cache.Query().UseIndex(_byGroup, groups).Count());

		Assert.That(viaCollection, Is.LessThanOrEqualTo(viaSpan + iterations / 100),
			$"span {(double)viaSpan / iterations:F2} B/call, collection {(double)viaCollection / iterations:F2} B/call");
	}
}
