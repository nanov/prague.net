namespace Prague.Generated.Tests.Join;

using System.Runtime.CompilerServices;
using NUnit.Framework;
using Prague.Core;

/// <summary>
///   The linked join row (<see cref="Joined{TPrevious, TSlot}" />) against the flat <c>JoinResult</c> of the same joins:
///   same rows, same slots, same size, eager and frozen, and past the 15 joins the flat row stops at. The joins here are
///   written the way a generated join method writes them (<see cref="PragueJoins" />).
/// </summary>
[TestFixture]
public class JoinedRowTests {
	private AuthorCache _authors = null!;

	[SetUp]
	public void SetUp() {
		var registry = new DataCacheRegistryBuilder()
			.Register<AuthorCache>()
			.Register<BookCache>()
			.Register<AuthorProfileCache>()
			.Build();
		_authors = registry.GetCache<AuthorCache>();
		var books = registry.GetCache<BookCache>();
		var profiles = registry.GetCache<AuthorProfileCache>();
		for (var a = 0; a < 12; a++)
			_authors.AddOrUpdate(new Author { Id = a, Name = $"A{a}", Country = a % 2 == 0 ? "UK" : "US" });
		for (var b = 0; b < 40; b++)
			books.AddOrUpdate(new Book { Id = b, Title = $"B{b}", AuthorId = b % 9, Year = 1990 + b % 7 });
		for (var p = 0; p < 6; p++)
			profiles.AddOrUpdate(new AuthorProfile { Id = p, AuthorId = p, Bio = $"bio{p}", Website = "" });
	}

	// Every slot by position: books, profile, count, books, ... as each chain below joins them.
	private static List<string> Rows<TRow>(QueryResults<TRow> results, int joins) where TRow : struct, IJoinResult {
		using (results) {
			var rows = new List<string>();
			for (var i = 0; i < results.Count; i++) {
				var row = results[i];
				var text = $"{row.UnsafeGetLeft<Author>().Id}";
				for (var slot = 1; slot <= joins; slot++)
					switch ((slot - 1) % 3) {
						case 0:
							var ids = new List<int>();
							foreach (var book in row.TUnsafeGetValAt<QueryResults<Book>>(slot))
								ids.Add(book.Id);
							ids.Sort();
							text += $"|{string.Join(',', ids)}";
							break;
						case 1:
							text += $"|{row.TUnsafeGetValAt<AuthorProfile?>(slot)?.Id.ToString() ?? "-"}";
							break;
						default:
							text += $"|{row.TUnsafeGetValAt<int>(slot)}";
							break;
					}
				rows.Add(text);
			}
			rows.Sort(StringComparer.Ordinal);
			return rows;
		}
	}

	[Test]
	public void ThreeOuterJoins_Eager_MatchTheFlatRow() {
		var j1 = _authors.Query().Where(static a => a.Id > 1).JoinWithBook();
		var j2 = j1.BeforeJoin().JoinWithAuthorProfile().AfterJoin(j1);
		var j3 = j2.BeforeJoin().CountJoinWithBook().AfterJoin(j2);

		var linked = Rows(j3.ExecutePooled(), 3);

		Assert.That(linked, Has.Count.EqualTo(10));
		Assert.That(linked, Is.EqualTo(Rows(_authors.Query().Where(static a => a.Id > 1).JoinWithBook().JoinWithAuthorProfile().CountJoinWithBook().ExecutePooled(), 3)));
	}

	[Test]
	public void ThreeOuterJoins_Frozen_MatchTheFlatRow() {
		var j1 = _authors.Prepare<int>().Where(static a => a.Id > 1).JoinWithBook();
		var j2 = j1.BeforeJoin().JoinWithAuthorProfile().AfterJoin(j1);
		var j3 = j2.BeforeJoin().CountJoinWithBook().AfterJoin(j2);
		var linked = j3.BuildFrozen();
		var flat = _authors.Prepare<int>().Where(static a => a.Id > 1).JoinWithBook().JoinWithAuthorProfile().CountJoinWithBook().BuildFrozen();

		Assert.That(Rows(linked.ExecutePooled(0), 3), Is.EqualTo(Rows(flat.ExecutePooled(0), 3)));
		Assert.That(Rows(linked.Execute(0), 3), Is.EqualTo(Rows(flat.Execute(0), 3)));
	}

