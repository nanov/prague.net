namespace Prague.Core.Tests.Join;

using Prague.Core;
using Prague.Core.Tests.Infrastructure;
using NUnit.Framework;

// The eager inner phase reserves a result row and binds its left in one step: the left is read from the
// store when the row is created, not in a base read afterwards. So a left a concurrent writer removes after
// its row exists stays in the result of the query that matched it, and no row is ever handed out with a
// default Left (the production failure: a NullReferenceException on row.Left, Count > TotalCount).
//
// The removal is made deterministic the way a concurrent writer would land it: from inside the join's own
// right-side Where predicate, which the paired walk calls just before it delivers that right. When the
// predicate fires for a second right, the first right's rows already exist.
[TestFixture]
public class InnerJoinLeftBoundAtReservationCoreTests {
	public enum Run { Execute, Pooled, Cloned }

	private const string Shelf = "shelf";
	private const int ShelfNo = 1;

	// Left-symmetric family (the production shape: a ManyToOne foreign key).
	private InMemoryDataCache<int, SymBook> _books = null!;
	private InMemoryDataCache<string, SymCountry> _countries = null!;
	private CacheSymmetricKeyValueListIndex<int, SymBook, string> _bookCountry = null!;
	private CacheKeyValueListIndex<int, SymBook, string> _bookByTitle = null!;
	// Every book under one int key: a prepared query's argument must be a struct.
	private CacheKeyValueListIndex<int, SymBook, int> _bookByShelfNo = null!;
	// A reference right every book has, keyed by the book id: the first, PK-to-PK link of the chained cases.
	private InMemoryDataCache<int, SelLeft> _everyBook = null!;

	// PK-to-PK family and the chained cases.
	private InMemoryDataCache<int, SrLeft> _lefts = null!;
	private InMemoryDataCache<int, SelLeft> _rights = null!;
	private CacheKeyValueListIndex<int, SrLeft, int> _leftByGroup = null!;

	// Per-candidate families: JoinMany and the count join.
	private InMemoryDataCache<int, MnAuthor> _authors = null!;
	private InMemoryDataCache<int, MnBook> _authorBooks = null!;
	private CacheKeyValueListIndex<int, MnBook, int> _bookByAuthor = null!;
	private CacheKeyValueListIndex<int, MnAuthor, int> _authorByShelfNo = null!;

	[SetUp]
	public void SetUp() {
		_books = new InMemoryDataCache<int, SymBook>();
		_countries = new InMemoryDataCache<string, SymCountry>();
		_bookCountry = _books.CacheSymmetricKeyValueListIndex<string>(static (_, v) => v.Country);
		_bookByTitle = _books.CacheKeyValueListIndex<string>(static (_, v) => v.Title);
		_bookByShelfNo = _books.CacheKeyValueListIndex<int>(static (_, _) => ShelfNo);
		_countries.AddOrUpdate("GB", new SymCountry { Code = "GB", Name = "United Kingdom", Numeric = 44 });
		_countries.AddOrUpdate("US", new SymCountry { Code = "US", Name = "United States", Numeric = 1 });
		// Books 1 and 3 share GB, 2 is US, 4 has a country nobody holds.
		_books.AddOrUpdate(1, new SymBook { Id = 1, Title = Shelf, Country = "GB" });
		_books.AddOrUpdate(2, new SymBook { Id = 2, Title = Shelf, Country = "US" });
		_books.AddOrUpdate(3, new SymBook { Id = 3, Title = Shelf, Country = "GB" });
		_books.AddOrUpdate(4, new SymBook { Id = 4, Title = Shelf, Country = "XX" });

		_everyBook = new InMemoryDataCache<int, SelLeft>();
		for (var i = 1; i <= 4; i++)
			_everyBook.AddOrUpdate(i, new SelLeft { Id = i, Name = "B" + i });

		_lefts = new InMemoryDataCache<int, SrLeft>();
		_leftByGroup = _lefts.CacheKeyValueListIndex<int>(static (_, v) => v.Group);
		_rights = new InMemoryDataCache<int, SelLeft>();
		for (var i = 1; i <= 4; i++) {
			_lefts.AddOrUpdate(i, new SrLeft { Id = i, Group = 7, Code = i });
			_rights.AddOrUpdate(i, new SelLeft { Id = i, Name = $"R{i}" });
		}

		_authors = new InMemoryDataCache<int, MnAuthor>();
		_authorByShelfNo = _authors.CacheKeyValueListIndex<int>(static (_, _) => ShelfNo);
		_authorBooks = new InMemoryDataCache<int, MnBook>();
		_bookByAuthor = _authorBooks.CacheKeyValueListIndex<int>(static (_, v) => v.AuthorId);
		// Authors 1..4, two books each except author 4, who has none.
		for (var a = 1; a <= 4; a++) {
			_authors.AddOrUpdate(a, new MnAuthor { Id = a, Name = "A" + a });
			if (a == 4)
				continue;
			_authorBooks.AddOrUpdate(a * 10, new MnBook { Id = a * 10, AuthorId = a, Title = "first" });
			_authorBooks.AddOrUpdate(a * 10 + 1, new MnBook { Id = a * 10 + 1, AuthorId = a, Title = "second" });
		}
	}

	// A GB book when GB was delivered first, the US book otherwise: one whose row already exists when the
	// second country's predicate runs.
	private static int ABookOf(string country) => country == "GB" ? 1 : 2;

	// ── Left-symmetric: removed after the row exists ─────────────────────────────

	[TestCase(Run.Execute)]
	[TestCase(Run.Pooled)]
	[TestCase(Run.Cloned)]
	public void LeftSym_LeftRemovedAfterItsRowWasReserved_IsStillReturned(Run run) {
		string? first = null;
		var removedId = 0;
		SymBook? removed = null;
		var query = _books.Query().InnerJoinOne(_bookCountry, _countries, q => q.Where(country => {
			if (first is null) {
				first = country.Code;
			} else if (removedId == 0) {
				removedId = ABookOf(first);
				_books.TryGet(removedId, out removed);
				_books.Remove(removedId);
			}

			return true;
		}));

		var rows = run switch {
			Run.Pooled => query.ExecutePooled(),
			Run.Cloned => query.ExecuteCloned(),
			_ => query.Execute(),
		};
		try {
			Assert.That(removedId, Is.Not.Zero, "the hook ran");
			Assert.That(rows.Count, Is.EqualTo(3));
			Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
			Assert.That(rows.All(static r => r.Left is not null && r.Right is not null), Is.True, "no row without its left");
			Assert.That(rows.Select(static r => r.Left.Id), Is.EquivalentTo(new[] { 1, 2, 3 }));
			Assert.That(rows.All(static r => r.Left.Country == r.Right!.Code), Is.True);

			var kept = rows.Single(r => r.Left.Id == removedId).Left;
			if (run == Run.Cloned)
				Assert.That(kept, Is.Not.SameAs(removed), "ExecuteCloned hands out a clone");
			else
				Assert.That(kept, Is.SameAs(removed), "the row carries the instance the query read");
			Assert.That(kept.CacheEquals(removed), Is.True);
		} finally {
			if (run == Run.Pooled)
				rows.Dispose();
		}

		// A query that starts after the removal does not see it.
		var after = _books.Query().InnerJoinOne(_bookCountry, _countries).Execute();
		Assert.That(after.Select(static r => r.Left.Id), Is.EquivalentTo(new[] { 1, 2, 3 }.Except([removedId])));
	}

