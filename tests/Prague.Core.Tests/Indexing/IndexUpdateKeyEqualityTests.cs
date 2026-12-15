namespace Prague.Core.Tests.Indexing;

using Prague.Core;
using Prague.Core.Collections;
using NUnit.Framework;

/// <summary>
///   An index's Update decides "did the key move?" with the same comparer the index store looks keys up
///   with (<see cref="EqualityComparer{T}.Default" />), so a key type's own equality is honored whether it
///   comes from an <see cref="object.Equals(object)" /> override alone or from <see cref="IEquatable{T}" />.
///   The two have to agree: an Update that saw "moved" where the store sees "same key" would add the
///   entity to its own bucket and then remove it from that bucket, dropping it from the index.
/// </summary>
[TestFixture]
public class IndexUpdateKeyEqualityTests {
	// Case-insensitive through an Equals(object) override only: no IEquatable<T>.
	private readonly struct OverrideOnlyKey(string text) {
		private readonly string _text = text;

		public override bool Equals(object? obj)
			=> obj is OverrideOnlyKey other && string.Equals(_text, other._text, StringComparison.OrdinalIgnoreCase);

		public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(_text);
	}

	// Case-insensitive through IEquatable<T>, with the object override agreeing.
	private sealed class EquatableKey(string text) : IEquatable<EquatableKey> {
		private readonly string _text = text;

		public bool Equals(EquatableKey? other)
			=> other is not null && string.Equals(_text, other._text, StringComparison.OrdinalIgnoreCase);

		public override bool Equals(object? obj) => Equals(obj as EquatableKey);

		public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(_text);
	}

	private sealed record Item<TIndexKey>(TIndexKey Group);

	private const int Key = 1;
	// The entity-key hash as the cache computes it: a list index asserts, in Debug, that it comes from its
	// own comparer.
	private static readonly int Hash = default(DefaultKeyComparer<int>).GetHashCode(Key);

	[Test]
	public void ListIndex_OverrideOnlyKey_EqualByItsOwnEquals_KeepsTheEntity() {
		var index = new CacheKeyValueListIndex<int, Item<OverrideOnlyKey>, OverrideOnlyKey>(static (_, item) => item.Group);
		var before = new Item<OverrideOnlyKey>(new OverrideOnlyKey("ABC"));
		index.Add(Key, Hash, before, 0);

		index.Update(Key, Hash, before, new Item<OverrideOnlyKey>(new OverrideOnlyKey("abc")), 0);

		Assert.Multiple(() => {
			Assert.That(index.ContainsKey(new OverrideOnlyKey("aBc")), Is.True, "the keys are equal by the type's own Equals, so the entity stays");
			Assert.That(index.ApproximateCount, Is.EqualTo(1UL));
		});
	}

	[Test]
	public void ListIndex_OverrideOnlyKey_DifferentByItsOwnEquals_MovesTheEntity() {
		var index = new CacheKeyValueListIndex<int, Item<OverrideOnlyKey>, OverrideOnlyKey>(static (_, item) => item.Group);
		var before = new Item<OverrideOnlyKey>(new OverrideOnlyKey("ABC"));
		index.Add(Key, Hash, before, 0);

		index.Update(Key, Hash, before, new Item<OverrideOnlyKey>(new OverrideOnlyKey("xyz")), 0);

		Assert.Multiple(() => {
			Assert.That(index.ContainsKey(new OverrideOnlyKey("abc")), Is.False);
			Assert.That(index.ContainsKey(new OverrideOnlyKey("XYZ")), Is.True);
			Assert.That(index.ApproximateCount, Is.EqualTo(1UL));
		});
	}

	[Test]
	public void ListIndex_EquatableKey_EqualByItsOwnEquals_KeepsTheEntity() {
		var index = new CacheKeyValueListIndex<int, Item<EquatableKey>, EquatableKey>(static (_, item) => item.Group);
		var before = new Item<EquatableKey>(new EquatableKey("ABC"));
		index.Add(Key, Hash, before, 0);

		index.Update(Key, Hash, before, new Item<EquatableKey>(new EquatableKey("abc")), 0);

		Assert.Multiple(() => {
			Assert.That(index.ContainsKey(new EquatableKey("aBc")), Is.True);
			Assert.That(index.ApproximateCount, Is.EqualTo(1UL));
		});
	}

	[Test]
	public void UniqueIndex_OverrideOnlyKey_EqualByItsOwnEquals_KeepsTheEntity() {
		var index = new CacheUniqueIndex<int, Item<OverrideOnlyKey>, OverrideOnlyKey>(static (_, item) => item.Group);
		var before = new Item<OverrideOnlyKey>(new OverrideOnlyKey("ABC"));
		index.Add(Key, Hash, before, 0);

		index.Update(Key, Hash, before, new Item<OverrideOnlyKey>(new OverrideOnlyKey("abc")), 0);

		Assert.Multiple(() => {
			Assert.That(index.TryGetValue(new OverrideOnlyKey("aBc"), out var found), Is.True);
			Assert.That(found, Is.EqualTo(Key));
			Assert.That(index.ApproximateCount, Is.EqualTo(1UL));
		});
	}

	[Test]
	public void UniqueIndex_EquatableKey_DifferentByItsOwnEquals_MovesTheEntity() {
		var index = new CacheUniqueIndex<int, Item<EquatableKey>, EquatableKey>(static (_, item) => item.Group);
		var before = new Item<EquatableKey>(new EquatableKey("ABC"));
		index.Add(Key, Hash, before, 0);

		index.Update(Key, Hash, before, new Item<EquatableKey>(new EquatableKey("xyz")), 0);

		Assert.Multiple(() => {
			Assert.That(index.TryGetValue(new EquatableKey("abc"), out _), Is.False);
			Assert.That(index.TryGetValue(new EquatableKey("XYZ"), out var found), Is.True);
			Assert.That(found, Is.EqualTo(Key));
		});
	}
}