	[Test]
	public void ThreeInnerJoins_DropTheSameRows_EagerAndFrozen() {
		var j1 = _authors.Query().Where(static a => a.Id > 1).InnerJoinWithBook();
		var j2 = j1.BeforeJoin().InnerJoinWithAuthorProfile().AfterJoin(j1);
		var j3 = j2.BeforeJoin().InnerCountJoinWithBook().AfterJoin(j2);
		var expected = Rows(_authors.Query().Where(static a => a.Id > 1).InnerJoinWithBook().InnerJoinWithAuthorProfile().InnerCountJoinWithBook().ExecutePooled(), 3);
		var frozen = Frozen();

		Assert.That(expected, Has.Count.EqualTo(4));
		Assert.That(Rows(j3.ExecutePooled(), 3), Is.EqualTo(expected));
		Assert.That(Rows(frozen.ExecutePooled(0), 3), Is.EqualTo(expected));
		Assert.That(frozen.Count(0), Is.EqualTo(expected.Count));

		FrozenQuery<int, Joined<Joined<JoinResult<Author, QueryResults<Book>>, AuthorProfile?>, JoinCount<Book>>> Frozen() {
			var j1 = _authors.Prepare<int>().Where(static a => a.Id > 1).InnerJoinWithBook();
			var j2 = j1.BeforeJoin().InnerJoinWithAuthorProfile().AfterJoin(j1);
			var j3 = j2.BeforeJoin().InnerCountJoinWithBook().AfterJoin(j2);
			return j3.BuildFrozen();
		}
	}

	/// <summary>An author found by key: the frozen queries above scan every author, which the pipeline does not do.</summary>
	[Test]
	public void ThreeJoins_ThroughThePipeline_MatchTheEagerRows() {
		var o1 = _authors.Prepare<int>().WithId(static id => id).JoinWithBook();
		var o2 = o1.BeforeJoin().JoinWithAuthorProfile().AfterJoin(o1);
		var outer = o2.BeforeJoin().CountJoinWithBook().AfterJoin(o2).BuildFrozen();
		var i1 = _authors.Prepare<int>().WithId(static id => id).InnerJoinWithBook();
		var i2 = i1.BeforeJoin().InnerJoinWithAuthorProfile().AfterJoin(i1);
		var inner = i2.BeforeJoin().InnerCountJoinWithBook().AfterJoin(i2).BuildFrozen();

		Assert.That(new[] { outer.Explain(), inner.Explain() }, Has.All.Contain("executor: Pipeline"));
		for (var author = 0; author < 13; author++) {
			Assert.That(Rows(outer.ExecutePooled(author), 3), Is.EqualTo(Rows(_authors.Query().WithId(author).JoinWithBook().JoinWithAuthorProfile().CountJoinWithBook().ExecutePooled(), 3)));
			Assert.That(Rows(inner.ExecutePooled(author), 3), Is.EqualTo(Rows(_authors.Query().WithId(author).InnerJoinWithBook().InnerJoinWithAuthorProfile().InnerCountJoinWithBook().ExecutePooled(), 3)));
		}
	}