	[Test]
	public void LeftSym_IndexSeededLeft_LeftRemovedAfterItsRowWasReserved_IsStillReturned() {
		string? first = null;
		var removedId = 0;
		using var rows = _books.Query().UseIndex(_bookByTitle, Shelf)
			.InnerJoinOne(_bookCountry, _countries, q => q.Where(country => {
				if (first is null) {
					first = country.Code;
				} else if (removedId == 0) {
					removedId = ABookOf(first);
					_books.Remove(removedId);
				}

				return true;
			}))
			.ExecutePooled();

		Assert.That(removedId, Is.Not.Zero, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(3));
		Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
		Assert.That(rows.All(static r => r.Left is not null), Is.True);
		Assert.That(rows.Select(static r => r.Left.Id), Is.EquivalentTo(new[] { 1, 2, 3 }));
	}

	[Test]
	public void LeftSym_LeftRemovedBeforeItsBucketIsDelivered_HasNoRow() {
		// The first country's predicate removes a book of the OTHER country: its row was never reserved,
		// the query only held its key.
		var removedId = 0;
		using var rows = _books.Query().InnerJoinOne(_bookCountry, _countries, q => q.Where(country => {
			if (removedId == 0) {
				removedId = country.Code == "GB" ? 2 : 1;
				_books.Remove(removedId);
			}

			return true;
		})).ExecutePooled();

		Assert.That(rows.Count, Is.EqualTo(2));
		Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
		Assert.That(rows.All(static r => r.Left is not null), Is.True);
		Assert.That(rows.Select(static r => r.Left.Id), Is.EquivalentTo(new[] { 1, 2, 3 }.Except([removedId])));
	}

	// ── Left-symmetric: replaced after the row exists ────────────────────────────

	[Test]
	public void LeftSym_LeftReplacedAfterItsRowWasReserved_RowKeepsTheInstanceItRead() {
		string? first = null;
		var replacedId = 0;
		SymBook? original = null;
		using var rows = _books.Query().InnerJoinOne(_bookCountry, _countries, q => q.Where(country => {
			if (first is null) {
				first = country.Code;
			} else if (replacedId == 0) {
				replacedId = ABookOf(first);
				_books.TryGet(replacedId, out original);
				_books.AddOrUpdate(replacedId, new SymBook { Id = replacedId, Title = "second edition", Country = first });
			}

			return true;
		})).ExecutePooled();

		Assert.That(rows.Count, Is.EqualTo(3));
		Assert.That(rows.Single(r => r.Left.Id == replacedId).Left, Is.SameAs(original));

		// The next query reads the store again.
		var after = _books.Query().InnerJoinOne(_bookCountry, _countries).Execute();
		Assert.That(after.Single(r => r.Left.Id == replacedId).Left.Title, Is.EqualTo("second edition"));
	}

	// ── Left-symmetric under a left Where ────────────────────────────────────────

	[TestCase(false)]
	[TestCase(true)]
	public void LeftSym_UnderALeftWhere_ARowReservedThenRemovedOrMadeToFailTheFilter_IsStillReturned(bool replace) {
		string? first = null;
		var touchedId = 0;
		using var rows = _books.Query().Where(static b => b.Title == Shelf)
			.InnerJoinOne(_bookCountry, _countries, q => q.Where(country => {
				if (first is null) {
					first = country.Code;
				} else if (touchedId == 0) {
					touchedId = ABookOf(first);
					if (replace)
						_books.AddOrUpdate(touchedId, new SymBook { Id = touchedId, Title = "withdrawn", Country = first });
					else
						_books.Remove(touchedId);
				}

				return true;
			}))
			.ExecutePooled();

		Assert.That(touchedId, Is.Not.Zero, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(3));
		Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
		Assert.That(rows.Select(static r => r.Left.Id), Is.EquivalentTo(new[] { 1, 2, 3 }));
		// Every left in the result is one the Where accepted when the query read it.
		Assert.That(rows.All(static r => r.Left.Title == Shelf), Is.True);
	}

	[Test]
	public void LeftSym_UnderALeftWhere_ALeftTheFilterRejects_HasNoRow() {
		_books.AddOrUpdate(3, new SymBook { Id = 3, Title = "elsewhere", Country = "GB" });

		using var rows = _books.Query().Where(static b => b.Title == Shelf).InnerJoinOne(_bookCountry, _countries).ExecutePooled();

		Assert.That(rows.Select(static r => r.Left.Id), Is.EquivalentTo(new[] { 1, 2 }));
		Assert.That(rows.TotalCount, Is.EqualTo(2));
	}

	// ── PK-to-PK ─────────────────────────────────────────────────────────────────

	[Test]
	public void PkToPk_LeftRemovedAfterItsRowWasReserved_IsStillReturned() {
		var previous = 0;
		var removedId = 0;
		using var rows = _lefts.Query().InnerJoinOne(_rights, q => q.Where(right => {
			if (previous != 0 && removedId == 0) {
				removedId = previous;
				_lefts.Remove(removedId);
			}

			previous = right.Id;
			return true;
		})).ExecutePooled();

		Assert.That(removedId, Is.Not.Zero, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(4));
		Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
		Assert.That(rows.All(static r => r.Left is not null), Is.True);
		Assert.That(rows.All(static r => r.Left.Id == r.Right!.Id), Is.True);
		Assert.That(_lefts.TryGet(removedId, out _), Is.False, "it is gone from the cache");
	}

