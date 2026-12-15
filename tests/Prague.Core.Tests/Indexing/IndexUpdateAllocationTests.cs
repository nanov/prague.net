namespace Prague.Core.Tests.Indexing;

using Prague.Core;
using Prague.Core.Collections;
using NUnit.Framework;

/// <summary>
///   An index's Update runs on every applied message that changes an indexed entity, and its first step
///   asks whether the index key moved. TIndexKey is constrained to notnull only, so a direct
///   <c>oldKey.Equals(newKey)</c> binds to <see cref="object.Equals(object)" /> and boxes the new key —
///   24 B per update for a long key, even when the key did not change and the update does nothing else.
/// </summary>
[TestFixture]
// Reads a thread-wide allocation counter.
[NonParallelizable]
public class IndexUpdateAllocationTests {
	// Amortised over many calls so runner dust cannot fail it.
	private const int Iterations = 100_000;

	private sealed record Item(long Group);

	[Test]
	public void ListIndex_UpdateWithAnUnchangedLongKey_DoesNotAllocate() {
		var index = new CacheKeyValueListIndex<int, Item, long>(static (_, item) => item.Group);
		var bytes = MeasureUnchangedKeyUpdates(index);

		Assert.That(bytes, Is.LessThan(Iterations / 100),
			$"list index Update allocated {(double)bytes / Iterations:F2} B per call — the key is being boxed");
	}

	[Test]
	public void UniqueIndex_UpdateWithAnUnchangedLongKey_DoesNotAllocate() {
		var index = new CacheUniqueIndex<int, Item, long>(static (_, item) => item.Group);
		var bytes = MeasureUnchangedKeyUpdates(index);

		Assert.That(bytes, Is.LessThan(Iterations / 100),
			$"unique index Update allocated {(double)bytes / Iterations:F2} B per call — the key is being boxed");
	}

	private static long MeasureUnchangedKeyUpdates(ICacheIndex<int, Item> index) {
		const int key = 1;
		// The hash the cache hands an index is its store's, not the raw GetHashCode: a list index files the
		// entity key in a pooled set under it and asserts, in Debug, that it came from the same comparer.
		var hash = default(DefaultKeyComparer<int>).GetHashCode(key);
		var before = new Item(7);
		var after = new Item(7);
		index.Add(key, hash, before, 0);

		// Warm the JIT tiers and the test's own machinery before measuring.
		for (var i = 0; i < 1_000; i++)
			index.Update(key, hash, before, after, 0);

		var start = GC.GetAllocatedBytesForCurrentThread();
		for (var i = 0; i < Iterations; i++)
			index.Update(key, hash, before, after, 0);
		return GC.GetAllocatedBytesForCurrentThread() - start;
	}
}
