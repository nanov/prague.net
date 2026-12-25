namespace Prague.Core.Tests.Primitives;

using Prague.Core;

[TestFixture]
public class PragueListUpdateTests {
	private struct Point {
		public int X;
	}

	[Test]
	public void EveryEdit_MatchesList() {
		PragueListUpdate<int> list = [5, 1, 4];
		var expected = new List<int> { 5, 1, 4 };

		void Same() {
			Assert.That(list.AsSpan().ToArray(), Is.EqualTo(expected));
			Assert.That(list, Has.Count.EqualTo(expected.Count));
		}

		list.Add(7); expected.Add(7); Same();
		list.AddRange([8, 9, 1]); expected.AddRange([8, 9, 1]); Same();
		list.AddRange(list.AsSpan()); expected.AddRange(expected.ToArray()); Same();
		list.Insert(0, 3); expected.Insert(0, 3); Same();
		list.Insert(list.Count, 2); expected.Insert(expected.Count, 2); Same();
		list.RemoveAt(1); expected.RemoveAt(1); Same();
		Assert.That(list.Remove(1), Is.EqualTo(expected.Remove(1))); Same();
		Assert.That(list.Remove(99), Is.False); Same();
		Assert.That(list.RemoveAll(static i => i > 7), Is.EqualTo(expected.RemoveAll(static i => i > 7))); Same();
		list[0] = 42; expected[0] = 42; Same();
		Assert.That(list.IndexOf(4), Is.EqualTo(expected.IndexOf(4)));
		Assert.That(((IEnumerable<int>)list).ToList(), Is.EqualTo(expected));
		list.Clear(); expected.Clear(); Same();
		list.Add(1); expected.Add(1); Same();
	}

	[Test]
	public void OutOfRange_Throws() {
		var list = new PragueListUpdate<int>(8) { 1 };

		// The spare slots of the array are not elements.
		Assert.That(() => list[1], Throws.InstanceOf<IndexOutOfRangeException>());
		Assert.That(() => list.RemoveAt(1), Throws.InstanceOf<ArgumentOutOfRangeException>());
		Assert.That(() => list.Insert(2, 0), Throws.InstanceOf<ArgumentOutOfRangeException>());
	}

	[Test]
	public void StructElement_IsEditedInPlace() {
		PragueListUpdate<Point> list = [new Point { X = 1 }, new Point { X = 2 }];

		list[0].X = 10;
		foreach (ref var point in list)
			point.X++;

		Assert.That(list[0].X, Is.EqualTo(11));
		Assert.That(list[1].X, Is.EqualTo(3));
	}

	[Test]
	public void TakeArray_CopiesOnlyToTrim() {
		PragueListUpdate<int> exact = [1, 2];
		ref var first = ref exact[0];
		var taken = PragueCollectionsMarshal.TakeArray(exact);
		Assert.That(System.Runtime.CompilerServices.Unsafe.AreSame(ref first, ref taken![0]), Is.True, "handed over, not copied");
		Assert.That(taken, Is.EqualTo(new[] { 1, 2 }));

		PragueListUpdate<int> grown = [1, 2];
		grown.Add(3);
		var trimmed = PragueCollectionsMarshal.TakeArray(grown);
		Assert.That(trimmed, Is.EqualTo(new[] { 1, 2, 3 }));
		Assert.That(PragueCollectionsMarshal.TakeArray(new PragueListUpdate<int>(4)), Is.Null);
	}

	[Test]
	public void ATakenList_ThrowsOnEveryUse() {
		foreach (var edit in new Action<PragueListUpdate<int>>[] {
			static l => l.Add(9), static l => l.AddRange([9, 9]), static l => l.Insert(0, 9), static l => l.RemoveAt(0),
			static l => l.Remove(2), static l => l.RemoveAll(static i => i == 1), static l => l.Clear(), static l => l[0] = 9,
			static l => l.AsSpan(), static l => _ = l.Count, static l => PragueCollectionsMarshal.TakeArray(l)
		}) {
			PragueListUpdate<int> list = [1, 2, 3];
			var taken = PragueCollectionsMarshal.TakeArray(list);

			Assert.Throws<InvalidOperationException>(() => edit(list));

			Assert.That(taken, Is.EqualTo(new[] { 1, 2, 3 }));
		}
	}

	[Test]
	public void TakenArray_OfAnUpdateType_ReadsAsAListOfTheRowType() {
		var second = new Derived { Id = 2 };
		PragueListUpdate<Derived> list = [new Derived { Id = 1 }, second];

		var row = PragueCollectionsMarshal.AsPragueList<Base>(PragueCollectionsMarshal.TakeArray(list));

		var ids = new List<int>();
		foreach (var item in row)
			ids.Add(item.Id);
		Assert.That(ids, Is.EqualTo(new[] { 1, 2 }));
		Assert.That(row[1], Is.SameAs(second));
		Assert.That(row.ToList(), Has.Count.EqualTo(2));
		Assert.That(row.ToArray(), Has.Length.EqualTo(2));
		Assert.That(row.AsMemory().Length, Is.EqualTo(2));
	}

	private class Base {
		public int Id { get; init; }
	}

	private sealed class Derived : Base;
}
