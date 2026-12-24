namespace Prague.Core.Tests.Primitives;

using System.Runtime.CompilerServices;
using Prague.Core;

[TestFixture]
public class PragueCollectionsTests {
	[Test]
	public void Default_IsAnEmptyCollection() {
		PragueList<string> list = default;
		PragueArray<byte> array = default;
		var seen = 0;
		foreach (var _ in list)
			seen++;
		foreach (var _ in array)
			seen++;

		Assert.Multiple(() => {
			Assert.That(list.Count, Is.Zero);
			Assert.That(list.IsEmpty, Is.True);
			Assert.That(array.Length, Is.Zero);
			Assert.That(seen, Is.Zero);
			Assert.That(list.ToList(), Is.Empty);
			Assert.That(array.ToArray(), Is.Empty);
			Assert.That(list.AsEnumerable().Any(), Is.False);
			Assert.That(() => list[0], Throws.TypeOf<IndexOutOfRangeException>());
			Assert.That(() => array[0], Throws.TypeOf<IndexOutOfRangeException>());
		});
	}

	[Test]
	public void Empty_EqualsDefault() {
		PragueList<int> list = [];
		Assert.Multiple(() => {
			Assert.That(list == default, Is.True);
			Assert.That(PragueCollectionsMarshal.AsPragueList<int>([]) == default, Is.True);
			Assert.That(PragueCollectionsMarshal.AsPragueArray<int>(null) == default, Is.True);
		});
	}

	[Test]
	public void CollectionExpression_IndexerAndEnumeration_KeepOrder() {
		int[] rest = [2, 3];
		PragueList<int> list = [1, .. rest];
		PragueArray<int> array = [1, .. rest];
		var fromList = new List<int>();
		foreach (var item in list)
			fromList.Add(item);

		Assert.Multiple(() => {
			Assert.That(fromList, Is.EqualTo(new[] { 1, 2, 3 }));
			Assert.That(list[2], Is.EqualTo(3));
			Assert.That(list is [1, .., 3], Is.True);
			Assert.That(array.Length, Is.EqualTo(3));
			Assert.That(array.AsSpan().SequenceEqual([1, 2, 3]), Is.True);
			Assert.That(() => list[3], Throws.TypeOf<IndexOutOfRangeException>());
		});
	}

	[Test]
	public void Create_CopiesItsSource() {
		int[] source = [1, 2];
		var list = PragueList.Create<int>(source);
		var array = PragueArray.Create<int>(source);
		source[0] = 99;

		Assert.That((list[0], array[0]), Is.EqualTo((1, 1)));
	}

	[Test]
	public void ToListAndToArray_AreCopies() {
		PragueList<int> list = [1, 2];
		PragueArray<int> array = [1, 2];
		var mutable = list.ToList();
		mutable[0] = 99;
		mutable.Add(3);
		array.ToArray()[0] = 99;
		list.ToArray()[0] = 99;

		Assert.Multiple(() => {
			Assert.That(mutable, Is.EqualTo(new[] { 99, 2, 3 }));
			Assert.That(list.AsSpan().ToArray(), Is.EqualTo(new[] { 1, 2 }));
			Assert.That(array.AsSpan().ToArray(), Is.EqualTo(new[] { 1, 2 }));
		});
	}

	[Test]
	public void AsInterface_WorksWithLinqAndExistingParameters() {
		PragueList<int> list = [1, 2, 3];
		IReadOnlyList<int> asInterface = list;
		IReadOnlyList<int> arrayAsInterface = (PragueArray<int>)[4, 5];

		Assert.Multiple(() => {
			Assert.That((asInterface.Count, asInterface[1]), Is.EqualTo((3, 2)));
			Assert.That((arrayAsInterface.Count, arrayAsInterface[1]), Is.EqualTo((2, 5)));
			Assert.That(list.Where(x => x > 1).Sum(), Is.EqualTo(5));
		});
	}

	[Test]
	public async Task Foreach_BodyMayAwait() {
		PragueList<int> list = [1, 2, 3];
		var sum = 0;
		foreach (var item in list) {
			await Task.Yield();
			sum += item;
		}

		Assert.That(sum, Is.EqualTo(6));
	}

	[Test]
	public void Equality_IsTheSameArray() {
		PragueList<int> list = [1, 2];
		var same = list;
		PragueList<int> equalElements = [1, 2];

		Assert.Multiple(() => {
			Assert.That(list == same, Is.True);
			Assert.That(list.GetHashCode(), Is.EqualTo(same.GetHashCode()));
			Assert.That(list == equalElements, Is.False);
		});
	}

	[Test]
	public void Marshal_DoesNotCopy() {
		int[] items = [1, 2];
		Assert.Multiple(() => {
			Assert.That(PragueCollectionsMarshal.AsArray(PragueCollectionsMarshal.AsPragueList(items)), Is.SameAs(items));
			Assert.That(PragueCollectionsMarshal.AsArray(PragueCollectionsMarshal.AsPragueArray(items)), Is.SameAs(items));
			Assert.That(PragueCollectionsMarshal.AsArray(default(PragueList<int>)), Is.Empty);
		});
	}

	[Test]
	public void ReadingAllocatesNothing_AndTheStructIsOneReference() {
		PragueList<string> list = ["a", "b", "c"];
		var length = Read(list);
		var before = GC.GetAllocatedBytesForCurrentThread();
		for (var i = 0; i < 1000; i++)
			length += Read(list);
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

		Assert.Multiple(() => {
			Assert.That(length, Is.EqualTo(6006));
			Assert.That(allocated, Is.Zero);
			Assert.That(Unsafe.SizeOf<PragueList<string>>(), Is.EqualTo(IntPtr.Size));
			Assert.That(Unsafe.SizeOf<PragueArray<byte>>(), Is.EqualTo(IntPtr.Size));
		});
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static int Read(PragueList<string> list) {
		var total = 0;
		foreach (var item in list)
			total += item.Length;
		for (var i = 0; i < list.Count; i++)
			total += list[i].Length;
		return total;
	}
}
