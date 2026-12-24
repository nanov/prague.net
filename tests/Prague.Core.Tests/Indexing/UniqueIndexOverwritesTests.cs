namespace Prague.Core.Tests.Indexing;

using Prague.Core;
using NUnit.Framework;

[TestFixture]
public class UniqueIndexOverwritesTests {
	private sealed class Profile : ICacheEquatable<Profile>, ICacheClonable<Profile> {
		public int Id { get; init; }
		public string? UserId { get; init; }

		public bool CacheEquals(Profile? other) => other is not null && Id == other.Id && UserId == other.UserId;

		public int CacheGetHashCode() => HashCode.Combine(Id, UserId);

		public Profile Clone() => new() { Id = Id, UserId = UserId };
	}

	private InMemoryDataCache<int, Profile> _cache = null!;
	private CacheUniqueIndex<int, Profile, string> _index = null!;

	[SetUp]
	public void SetUp() {
		_cache = new InMemoryDataCache<int, Profile>();
		_index = _cache.AddKeyValueIndex<string>((_, p) => p.UserId!);
	}

	private void Write(int id, string? userId) => _cache.AddOrUpdate(id, new Profile { Id = id, UserId = userId });

	[Test]
	public void UniqueData_CountsNothing() {
		Write(1, "a");
		Write(2, "b");
		Write(1, "c");
		Write(1, "c");
		_cache.Remove(2);
		Write(3, "b");

		Assert.That(_index.GetOverwrites(), Is.Zero);
	}

	[Test]
	public void ASecondRowWithTheSameValue_CountsOnce_AndTheLastRowWins() {
		Write(1, "a");
		Write(2, "a");

		Assert.That(_index.GetOverwrites(), Is.EqualTo(1));
		Assert.That(_index.TryGetValue("a", out var owner), Is.True);
		Assert.That(owner, Is.EqualTo(2));
	}

	[Test]
	public void AnUpdateThatTakesAnotherRowsValue_Counts() {
		Write(1, "a");
		Write(2, "b");
		Write(2, "a");

		Assert.That(_index.GetOverwrites(), Is.EqualTo(1));
	}

	[Test]
	public void AValueThatMoves_CountsOnlyWhenTheNewRowArrivesFirst() {
		Write(1, "a");
		Write(1, "free");
		Write(2, "a");
		Assert.That(_index.GetOverwrites(), Is.Zero, "the old row let go first");

		Write(3, "a");
		Write(2, "free2");
		Assert.That(_index.GetOverwrites(), Is.EqualTo(1), "the new row arrived first");
		Assert.That(_index.TryGetValue("a", out var owner), Is.True);
		Assert.That(owner, Is.EqualTo(3));
	}

	[Test]
	public void RowsWithoutAValue_AreNotDuplicates() {
		Write(1, null);
		Write(2, null);
		Write(3, null);

		Assert.That(_index.GetOverwrites(), Is.Zero);
	}

	[Test]
	public void Statistics_ReportTheCount_LiveAndAsASnapshot() {
		var statistics = DataCacheStatistics.Create(_cache);
		DataCacheStatisticsMarshall.AddIndex(statistics, "UserIdIndex", DataCacheIndexType.Unique, _index);
		var index = statistics.Indexes["UserIdIndex"];
		Write(1, "a");
		Write(2, "a");

		Assert.That(index.LiveOverwrites, Is.EqualTo(1));
		Assert.That(index.Overwrites, Is.Zero);
		index.TakeSnapshot();
		Assert.That(index.Overwrites, Is.EqualTo(1));
	}
}