	[Test]
	public void EighteenJoins_RunPastTheFlatRowsLimit_EagerAndFrozen() {
		var j1 = _authors.Query().Where(static a => a.Id > 1).JoinWithBook();
		var j2 = j1.BeforeJoin().JoinWithAuthorProfile().AfterJoin(j1);
		var j3 = j2.BeforeJoin().CountJoinWithBook().AfterJoin(j2);
		var j4 = j3.BeforeJoin().JoinWithBook().AfterJoin(j3);
		var j5 = j4.BeforeJoin().JoinWithAuthorProfile().AfterJoin(j4);
		var j6 = j5.BeforeJoin().CountJoinWithBook().AfterJoin(j5);
		var j7 = j6.BeforeJoin().JoinWithBook().AfterJoin(j6);
		var j8 = j7.BeforeJoin().JoinWithAuthorProfile().AfterJoin(j7);
		var j9 = j8.BeforeJoin().CountJoinWithBook().AfterJoin(j8);
		var j10 = j9.BeforeJoin().JoinWithBook().AfterJoin(j9);
		var j11 = j10.BeforeJoin().JoinWithAuthorProfile().AfterJoin(j10);
		var j12 = j11.BeforeJoin().CountJoinWithBook().AfterJoin(j11);
		var j13 = j12.BeforeJoin().JoinWithBook().AfterJoin(j12);
		var j14 = j13.BeforeJoin().JoinWithAuthorProfile().AfterJoin(j13);
		var j15 = j14.BeforeJoin().CountJoinWithBook().AfterJoin(j14);
		var j16 = j15.BeforeJoin().JoinWithBook().AfterJoin(j15);
		var j17 = j16.BeforeJoin().JoinWithAuthorProfile().AfterJoin(j16);
		var j18 = j17.BeforeJoin().CountJoinWithBook().AfterJoin(j17);
		var rows = Rows(j18.ExecutePooled(), 18);
		var first3 = Rows(_authors.Query().Where(static a => a.Id > 1).JoinWithBook().JoinWithAuthorProfile().CountJoinWithBook().ExecutePooled(), 3);

		Assert.That(rows, Has.Count.EqualTo(10));
		// The chain repeats the same three joins, so every row repeats its first three slots six times.
		foreach (var row in rows) {
			var slots = row.Split('|');
			var three = string.Join('|', slots[1..4]);
			Assert.That(first3, Does.Contain($"{slots[0]}|{three}"));
			Assert.That(string.Join('|', slots[1..]), Is.EqualTo(string.Join('|', Enumerable.Repeat(three, 6))));
		}
		Assert.That(FrozenRows(), Is.EqualTo(rows));

		List<string> FrozenRows() {
			var j1 = _authors.Prepare<int>().Where(static a => a.Id > 1).JoinWithBook();
			var j2 = j1.BeforeJoin().JoinWithAuthorProfile().AfterJoin(j1);
			var j3 = j2.BeforeJoin().CountJoinWithBook().AfterJoin(j2);
			var j4 = j3.BeforeJoin().JoinWithBook().AfterJoin(j3);
			var j5 = j4.BeforeJoin().JoinWithAuthorProfile().AfterJoin(j4);
			var j6 = j5.BeforeJoin().CountJoinWithBook().AfterJoin(j5);
			var j7 = j6.BeforeJoin().JoinWithBook().AfterJoin(j6);
			var j8 = j7.BeforeJoin().JoinWithAuthorProfile().AfterJoin(j7);
			var j9 = j8.BeforeJoin().CountJoinWithBook().AfterJoin(j8);
			var j10 = j9.BeforeJoin().JoinWithBook().AfterJoin(j9);
			var j11 = j10.BeforeJoin().JoinWithAuthorProfile().AfterJoin(j10);
			var j12 = j11.BeforeJoin().CountJoinWithBook().AfterJoin(j11);
			var j13 = j12.BeforeJoin().JoinWithBook().AfterJoin(j12);
			var j14 = j13.BeforeJoin().JoinWithAuthorProfile().AfterJoin(j13);
			var j15 = j14.BeforeJoin().CountJoinWithBook().AfterJoin(j14);
			var j16 = j15.BeforeJoin().JoinWithBook().AfterJoin(j15);
			var j17 = j16.BeforeJoin().JoinWithAuthorProfile().AfterJoin(j16);
			var j18 = j17.BeforeJoin().CountJoinWithBook().AfterJoin(j17);
			return Rows(j18.BuildFrozen().ExecutePooled(0), 18);
		}
	}

	[Test]
	public void SortedAndSliced_KeepsTheOrder() {
		var j1 = _authors.Query().Where(static a => a.Id > 1).Sort(Comparer<Author>.Create(static (a, b) => b.Id.CompareTo(a.Id))).JoinWithBook();
		var j2 = j1.BeforeJoin().JoinWithAuthorProfile().AfterJoin(j1);
		var j3 = j2.BeforeJoin().CountJoinWithBook().AfterJoin(j2);
		using var page = j3.ExecutePooled(2, 3);

		var ids = new List<int>();
		foreach (var row in page)
			ids.Add(row.Previous.Previous.Left.Id);
		Assert.That(ids, Is.EqualTo(new[] { 9, 8, 7 }));
	}

	[Test]
	public void Row_IsAsLargeAsTheFlatRow() {
		var linked = Unsafe.SizeOf<Joined<Joined<JoinResult<Author, QueryResults<Book>>, AuthorProfile?>, JoinCount<Book>>>();

		Assert.That(linked, Is.EqualTo(Unsafe.SizeOf<JoinResult<Author, QueryResults<Book>, AuthorProfile?, JoinCount<Book>>>()));
	}
}