	// The left is removed by the predicate of its OWN right, i.e. just before its row would be reserved: the
	// query held only the key, so there is no row — and no row with a default left either. Left 2 is stored
	// as a default struct on purpose: a stored default is a value, not a miss, and must come back.
	[TestCase(false)]
	[TestCase(true)]
	public void PkToPk_LeftRemovedJustBeforeItsOwnReservation_HasNoRow_AndAStoredDefaultStructLeftIsKept(bool filtered) {
		var left = new InMemoryDataCache<int, SrStruct>();
		left.AddOrUpdate(1, new SrStruct { Id = 1 });
		left.AddOrUpdate(2, default(SrStruct));
		left.AddOrUpdate(3, new SrStruct { Id = 3 });

		var query = left.Query();
		if (filtered)
			query = query.Where(static item => item.Id != 3);

		using var rows = query.InnerJoinOne(_rights, q => q.Where(right => {
			if (right.Id == 1)
				left.Remove(1);
			return true;
		})).ExecutePooled();

		Assert.That(rows.Count, Is.EqualTo(filtered ? 1 : 2));
		Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
		Assert.That(rows.Single(static r => r.Right!.Id == 2).Left, Is.EqualTo(default(SrStruct)));
		Assert.That(rows.Any(static r => r.Right!.Id == 1), Is.False);
	}

	// ── Chained inner joins ──────────────────────────────────────────────────────

	[TestCase(true)]
	[TestCase(false)]
	public void Chained_LeftRemovedAfterTheFirstJoinReservedIt_SurvivesExactlyWhenTheSecondJoinMatchesIt(bool secondMatches) {
		// The second join's predicate runs after every row of the first join exists.
		var removed = false;
		using var rows = _lefts.Query().InnerJoinOne(_rights).InnerJoinOne(_rights, q => q.Where(right => {
			if (!removed) {
				removed = true;
				_lefts.Remove(1);
			}

			return secondMatches || right.Id != 1;
		})).ExecutePooled();

		Assert.That(removed, Is.True, "the hook ran");
		Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
		Assert.That(rows.All(static r => r.Left is not null && r.Right is not null && r.Right2 is not null), Is.True);
		Assert.That(rows.Select(static r => r.Left.Id), Is.EquivalentTo(secondMatches ? new[] { 1, 2, 3, 4 } : new[] { 2, 3, 4 }));
	}

	// ── JoinMany and the count join: a row per candidate, bound when it is reserved ──

	[Test]
	public void InnerJoinMany_LeftRemovedWhileItsRightsAreDelivered_IsStillReturned() {
		var removed = false;
		using var rows = _authors.Query().InnerJoinMany(_authorBooks, _bookByAuthor, q => q.Where(_ => {
			if (!removed) {
				removed = true;
				_authors.Remove(2);
			}

			return true;
		})).ExecutePooled();

		Assert.That(removed, Is.True, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(3), "author 4 has no book");
		Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
		Assert.That(rows.All(static r => r.Left is not null), Is.True);
		Assert.That(rows.Select(static r => r.Left.Id), Is.EquivalentTo(new[] { 1, 2, 3 }));
		Assert.That(rows.All(static r => r.Right.Count == 2 && r.Right.All(b => b.AuthorId == r.Left.Id)), Is.True);
	}

	[Test]
	public void InnerJoinManyThroughALeftSymmetricIndex_LeftRemovedWhileItsRightsAreDelivered_IsStillReturned() {
		var authors = new InMemoryDataCache<int, MlsAuthor>();
		var authorCountry = authors.CacheSymmetricKeyValueListIndex<string>(static (_, v) => v.Country);
		var books = new InMemoryDataCache<int, MlsBook>();
		var bookCountry = books.CacheKeyValueListIndex<string>(static (_, v) => v.Country);
		authors.AddOrUpdate(1, new MlsAuthor { Id = 1, Country = "UK", Name = "Tolkien" });
		authors.AddOrUpdate(2, new MlsAuthor { Id = 2, Country = "UK", Name = "Lewis" });
		authors.AddOrUpdate(3, new MlsAuthor { Id = 3, Country = "US", Name = "Asimov" });
		books.AddOrUpdate(101, new MlsBook { Id = 101, Country = "UK", Title = "Hobbit" });
		books.AddOrUpdate(201, new MlsBook { Id = 201, Country = "US", Title = "Foundation" });

		var removed = false;
		using var rows = authors.Query().InnerJoinMany(authorCountry, books, bookCountry, q => q.Where(_ => {
			if (!removed) {
				removed = true;
				authors.Remove(2);
			}

			return true;
		})).ExecutePooled();

		Assert.That(removed, Is.True, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(3));
		Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
		Assert.That(rows.All(static r => r.Left is not null && r.Right.Count == 1 && r.Right[0].Country == r.Left.Country), Is.True);
		Assert.That(rows.Select(static r => r.Left.Id), Is.EquivalentTo(new[] { 1, 2, 3 }));
	}

	[Test]
	public void InnerJoinManyCollection_LeftRemovedWhileItsRightsAreDelivered_IsStillReturned() {
		var tags = new InMemoryDataCache<int, MnTag>();
		var taggedBooks = new InMemoryDataCache<int, MnTaggedBook>();
		var bookTags = taggedBooks.CacheCollectionSymmetricKeyValueListIndex<int>(static (_, b) => b.TagIds);
		tags.AddOrUpdate(10, new MnTag { Id = 10, Name = "fantasy" });
		tags.AddOrUpdate(20, new MnTag { Id = 20, Name = "classic" });
		taggedBooks.AddOrUpdate(1, new MnTaggedBook { Id = 1, Title = "Hobbit", TagIds = [10, 20] });
		taggedBooks.AddOrUpdate(2, new MnTaggedBook { Id = 2, Title = "LOTR", TagIds = [10] });

		var removed = false;
		using var rows = tags.Query().InnerJoinManyCollection(taggedBooks, bookTags, q => q.Where(_ => {
			if (!removed) {
				removed = true;
				tags.Remove(20);
			}

			return true;
		})).ExecutePooled();

		Assert.That(removed, Is.True, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(2));
		Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
		Assert.That(rows.All(static r => r.Left is not null && r.Right.Count > 0), Is.True);
		Assert.That(rows.Select(static r => r.Left.Id), Is.EquivalentTo(new[] { 10, 20 }));
	}

	[Test]
	public void InnerCountJoin_LeftRemovedWhileItsRightsAreCounted_IsStillReturned() {
		var removed = false;
		using var rows = _authors.Query().InnerCountJoin(_authorBooks, _bookByAuthor, q => q.Where(_ => {
			if (!removed) {
				removed = true;
				_authors.Remove(2);
			}

			return true;
		})).ExecutePooled();

		Assert.That(removed, Is.True, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(3));
		Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
		Assert.That(rows.All(static r => r.Left is not null && r.Right == 2), Is.True);
		Assert.That(rows.Select(static r => r.Left.Id), Is.EquivalentTo(new[] { 1, 2, 3 }));
	}

