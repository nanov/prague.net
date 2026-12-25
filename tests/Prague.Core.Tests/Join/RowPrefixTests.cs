namespace Prague.Core.Tests.Join;

using Prague.Core.Collections;
using Infrastructure;

/// <summary>A sort between two joins: the comparer takes the row without the later joins, read in place or copied once.</summary>
[TestFixture]
public class RowPrefixTests {
	private readonly struct Link;

	[Test]
	public void ALinkedRow_HoldsEveryShorterOne_AtAnyDepth() {
		Assert.That((long)RowPrefix<Joined<Joined<JoinResult<string, int>, string>, string>, JoinResult<string, int>>.Offset, Is.Not.Negative);
		Assert.That((long)RowPrefix<Joined<Joined<JoinRoot<string>, int, Link>, string, Link>, Joined<JoinRoot<string>, int, Link>>.Offset, Is.Not.Negative);
	}

	[Test]
	public void AFlatRow_IsReadInPlace_OnlyWhenThePositionsAgree() {
		Assert.That((long)RowPrefix<JoinResult<string, string, QueryResults<string>>, JoinResult<string, string>>.Offset, Is.Zero);
		// The later reference is laid out before the list.
		Assert.That((long)RowPrefix<JoinResult<string, QueryResults<string>, string>, JoinResult<string, QueryResults<string>>>.Offset, Is.EqualTo(-1));
	}

	private readonly struct ByRight : IComparer<JoinResult<string, int>> {
		public int Compare(JoinResult<string, int> x, JoinResult<string, int> y) => x.Right != y.Right ? x.Right.CompareTo(y.Right) : x.Left.Length.CompareTo(y.Left.Length);
	}

	private readonly struct ByRightText : IComparer<JoinResult<string, string>> {
		public int Compare(JoinResult<string, string> x, JoinResult<string, string> y) => string.CompareOrdinal(x.Right, y.Right);
	}

	private readonly struct BySlot : IComparer<Joined<JoinRoot<string>, int, Link>> {
		public int Compare(Joined<JoinRoot<string>, int, Link> x, Joined<JoinRoot<string>, int, Link> y) => x.Slot.CompareTo(y.Slot);
	}

	private static TFull Row<TFull>(string left, params object[] slots) where TFull : struct, IJoinResult {
		var row = default(TFull);
		row.UnsafeGetLeft<string>() = left;
		for (var i = 0; i < slots.Length; i++)
			if (slots[i] is int number)
				row.TUnsafeGetValAt<int>(i + 1) = number;
			else
				row.TUnsafeGetValAt<string>(i + 1) = (string)slots[i];
		return row;
	}

	private static void AssertSorted<TFull, TRow, TComparer>(TComparer comparer, int count, int skip, int take, Func<int, object[]> slots, Func<int, int> sortKey)
		where TFull : struct, IJoinResult
		where TRow : struct, IJoinResult
		where TComparer : struct, IComparer<TRow> => LeakAssert.Balanced(() => {
		var rows = new ValueDictionary<int, TFull, DefaultKeyComparer<int>>(true, count);
		try {
			for (var i = 0; i < count; i++)
				rows.Add(i, Row<TFull>("a", slots(i)));
			RowPrefix<TFull, TRow>.Sort<int, TRow, TComparer>(ref rows, comparer, skip, take);

			var expected = Enumerable.Range(0, count).OrderBy(sortKey).Skip(skip).Take(take).ToArray(); // stable
			Assert.That(rows.Keys.ToArray(), Is.EqualTo(expected));
			foreach (var key in expected) {
				Assert.That(rows.TryGetValue(key, out var row), Is.True);
				Assert.That(row, Is.EqualTo(Row<TFull>("a", slots(key))), "the row moved with its key");
			}
		} finally {
			rows.Dispose(true);
		}
	});

	// 32 rows and fewer take another path in the in-place sort.
	[Test, Combinatorial]
	public void Rows_AreSortedByTheShorterRow([Values(0, 1, 2, 20, 500)] int count, [Values(0, 7)] int skip, [Values(5, int.MaxValue)] int take) {
		static int Key(int i) => i * 7919 % 13;
		var text = Enumerable.Range(0, 13).Select(static i => i.ToString("00")).ToArray();

		AssertSorted<JoinResult<string, int, string>, JoinResult<string, int>, ByRight>(default, count, skip, take, i => [Key(i), text[i % 13]], Key);
		AssertSorted<JoinResult<string, string, int>, JoinResult<string, string>, ByRightText>(default, count, skip, take, i => [text[Key(i)], i], Key);
		AssertSorted<Joined<Joined<Joined<JoinRoot<string>, int, Link>, string, Link>, int>, Joined<JoinRoot<string>, int, Link>, BySlot>(default, count, skip, take, i => [Key(i), text[i % 13], i], Key);
	}

	private readonly struct Throwing : IComparer<JoinResult<string, QueryResults<string>>> {
		public int Compare(JoinResult<string, QueryResults<string>> x, JoinResult<string, QueryResults<string>> y) => throw new InvalidOperationException("compare");
	}

	[Test]
	public void AComparerThatThrows_LeavesNoBufferRented() => LeakAssert.Balanced(() => {
		var rows = new ValueDictionary<int, JoinResult<string, QueryResults<string>, string>, DefaultKeyComparer<int>>(true, 40);
		for (var i = 0; i < 40; i++)
			rows.Add(i, default);
		try {
			RowPrefix<JoinResult<string, QueryResults<string>, string>, JoinResult<string, QueryResults<string>>>.Sort<int, JoinResult<string, QueryResults<string>>, Throwing>(ref rows, default, 0, 5);
			Assert.Fail("the comparer's exception was lost");
		} catch (InvalidOperationException) {
			// expected
		} finally {
			rows.Dispose(true);
		}
	});
}
