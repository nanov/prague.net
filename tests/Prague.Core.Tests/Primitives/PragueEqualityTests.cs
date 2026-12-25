namespace Prague.Core.Tests.Primitives;

using Prague.Core;

[TestFixture]
public class PragueEqualityTests {
	private sealed class Line : ICacheEquatable<Line> {
		public string Sku { get; init; } = "";
		public int DeepCalls { get; private set; }

		public bool CacheEquals(Line? other) => CacheEquals(other, false);

		public bool CacheEquals(Line? other, bool forceDeep) {
			if (forceDeep)
				DeepCalls++;
			return other is not null && other.Sku == Sku;
		}

		public int CacheGetHashCode() => Sku.Length;
	}

	private static Line L(string sku) => new() { Sku = sku };

	private static bool Equal(Line?[] left, Line?[] right, bool forceDeep = false)
		=> PragueEquality.CacheEquals<Line>(left!, right!, forceDeep);

	private static int Hash(Line?[] items) {
		var hash = new HashCode();
		PragueEquality.AddCacheHash<Line>(ref hash, items!);
		return hash.ToHashCode();
	}

	[TestCase(false)]
	[TestCase(true)]
	public void ComparesElementsInOrder(bool forceDeep) {
		Assert.Multiple(() => {
			Assert.That(Equal([], [], forceDeep), Is.True);
			Assert.That(Equal([L("a"), L("bb")], [L("a"), L("bb")], forceDeep), Is.True);
			Assert.That(Equal([L("a"), L("bb")], [L("bb"), L("a")], forceDeep), Is.False);
			Assert.That(Equal([L("a")], [L("a"), L("bb")], forceDeep), Is.False);
		});
	}

	[TestCase(false)]
	[TestCase(true)]
	public void NullElement_EqualsOnlyNull(bool forceDeep) {
		Assert.Multiple(() => {
			Assert.That(Equal([null], [null], forceDeep), Is.True);
			Assert.That(Equal([null], [L("a")], forceDeep), Is.False);
			Assert.That(Equal([L("a")], [null], forceDeep), Is.False);
		});
	}

	[Test]
	public void ForceDeep_ComparesElementsOfTheSameArray() {
		var line = L("a");
		Line[] items = [line];

		Assert.That(Equal(items, items), Is.True);
		Assert.That(line.DeepCalls, Is.Zero);
		Assert.That(Equal(items, items, true), Is.True);
		Assert.That(line.DeepCalls, Is.EqualTo(1));
	}

	[Test]
	public void SameStart_DifferentLength_IsNotEqual() {
		Line[] items = [L("a"), L("b")];
		Assert.That(PragueEquality.CacheEquals<Line>(items, items.AsSpan(0, 1), false), Is.False);
	}

	[Test]
	public void EqualLists_HashTheSame() {
		Line?[] left = [L("a"), null, L("bb")];
		Line?[] right = [L("a"), null, L("bb")];
		Assert.Multiple(() => {
			Assert.That(Hash(left), Is.EqualTo(Hash(right)));
			Assert.That(Hash([L("a"), L("bb")]), Is.Not.EqualTo(Hash([L("bb"), L("a")])));
		});
	}

	[Test]
	public void AllocatesNothing() {
		Line[] left = [L("a"), L("bb")];
		Line[] right = [L("a"), L("bb")];
		Run(left, right);
		var before = GC.GetAllocatedBytesForCurrentThread();
		for (var i = 0; i < 1000; i++)
			Run(left, right);

		Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
	}

	private static int Run(Line[] left, Line[] right) {
		var hash = new HashCode();
		PragueEquality.AddCacheHash<Line>(ref hash, left);
		return PragueEquality.CacheEquals<Line>(left, right, false) ? hash.ToHashCode() : 0;
	}
}
