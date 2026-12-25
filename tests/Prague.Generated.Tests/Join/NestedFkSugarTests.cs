namespace Prague.Generated.Tests.Join;

using System.Linq;
using Prague.Core;
using NUnit.Framework;

// FK-attribute sugar for nested joins:
//   Author → JoinWithBook (reverse 1:N) → each Book → JoinWithBookReview (reverse 1:N)
// proving the codegen-emitted nesting overload composes TOther's own JoinWith sugar inside the
// continuation, and that overload resolution picks the nesting overload (not the filter one).

[TestFixture]
public class NestedFkSugarTests {
	private DataCacheRegistry _registry = null!;
	private AuthorCache _authors = null!;
	private BookCache _books = null!;
	private BookReviewCache _reviews = null!;
	private AuthorProfileCache _profiles = null!;

	[SetUp]
	public void SetUp() {
		_registry = new DataCacheRegistryBuilder()
			.Register<AuthorCache>()
			.Register<BookCache>()
			.Register<BookReviewCache>()
			.Register<AuthorProfileCache>()
			.Build();
		_authors = _registry.GetCache<AuthorCache>();
		_books = _registry.GetCache<BookCache>();
		_reviews = _registry.GetCache<BookReviewCache>();
		_profiles = _registry.GetCache<AuthorProfileCache>();

		_authors.AddOrUpdate(new Author { Id = 1, Name = "Tolkien" });
		_authors.AddOrUpdate(new Author { Id = 2, Name = "Asimov" });
		_authors.AddOrUpdate(new Author { Id = 3, Name = "Orphan" }); // no books

		_profiles.AddOrUpdate(new AuthorProfile { Id = 1, AuthorId = 1, Bio = "fantasy" });
		_profiles.AddOrUpdate(new AuthorProfile { Id = 2, AuthorId = 2, Bio = "sci-fi" });

		_books.AddOrUpdate(new Book { Id = 101, AuthorId = 1, Title = "Hobbit" });
		_books.AddOrUpdate(new Book { Id = 102, AuthorId = 1, Title = "LOTR" });
		_books.AddOrUpdate(new Book { Id = 201, AuthorId = 2, Title = "Foundation" });

		_reviews.AddOrUpdate(new BookReview { Id = 1001, BookId = 101, Rating = 5, Comment = "great" });
		_reviews.AddOrUpdate(new BookReview { Id = 1002, BookId = 101, Rating = 4, Comment = "good" });
		_reviews.AddOrUpdate(new BookReview { Id = 1003, BookId = 102, Rating = 5, Comment = "epic" });
		// book 201 has no reviews
	}

	[Test]
	public void JoinWithBook_NestedJoinWithBookReview() {
		// QueryResults<JoinResult<Author, QueryResults<JoinResult<Book, QueryResults<BookReview>>>>>
		var results = _authors.Query()
			.JoinWithBook(b => b.JoinWithBookReview())
			.Execute();

		Assert.That(results.Count, Is.EqualTo(3));
		var byAuthor = results.ToDictionary(r => r.Left.Id);

		// Author 1: 2 books; book 101 → 2 reviews, book 102 → 1 review.
		Assert.That(byAuthor[1].Right.Count, Is.EqualTo(2));
		var a1books = byAuthor[1].Right.ToDictionary(jr => jr.Left.Id);
		Assert.That(a1books[101].Right.Count, Is.EqualTo(2));
		Assert.That(a1books[102].Right.Count, Is.EqualTo(1));

		// Author 2: 1 book; book 201 → 0 reviews.
		Assert.That(byAuthor[2].Right.Count, Is.EqualTo(1));
		Assert.That(byAuthor[2].Right.ToDictionary(jr => jr.Left.Id)[201].Right.Count, Is.EqualTo(0));

		// Author 3: no books → empty inner collection (outer JoinWith keeps the author).
		Assert.That(byAuthor[3].Right.Count, Is.EqualTo(0));
	}

	[Test]
	public void InnerJoinWithBook_Nested_DropsAuthorsWithNoBooks() {
		var results = _authors.Query()
			.InnerJoinWithBook(b => b.JoinWithBookReview())
			.Execute();

		// Author 3 (no books) dropped; authors 1 and 2 survive.
		Assert.That(results.Select(r => r.Left.Id).OrderBy(x => x), Is.EqualTo(new[] { 1, 2 }));
	}

	[Test]
	public void JoinWithBook_Nested_InnerJoinWithBookReview() {
		// Exactly the requested shape: JoinWith{Bar}(b => b.InnerJoinWith{FooBar}()).
		// Inner InnerJoinWithBookReview drops books with no reviews (book 201); outer JoinWithBook
		// keeps the author with an empty inner collection.
		var results = _authors.Query()
			.JoinWithBook(b => b.InnerJoinWithBookReview())
			.Execute();

		var byAuthor = results.ToDictionary(r => r.Left.Id);
		Assert.That(byAuthor[1].Right.Count, Is.EqualTo(2), "both of author 1's books have reviews");
		Assert.That(byAuthor[2].Right.Count, Is.EqualTo(0), "author 2's only book (201) has no reviews → dropped");
		Assert.That(byAuthor[3].Right.Count, Is.EqualTo(0), "author 3 has no books");
	}