	// ── A left gone at its reservation: no row, on the families that reserve a row per candidate ──
	//
	// The left Where is the hook here: it runs while the index-seeded candidates are filtered, before the inner
	// phase. It removes a left the query has already kept the key of, so the inner phase comes to reserve a
	// row for a left that is no longer in the store.

	[Test]
	public void InnerJoinMany_LeftGoneAtItsReservation_HasNoRow() {
		var gone = 0;
		var removed = false;
		using var rows = _authors.Query().UseIndex(_authorByShelfNo, ShelfNo)
			.Where(author => {
				if (gone == 0 && author.Id != 4) {
					gone = author.Id;
				} else if (gone != 0 && !removed) {
					removed = true;
					_authors.Remove(gone);
				}

				return true;
			})
			.InnerJoinMany(_authorBooks, _bookByAuthor)
			.ExecutePooled();

		Assert.That(removed, Is.True, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(2));
		Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
		Assert.That(rows.All(static r => r.Left is not null && r.Right.Count == 2), Is.True);
		Assert.That(rows.Select(static r => r.Left.Id), Is.EquivalentTo(new[] { 1, 2, 3 }.Except([gone])));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void InnerCountJoin_LeftGoneAtItsReservation_HasNoRow(bool filtered) {
		var gone = 0;
		var removed = false;
		var query = _authors.Query().UseIndex(_authorByShelfNo, ShelfNo)
			.Where(author => {
				if (gone == 0 && author.Id != 4) {
					gone = author.Id;
				} else if (gone != 0 && !removed) {
					removed = true;
					_authors.Remove(gone);
				}

				return true;
			});

		using var rows = filtered
			? query.InnerCountJoin(_authorBooks, _bookByAuthor, static q => q.Where(static _ => true)).ExecutePooled()
			: query.InnerCountJoin(_authorBooks, _bookByAuthor).ExecutePooled();

		Assert.That(removed, Is.True, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(2));
		Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
		Assert.That(rows.All(static r => r.Left is not null && r.Right == 2), Is.True);
		Assert.That(rows.Select(static r => r.Left.Id), Is.EquivalentTo(new[] { 1, 2, 3 }.Except([gone])));
	}

	// A key selector folding two lefts onto one right takes the match-map path: matches are recorded during
	// the walk and the rows are reserved afterwards, each through the same accessor.
	[Test]
	public void SharedRightSelector_LeftGoneAtItsReservation_HasNoRow() {
		var gone = 0;
		var removed = false;
		using var rows = _lefts.Query().UseIndex(_leftByGroup, 7)
			.Where(left => {
				if (gone == 0) {
					gone = left.Id;
				} else if (!removed) {
					removed = true;
					_lefts.Remove(gone);
				}

				return true;
			})
			.InnerJoinOne(static (int id) => (id + 1) / 2, _rights)
			.ExecutePooled();

		Assert.That(removed, Is.True, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(3));
		Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
		Assert.That(rows.All(static r => r.Left is not null && r.Right is not null && r.Right.Id == (r.Left.Id + 1) / 2), Is.True);
		Assert.That(rows.Select(static r => r.Left.Id), Is.EquivalentTo(new[] { 1, 2, 3, 4 }.Except([gone])));
	}

	// The left Where runs on the value that goes into the row: a left replaced, just before its reservation,
	// by a value the filter rejects gets no row.
	[Test]
	public void PkToPk_UnderALeftWhere_ALeftMadeToFailTheFilterJustBeforeItsReservation_HasNoRow() {
		using var rows = _lefts.Query().Where(static left => left.Code > 0).InnerJoinOne(_rights, q => q.Where(right => {
			if (right.Id == 1)
				_lefts.AddOrUpdate(1, new SrLeft { Id = 1, Group = 7, Code = -1 });
			return true;
		})).ExecutePooled();

		Assert.That(rows.Count, Is.EqualTo(3));
		Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
		Assert.That(rows.All(static r => r.Left is not null && r.Left.Code > 0), Is.True);
		Assert.That(rows.Select(static r => r.Left.Id), Is.EquivalentTo(new[] { 2, 3, 4 }));
	}

	// ── The binding accessor of a slot other than the first: an outer join sits before the inner one ──

	[Test]
	public void OuterJoinThenInnerJoin_LeftRemovedAfterItsRowWasReserved_IsStillReturned() {
		var previous = 0;
		var removedId = 0;
		using var rows = _lefts.Query().JoinOne(_rights).InnerJoinOne(_rights, q => q.Where(right => {
			if (previous != 0 && removedId == 0) {
				removedId = previous;
				_lefts.Remove(removedId);
			}

			previous = right.Id;
			return true;
		})).ExecutePooled();

		Assert.That(removedId, Is.Not.Zero, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(4));
		Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
		Assert.That(rows.All(static r => r.Left is not null && r.Right is not null && r.Right2 is not null), Is.True);
		Assert.That(rows.All(static r => r.Right!.Id == r.Left.Id && r.Right2!.Id == r.Left.Id), Is.True);
	}

	// ── A later join that finds the left through the left's own index ────────────
	//
	// Removing a left also takes it out of its own indexes. A join of the left-symmetric family that runs over
	// rows which already carry their Left asks the index first and, when the index no longer lists the left,
	// takes the lookup key from the Left in the row. Books 1 and 3 are GB, 2 is US, 4 has no country.

	// Removes the book whose row the previous delivery reserved, once, skipping the book without a country.
	private Func<SelLeft, bool> RemoveTheBookReservedBefore(Action<int> removed) {
		var previous = 0;
		var done = false;
		return right => {
			if (!done && previous != 0 && previous != 4) {
				done = true;
				_books.Remove(previous);
				removed(previous);
			}

			previous = right.Id;
			return true;
		};
	}

	[Test]
	public void LaterInnerLeftSym_Unfiltered_LeftRemovedAfterItsRowWasReserved_IsStillReturned() {
		var removedId = 0;
		var hook = RemoveTheBookReservedBefore(id => removedId = id);
		using var rows = _books.Query().InnerJoinOne(_everyBook, q => q.Where(b => hook(b)))
			.InnerJoinOne(_bookCountry, _countries)
			.ExecutePooled();

		Assert.That(removedId, Is.Not.Zero, "the hook ran");
		Assert.That(_books.TryGet(removedId, out _), Is.False, "it is gone from the cache and from its index");
		Assert.That(rows.Count, Is.EqualTo(3), "book 4 has no country");
		Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
		Assert.That(rows.Select(static r => r.Left.Id), Is.EquivalentTo(new[] { 1, 2, 3 }));
		Assert.That(rows.All(static r => r.Right!.Id == r.Left.Id && r.Right2!.Code == r.Left.Country), Is.True);
	}

	[TestCase(false)]
	[TestCase(true)]
	public void InnerThenOuterLeftSym_LeftRemovedAfterItsRowWasReserved_GetsItsRight(bool filtered) {
		var removedId = 0;
		var hook = RemoveTheBookReservedBefore(id => removedId = id);
		var first = _books.Query().InnerJoinOne(_everyBook, q => q.Where(b => hook(b)));

		using var rows = filtered
			? first.JoinOne(_bookCountry, _countries, static q => q.Where(static _ => true)).ExecutePooled()
			: first.JoinOne(_bookCountry, _countries).ExecutePooled();

		Assert.That(removedId, Is.Not.Zero, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(4));
		Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
		Assert.That(rows.Single(r => r.Left.Id == removedId).Right2, Is.Not.Null, "the index no longer lists it; the Left in the row does");
		Assert.That(rows.Where(static r => r.Left.Id != 4).All(static r => r.Right2!.Code == r.Left.Country), Is.True);
		Assert.That(rows.Single(static r => r.Left.Id == 4).Right2, Is.Null, "no such country");
	}

	[Test]
	public void OuterLeftSym_LeftRemovedAfterTheBaseReadTookIt_GetsItsRight() {
		// No inner join: the base read creates the rows. The left Where runs per left during that read and
		// removes the one read just before.
		var previous = 0;
		var removedId = 0;
		using var rows = _books.Query().UseIndex(_bookByTitle, Shelf)
			.Where(book => {
				if (removedId == 0 && previous != 0 && previous != 4) {
					removedId = previous;
					_books.Remove(removedId);
				}

				previous = book.Id;
				return true;
			})
			.JoinOne(_bookCountry, _countries)
			.ExecutePooled();

		Assert.That(removedId, Is.Not.Zero, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(4));
		Assert.That(rows.Single(r => r.Left.Id == removedId).Right, Is.Not.Null);
		Assert.That(rows.Where(static r => r.Left.Id != 4).All(static r => r.Right!.Code == r.Left.Country), Is.True);
	}

	[Test]
	public void FrozenFusedFill_LeftRemovedBetweenThePassAndTheFill_GetsItsRight() {
		// The first join's value predicate is fused: it runs in that join's fill, after the pass formed every
		// row and before the second join's fill.
		var removedId = 0;
		var hook = RemoveTheBookReservedBefore(id => removedId = id);
		var frozen = _books.Prepare<int, SymBook, int>().UseIndex(_bookByShelfNo, static shelf => shelf)
			.JoinOne(_everyBook, q => q.Where(b => hook(b)))
			.JoinOne(_bookCountry, _countries)
			.BuildFrozen();
		Assert.That(frozen.Plan.Executor, Is.EqualTo("Pipeline"), "both joins are fused");

		using var rows = frozen.ExecutePooled(ShelfNo);

		Assert.That(removedId, Is.Not.Zero, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(4));
		Assert.That(rows.Single(r => r.Left.Id == removedId).Right2, Is.Not.Null);
		Assert.That(rows.Where(static r => r.Left.Id != 4).All(static r => r.Right2!.Code == r.Left.Country), Is.True);
	}

	[Test]
	public void InnerThenOuterLeftSym_Cloned_LeftRemovedAfterItsRowWasReserved_GetsItsRight() {
		// Clone-on-add: the outer join runs after the lefts were cloned, so the selector reads the clone.
		var removedId = 0;
		var hook = RemoveTheBookReservedBefore(id => removedId = id);
		var rows = _books.Query().InnerJoinOne(_everyBook, q => q.Where(b => hook(b))).JoinOne(_bookCountry, _countries).ExecuteCloned();

		Assert.That(removedId, Is.Not.Zero, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(4));
		Assert.That(rows.Single(r => r.Left.Id == removedId).Right2, Is.Not.Null);
		Assert.That(rows.Where(static r => r.Left.Id != 4).All(static r => r.Right2!.Code == r.Left.Country), Is.True);
	}

	[Test]
	public void FrozenFusedFill_Inner_LeftRemovedBetweenThePassAndTheFill_IsStillReturned() {
		var removedId = 0;
		var hook = RemoveTheBookReservedBefore(id => removedId = id);
		var frozen = _books.Prepare<int, SymBook, int>().UseIndex(_bookByShelfNo, static shelf => shelf)
			.JoinOne(_everyBook, q => q.Where(b => hook(b)))
			.InnerJoinOne(_bookCountry, _countries)
			.BuildFrozen();
		Assert.That(frozen.Plan.Executor, Is.EqualTo("Pipeline"), "both joins are fused");

		using var rows = frozen.ExecutePooled(ShelfNo);

		Assert.That(removedId, Is.Not.Zero, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(3), "book 4 has no country");
		Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
		Assert.That(rows.Select(static r => r.Left.Id), Is.EquivalentTo(new[] { 1, 2, 3 }));
		Assert.That(rows.All(static r => r.Right2!.Code == r.Left.Country), Is.True);
	}

	// A Count() narrows without reading lefts: its rows carry none, so the fallback has nothing to read and
	// must not call the selector. The removed book and the one without a country are not counted.
	[Test]
	public void LaterInnerLeftSym_Unfiltered_Count_LeftRemovedAfterItsRowWasReserved_DoesNotThrow() {
		var removedId = 0;
		var hook = RemoveTheBookReservedBefore(id => removedId = id);

		var count = _books.Query().InnerJoinOne(_everyBook, q => q.Where(b => hook(b))).InnerJoinOne(_bookCountry, _countries).Count();

		Assert.That(removedId, Is.Not.Zero, "the hook ran");
		Assert.That(count, Is.EqualTo(2));
	}

	// The same fallback through a join key selector (shape A) and through a right index (shape B): both turn
	// the lookup key the Left gives into the right key the way the index's own answer is turned.
	[TestCase(false)]
	[TestCase(true)]
	public void OuterLeftSym_KeySelectorOrRightIndex_LeftRemovedAfterTheBaseReadTookIt_GetsItsRight(bool rightIndex) {
		var lefts = new InMemoryDataCache<int, SrLeft>();
		var byGroup = lefts.CacheKeyValueListIndex<int>(static (_, v) => v.Group);
		var byCode = lefts.CacheSymmetricKeyValueListIndex<int>(static (_, v) => v.Code);
		// Codes 10, 20, 30: a selector divides by ten to reach rights 1..3; the right index lists a right under ten times its id.
		for (var i = 1; i <= 3; i++)
			lefts.AddOrUpdate(i, new SrLeft { Id = i, Group = 7, Code = i * 10 });
		var rights = new InMemoryDataCache<int, SelLeft>();
		var rightByCode = rights.AddKeyValueIndex<int>(static (_, v) => v.Id * 10);
		for (var i = 1; i <= 3; i++)
			rights.AddOrUpdate(i, new SelLeft { Id = i, Name = "R" + i });

		var previous = 0;
		var removedId = 0;
		var seeded = lefts.Query().UseIndex(byGroup, 7).Where(left => {
			if (removedId == 0 && previous != 0) {
				removedId = previous;
				lefts.Remove(removedId);
			}

			previous = left.Id;
			return true;
		});

		using var rows = rightIndex
			? seeded.JoinOne(byCode, rights, rightByCode).ExecutePooled()
			: seeded.JoinOne(byCode, static (int code) => code / 10, rights).ExecutePooled();

		Assert.That(removedId, Is.Not.Zero, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(3));
		Assert.That(rows.All(static r => r.Right is not null && r.Right.Id == r.Left.Id), Is.True);
	}

	// A struct left is left to the index: a default struct is a value, so a row that carries its left cannot
	// be told from one whose left was never written.
	[Test]
	public void OuterLeftSym_StructLeft_LeftRemovedAfterTheBaseReadTookIt_RightStaysNull() {
		var lefts = new InMemoryDataCache<int, SrStruct>();
		var byLabel = lefts.CacheKeyValueListIndex<string>(static (_, v) => v.Label);
		var byOwner = lefts.CacheSymmetricKeyValueListIndex<int>(static (_, v) => v.Owner);
		for (var i = 1; i <= 3; i++)
			lefts.AddOrUpdate(i, new SrStruct { Id = i, Owner = i, Label = "x" });

		var previous = 0;
		var removedId = 0;
		using var rows = lefts.Query().UseIndex(byLabel, "x")
			.Where(left => {
				if (removedId == 0 && previous != 0) {
					removedId = previous;
					lefts.Remove(removedId);
				}

				previous = left.Id;
				return true;
			})
			.JoinOne(byOwner, _rights)
			.ExecutePooled();

		Assert.That(removedId, Is.Not.Zero, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(3));
		Assert.That(rows.Single(r => r.Left.Id == removedId).Right, Is.Null);
		Assert.That(rows.Where(r => r.Left.Id != removedId).All(static r => r.Right!.Id == r.Left.Owner), Is.True);
	}

	// A selector that throws is a miss, as it was before the fallback: the query does not start failing.
	[Test]
	public void OuterLeftSym_SelectorThrowingForTheRowsLeft_IsAMiss() {
		var books = new InMemoryDataCache<int, SymBook>();
		var byTitle = books.CacheKeyValueListIndex<string>(static (_, v) => v.Title);
		var hostile = false;
		var byCountry = books.CacheSymmetricKeyValueListIndex<string>((_, v) => hostile ? throw new InvalidOperationException("hostile selector") : v.Country);
		books.AddOrUpdate(1, new SymBook { Id = 1, Title = Shelf, Country = "GB" });
		books.AddOrUpdate(2, new SymBook { Id = 2, Title = Shelf, Country = "US" });
		books.AddOrUpdate(3, new SymBook { Id = 3, Title = Shelf, Country = "GB" });

		var previous = 0;
		var removedId = 0;
		using var rows = books.Query().UseIndex(byTitle, Shelf)
			.Where(book => {
				if (removedId == 0 && previous != 0) {
					removedId = previous;
					books.Remove(removedId);
					hostile = true;
				}

				previous = book.Id;
				return true;
			})
			.JoinOne(byCountry, _countries)
			.ExecutePooled();

		Assert.That(removedId, Is.Not.Zero, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(3));
		Assert.That(rows.Single(r => r.Left.Id == removedId).Right, Is.Null);
		Assert.That(rows.Where(r => r.Left.Id != removedId).All(static r => r.Right!.Code == r.Left.Country), Is.True);
	}

	[Test]
	public void LaterInnerLeftSym_Unfiltered_Undisturbed_MatchesTheFilteredTwinAndCount() {
		var unfiltered = _books.Query().InnerJoinOne(_everyBook).InnerJoinOne(_bookCountry, _countries).Execute();
		var filtered = _books.Query().InnerJoinOne(_everyBook).InnerJoinOne(_bookCountry, _countries, static q => q.Where(static _ => true)).Execute();

		Assert.That(unfiltered.Select(static r => (r.Left.Id, r.Right!.Id, r.Right2!.Code)),
			Is.EquivalentTo(filtered.Select(static r => (r.Left.Id, r.Right!.Id, r.Right2!.Code))));
		Assert.That(unfiltered.Select(static r => r.Left.Id), Is.EquivalentTo(new[] { 1, 2, 3 }));
		Assert.That(unfiltered.TotalCount, Is.EqualTo(3));
		Assert.That(_books.Query().InnerJoinOne(_everyBook).InnerJoinOne(_bookCountry, _countries).Count(), Is.EqualTo(3));
		// A third inner join sees the candidates the second one narrowed.
		Assert.That(_books.Query().InnerJoinOne(_everyBook).InnerJoinOne(_bookCountry, _countries).InnerJoinOne(_everyBook).Execute().Count, Is.EqualTo(3));
	}

	// ── The boundary: a LATER inner join that finds the left through a left-side index ──
	//
	// What the fallback above does not reach: a later inner left-symmetric join WITH a filter callback keeps
	// its pair set, delivered by walking each right's live index bucket — the removed left is not in it — so
	// the row the first join reserved is dropped. The result stays well formed.
	[Test]
	public void Chained_LaterJoinThroughALeftIndex_ALeftRemovedAfterItsRowWasReserved_IsDroppedNotBroken() {
		var everyBook = new InMemoryDataCache<int, SelLeft>();
		for (var i = 1; i <= 4; i++)
			everyBook.AddOrUpdate(i, new SelLeft { Id = i, Name = "B" + i });

		// The first country delivered removes a book of the other one, whose bucket is still to come.
		var removedId = 0;
		using var rows = _books.Query().InnerJoinOne(everyBook).InnerJoinOne(_bookCountry, _countries, q => q.Where(country => {
			if (removedId == 0) {
				removedId = country.Code == "GB" ? 2 : 1;
				_books.Remove(removedId);
			}

			return true;
		})).ExecutePooled();

		Assert.That(removedId, Is.Not.Zero, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(2));
		Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
		Assert.That(rows.All(static r => r.Left is not null && r.Right is not null && r.Right2 is not null), Is.True);
		Assert.That(rows.Select(static r => r.Left.Id), Is.EquivalentTo(new[] { 1, 2, 3 }.Except([removedId])));
	}

	// An inner JoinMany that finds no right at all used to empty the candidates and return, leaving the rows
	// an earlier inner join had created — rows this join never matched. No concurrency involved.
	[Test]
	public void InnerJoinOne_ThenAnInnerJoinManyWithNoRightAtAll_ReturnsNothing() {
		var noBooks = new InMemoryDataCache<int, MnBook>();
		var noBookByAuthor = noBooks.CacheKeyValueListIndex<int>(static (_, v) => v.AuthorId);
		var everyAuthor = new InMemoryDataCache<int, SelLeft>();
		for (var a = 1; a <= 4; a++)
			everyAuthor.AddOrUpdate(a, new SelLeft { Id = a, Name = "E" + a });

		using var rows = _authors.Query().InnerJoinOne(everyAuthor).InnerJoinMany(noBooks, noBookByAuthor).ExecutePooled();

		Assert.That(rows.Count, Is.Zero);
		Assert.That(rows.TotalCount, Is.Zero);
		Assert.That(_authors.Query().InnerJoinOne(everyAuthor).InnerJoinMany(noBooks, noBookByAuthor).Count(), Is.Zero);
	}

	[Test]
	public void InnerJoinOne_ThenAnInnerJoinManyThroughALeftSymmetricIndexWithNoRightAtAll_ReturnsNothing() {
		var authors = new InMemoryDataCache<int, MlsAuthor>();
		var authorCountry = authors.CacheSymmetricKeyValueListIndex<string>(static (_, v) => v.Country);
		var noBooks = new InMemoryDataCache<int, MlsBook>();
		var noBookCountry = noBooks.CacheKeyValueListIndex<string>(static (_, v) => v.Country);
		for (var a = 1; a <= 3; a++)
			authors.AddOrUpdate(a, new MlsAuthor { Id = a, Country = "UK", Name = "A" + a });

		using var rows = authors.Query().InnerJoinOne(_rights).InnerJoinMany(authorCountry, noBooks, noBookCountry).ExecutePooled();

		Assert.That(rows.Count, Is.Zero);
		Assert.That(rows.TotalCount, Is.Zero);
	}

	[Test]
	public void InnerJoinOne_ThenAnInnerJoinManyCollectionWithNoRightAtAll_ReturnsNothing() {
		var tags = new InMemoryDataCache<int, MnTag>();
		var noTaggedBooks = new InMemoryDataCache<int, MnTaggedBook>();
		var noBookTags = noTaggedBooks.CacheCollectionSymmetricKeyValueListIndex<int>(static (_, b) => b.TagIds);
		for (var t = 1; t <= 3; t++)
			tags.AddOrUpdate(t, new MnTag { Id = t, Name = "T" + t });

		using var rows = tags.Query().InnerJoinOne(_rights).InnerJoinManyCollection(noTaggedBooks, noBookTags).ExecutePooled();

		Assert.That(rows.Count, Is.Zero);
		Assert.That(rows.TotalCount, Is.Zero);
	}

	// ── An empty left cache: the candidate seed is decided once per execution ────
	//
	// Every inner resolver asks the left query for its candidates, and the result map is sized from the first
	// answer. An empty store used to leave the set unseeded, so the next ask seeded again: a left written in
	// between reached a resolver with a zero-capacity result map and the query threw. No user code runs
	// between the two asks, so the interleaving is pinned on the seam itself.

	private static (bool Seeded, int Count) AskCandidates<TExecutor>(ref TExecutor executor)
		where TExecutor : struct, IUnsafeCandidatesExecutor {
		ref var candidates = ref executor.GetCandidates<int>();
		return (candidates.IsInitlized, candidates.Count);
	}

	private static void AddWhere<TExecutor>(ref TExecutor executor, Predicate<SrLeft> predicate)
		where TExecutor : struct, ICandidatesFilterer<int, SrLeft>
		=> executor.WhereInternal(predicate);

	[TestCase(false)]
	[TestCase(true)]
	public void EmptyLeftCache_TheCandidateSeedIsDecidedOnce_ALeftWrittenMidQueryIsNotPickedUp(bool filtered) {
		var lefts = new InMemoryDataCache<int, SrLeft>();
		var core = new CacheQueryBuilderCoreCombined<int, SrLeft>(lefts);
		if (filtered)
			AddWhere(ref core, static left => left.Code > 0);
		try {
			Assert.That(AskCandidates(ref core), Is.EqualTo((true, 0)), "an empty store is an empty, seeded set");

			lefts.AddOrUpdate(1, new SrLeft { Id = 1, Group = 7, Code = 1 });

			Assert.That(AskCandidates(ref core), Is.EqualTo((true, 0)), "the second ask does not seed again");
		} finally {
			core.Dispose();
		}
	}

	[Test]
	public void EmptyLeftCache_InnerJoin_ReturnsNothing() {
		var lefts = new InMemoryDataCache<int, SrLeft>();

		using var rows = lefts.Query().InnerJoinOne(_rights).InnerJoinOne(_rights).ExecutePooled();

		Assert.That(rows.Count, Is.Zero);
		Assert.That(rows.TotalCount, Is.Zero);
		Assert.That(lefts.Query().InnerJoinOne(_rights).Count(), Is.Zero);
	}

	// ── Count() is untouched: it narrows and counts, it hands no row out ─────────

	[Test]
	public void Count_MatchesTheRowsOfAnUndisturbedQuery() {
		Assert.That(_books.Query().InnerJoinOne(_bookCountry, _countries).Count(), Is.EqualTo(3));
		Assert.That(_lefts.Query().InnerJoinOne(_rights).InnerJoinOne(_rights).Count(), Is.EqualTo(4));
		Assert.That(_authors.Query().InnerJoinMany(_authorBooks, _bookByAuthor).Count(), Is.EqualTo(3));
	}

	// ── Prepared plans replay the same flow ──────────────────────────────────────

	[TestCase(false)]
	[TestCase(true)]
	public void PreparedReplay_LeftRemovedAfterItsRowWasReserved_IsStillReturned(bool frozen) {
		string? first = null;
		var removedId = 0;
		var builder = _books.Prepare<int, SymBook, int>().UseIndex(_bookByShelfNo, static shelf => shelf)
			.InnerJoinOne(_bookCountry, _countries, q => q.Where(country => {
				if (first is null) {
					first = country.Code;
				} else if (removedId == 0) {
					removedId = ABookOf(first);
					_books.Remove(removedId);
				}

				return true;
			}));

		// PreserveEagerOrder sends the inner left-symmetric join to the replay executor: the eager flow.
		using var rows = frozen
			? builder.BuildFrozen(new FrozenOptions { PreserveEagerOrder = true }).ExecutePooled(ShelfNo)
			: builder.Build().ExecutePooled(ShelfNo);

		Assert.That(removedId, Is.Not.Zero, "the hook ran");
		Assert.That(rows.Count, Is.EqualTo(3));
		Assert.That(rows.TotalCount, Is.EqualTo(rows.Count));
		Assert.That(rows.All(static r => r.Left is not null), Is.True);
		Assert.That(rows.Select(static r => r.Left.Id), Is.EquivalentTo(new[] { 1, 2, 3 }));
	}

	// ── Pool balance ─────────────────────────────────────────────────────────────

	[Test]
	public void Pooled_LeftRemovedAfterItsRowWasReserved_IsBalanced() =>
		LeakAssert.Balanced(() => {
			string? first = null;
			var removedId = 0;
			using (var rows = _books.Query().InnerJoinOne(_bookCountry, _countries, q => q.Where(country => {
				if (first is null) {
					first = country.Code;
				} else if (removedId == 0) {
					removedId = ABookOf(first);
					_books.Remove(removedId);
				}

				return true;
			})).ExecutePooled())
				Assert.That(rows.Count, Is.EqualTo(3));

			// The scenario runs twice against the same caches: put the book back.
			_books.AddOrUpdate(removedId, new SymBook { Id = removedId, Title = Shelf, Country = first! });
		});

	// The left Where now also runs where a row is reserved — inside the join's paired walk. A predicate that
	// throws there must leave the pool as a throwing right-side predicate does.
	[Test]
	public void Pooled_LeftWhereThrowingAtAReservation_DoesNotLeak() =>
		LeakAssert.Balanced(() => {
			// The right-side predicate runs just before the first row is reserved: it arms the left one, so
			// the throw comes from the reservation and not from the candidate seeding.
			var armed = false;
			try {
				_books.Query().Where(_ => !armed ? true : throw new InvalidOperationException("hostile predicate"))
					.InnerJoinOne(_bookCountry, _countries, q => q.Where(_ => armed = true))
					.ExecutePooled();
				Assert.Fail("predicate must throw");
			} catch (InvalidOperationException) {
			}

			Assert.That(armed, Is.True, "it threw at a reservation");
		});

	[Test]
	public void Cloned_LeftCloneThrowing_DoesNotLeak() =>
		LeakAssert.Balanced(() => {
			var lefts = new InMemoryDataCache<int, HostileClone>();
			for (var i = 1; i <= 4; i++)
				lefts.AddOrUpdate(i, new HostileClone { Id = i });
			try {
				lefts.Query().InnerJoinOne(_rights).ExecuteCloned();
				Assert.Fail("Clone must throw");
			} catch (InvalidOperationException) {
			}
		});

	[Test]
	public void PooledCloned_LeftCloneThrowing_DoesNotLeak() =>
		LeakAssert.Balanced(() => {
			var lefts = new InMemoryDataCache<int, HostileClone>();
			for (var i = 1; i <= 4; i++)
				lefts.AddOrUpdate(i, new HostileClone { Id = i });
			try {
				lefts.Query().InnerJoinOne(_rights).ExecutePooledCloned();
				Assert.Fail("Clone must throw");
			} catch (InvalidOperationException) {
			}
		});

	private sealed class HostileClone : ICacheEquatable<HostileClone>, ICacheClonable<HostileClone> {
		public int Id { get; init; }

		public bool CacheEquals(HostileClone? other) => other is not null && other.Id == Id;
		public int CacheGetHashCode() => Id;
		public HostileClone Clone() => Id < 3 ? new() { Id = Id } : throw new InvalidOperationException("hostile clone");
	}

	// ── A live writer ────────────────────────────────────────────────────────────

	[Test]
	public void EagerReaders_AgainstAWriterRemovingAndReAddingLefts_NeverSeeARowWithoutItsLeft() {
		const int n = 512;
		const int groups = 4;
		var orders = new InMemoryDataCache<int, SymBook>();
		var byCountry = orders.CacheSymmetricKeyValueListIndex<string>(static (_, v) => v.Country);
		var byShelf = orders.CacheKeyValueListIndex<string>(static (_, v) => v.Title);
		SymBook Make(int id) => new() { Id = id, Title = "g" + id % groups, Country = id % 2 == 0 ? "GB" : "US" };
		for (var i = 0; i < n; i++)
			orders.AddOrUpdate(i, Make(i));

		using var stop = new CancellationTokenSource();
		var writer = Task.Run(() => {
			var i = 0;
			while (!stop.IsCancellationRequested) {
				var id = i++ % n;
				orders.Remove(id);
				orders.AddOrUpdate(id, Make(id));
			}
		});

		var readers = new Task[4];
		for (var t = 0; t < readers.Length; t++) {
			var seed = t;
			readers[t] = Task.Run(() => {
				for (var i = 0; i < 20_000; i++) {
					using var rows = orders.Query().UseIndex(byShelf, "g" + (seed + i) % groups)
						.InnerJoinOne(byCountry, _countries)
						.ExecutePooled();
					if (rows.Count != rows.TotalCount)
						throw new InvalidOperationException($"Count {rows.Count} != TotalCount {rows.TotalCount}");
					for (var r = 0; r < rows.Count; r++) {
						var row = rows[r];
						if (row.Left is null || row.Right is null)
							throw new InvalidOperationException("a row without its left or right");
						if (row.Left.Country != row.Right.Code)
							throw new InvalidOperationException("a left joined to another country");
					}
				}
			});
		}

		try {
			Assert.That(async () => await Task.WhenAll(readers), Throws.Nothing);
		} finally {
			stop.Cancel();
			writer.Wait();
		}
	}
}