	[Test]
	public void Level1_ChainedNestedJoin_AfterAnotherJoin() {
		// The nested join at a NON-zero chain level: JoinWithAuthorProfile (level 0 → 1) then
		// JoinWithBook(nested) at level 1. Result:
		//   JoinResult<Author, AuthorProfile?, QueryResults<JoinResult<Book, QueryResults<BookReview>>>>
		var results = _authors.Query()
			.JoinWithAuthorProfile()
			.JoinWithBook(b => b.JoinWithBookReview())
			.Execute();

		Assert.That(results.Count, Is.EqualTo(3));
		var byAuthor = results.ToDictionary(r => r.Left.Id);

		// Right = profile (the level-0 join); Right2 = nested books-with-reviews (the level-1 nested join).
		Assert.That(byAuthor[1].Right!.Bio, Is.EqualTo("fantasy"));
		Assert.That(byAuthor[1].Right2.Count, Is.EqualTo(2));
		var a1books = byAuthor[1].Right2.ToDictionary(jr => jr.Left.Id);
		Assert.That(a1books[101].Right.Count, Is.EqualTo(2)); // book 101 → 2 reviews
		Assert.That(a1books[102].Right.Count, Is.EqualTo(1)); // book 102 → 1 review

		Assert.That(byAuthor[2].Right!.Bio, Is.EqualTo("sci-fi"));
		Assert.That(byAuthor[2].Right2.Count, Is.EqualTo(1));

		Assert.That(byAuthor[3].Right, Is.Null);              // no profile
		Assert.That(byAuthor[3].Right2.Count, Is.EqualTo(0)); // no books
	}

	[Test]
	public void JoinWithBook_FilterOverload_StillResolves() {
		// The flat filter overload must still work (the nesting overload is additive).
		var results = _authors.Query()
			.JoinWithBook(b => b.Where(book => book.Title == "Hobbit"))
			.Execute();

		var byAuthor = results.ToDictionary(r => r.Left.Id);
		Assert.That(byAuthor[1].Right.Select(b => b.Title), Is.EquivalentTo(new[] { "Hobbit" }));
		Assert.That(byAuthor[2].Right.Count, Is.EqualTo(0));
	}

	// The callback's own narrowing intersects with the parents' children; it used to be overwritten,
	// so every book came back, and the narrowed set was never returned to the pool.
	[TestCase(101, new[] { "1:Hobbit/2" })]
	[TestCase(201, new[] { "2:Foundation/0" })]
	[TestCase(999, new string[0])]
	public void ANestedCallback_KeepsItsOwnNarrowing(int bookId, string[] expected) {
		var eager = _authors.Query()
			.JoinWithBook(b => b.WithId(bookId).JoinWithBookReview())
			.Execute();
		using var pooled = _authors.Query()
			.JoinWithBook(b => b.WithId(bookId).JoinWithBookReview())
			.ExecutePooled();

		Assert.That(Read(eager), Is.EquivalentTo(expected));
		Assert.That(Read(pooled), Is.EquivalentTo(expected));
	}

	// Reads without consuming: ToArray and Map dispose a pooled result, inner buffers included.
	private static List<string> Read(in QueryResults<JoinResult<Author, QueryResults<JoinResult<Book, QueryResults<BookReview>>>>> rows) {
		var read = new List<string>();
		foreach (var r in rows)
			foreach (var b in r.Right)
				read.Add($"{r.Left.Id}:{b.Left.Title}/{b.Right.Count}");
		return read;
	}

	[Test]
	public void ANestedCallback_NarrowedAfterAnotherJoin_KeepsItsNarrowing() {
		var rows = _authors.Query()
			.JoinWithAuthorProfile()
			.JoinWithBook(b => b.WithId(102).JoinWithBookReview())
			.Execute();

		Assert.That(rows.Map(r => (r.Left.Id, r.Right?.Bio, string.Join(",", r.Right2.ToArray().Select(b => b.Left.Title)))).ToArray(),
			Is.EquivalentTo(new[] { (1, (string?)"fantasy", "LOTR"), (2, "sci-fi", ""), (3, null, "") }));
	}

	// A prepared or frozen query runs the nested callback on every execution: its narrowing reads the right cache as
	// it is then, not as it was at Build. The narrowed set outgrows the 47 keys a set holds inline, so each
	// execution rents and returns its own arrays; a set shared across executions would be read after it was returned.
	[TestCase(false)]
	[TestCase(true)]
	public void APreparedNestedCallback_NarrowsAgainstTheCacheAsItIsNow(bool frozen) {
		var builder = _authors.Prepare<int>().WithId(static id => id)
			.JoinWithBook(b => b.WithAuthorId(1).JoinWithBookReview());
		// Built once: every run below executes the same query.
		var prepared = builder.Build();
		var frozenQuery = builder.BuildFrozen();
		Func<int, List<string>> run = frozen
			? id => { using var rows = frozenQuery.ExecutePooled(id); return Read(rows); }
			: id => { using var rows = prepared.ExecutePooled(id); return Read(rows); };

		Assert.That(run(1), Is.EquivalentTo(new[] { "1:Hobbit/2", "1:LOTR/1" }));

		for (var i = 0; i < 60; i++)
			_books.AddOrUpdate(new Book { Id = 1000 + i, AuthorId = 1, Title = "B" + i });
		var expected = new[] { "1:Hobbit/2", "1:LOTR/1" }.Concat(Enumerable.Range(0, 60).Select(i => $"1:B{i}/0")).ToArray();

		for (var execution = 0; execution < 3; execution++) {
			Assert.That(run(1), Is.EquivalentTo(expected), $"execution {execution}");
			Assert.That(run(2), Is.Empty, $"execution {execution}: author 2's book is not author 1's");
		}

		// Concurrent executions of the one query each rent and return their own narrowed set.
		var sorted = expected.Order(StringComparer.Ordinal).ToArray();
		var failures = 0;
		Parallel.For(0, 200, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i => {
			var rows = run(i % 2 == 0 ? 1 : 2);
			rows.Sort(StringComparer.Ordinal);
			if (i % 2 == 0 ? !rows.SequenceEqual(sorted) : rows.Count != 0)
				Interlocked.Increment(ref failures);
		});
		Assert.That(failures, Is.Zero);
	}
}
