namespace Prague.Generated.Tests.Join;

using NUnit.Framework;
using Prague.Core;

/// <summary>
///   Named join slots: the generator names each slot of a join row after its table, a JoinOne slot singular, a JoinMany
///   slot plural, a count slot <c>{T}Count</c>, a repeated name numbered. Each case checks the names against the
///   positional fields of the same row.
/// </summary>
[TestFixture]
public class NamedJoinSlotsTests {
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
		_authors.AddOrUpdate(new Author { Id = 3, Name = "Orphan" });
		_profiles.AddOrUpdate(new AuthorProfile { Id = 1, AuthorId = 1, Bio = "fantasy" });
		_books.AddOrUpdate(new Book { Id = 101, AuthorId = 1, Title = "Hobbit" });
		_books.AddOrUpdate(new Book { Id = 102, AuthorId = 1, Title = "LOTR" });
		_books.AddOrUpdate(new Book { Id = 201, AuthorId = 2, Title = "Foundation" });
		_reviews.AddOrUpdate(new BookReview { Id = 1001, BookId = 101, Rating = 5, Comment = "great" });
		_reviews.AddOrUpdate(new BookReview { Id = 1002, BookId = 101, Rating = 4, Comment = "good" });
		_reviews.AddOrUpdate(new BookReview { Id = 1003, BookId = 102, Rating = 5, Comment = "epic" });
	}

	[Test]
	public void AJoinOneSlot_IsSingular_AndAJoinManySlotPlural() {
		using var rows = _authors.Query().JoinWithAuthorProfile().JoinWithBook().ExecutePooled();

		foreach (var r in rows) {
			Assert.That(r.Author, Is.SameAs(r.Left));
			Assert.That(r.AuthorProfile, Is.SameAs(r.Right));
			Assert.That(r.Books.Count, Is.EqualTo(r.Right2.Count));
		}
		Assert.That(rows.Map(r => (r.Author.Id, r.AuthorProfile?.Bio, r.Books.Count)).ToArray(),
			Is.EquivalentTo(new[] { (1, (string?)"fantasy", 2), (2, null, 1), (3, null, 0) }));
	}

	[Test]
	public void TheNames_DoNotDependOnTheJoinOrder() {
		using var rows = _authors.Query().JoinWithBook().JoinWithAuthorProfile().ExecutePooled();

		Assert.That(rows.Map(r => (r.Author.Id, r.AuthorProfile?.Bio, r.Books.Count)).ToArray(),
			Is.EquivalentTo(new[] { (1, (string?)"fantasy", 2), (2, null, 1), (3, null, 0) }));
	}

	[Test]
	public void ACountSlot_IsNamedAfterWhatItCounts() {
		using var rows = _authors.Query().CountJoinWithBook().ExecutePooled();

		Assert.That(rows.Map(r => (r.Author.Id, r.BookCount)).ToArray(), Is.EquivalentTo(new[] { (1, 2), (2, 1), (3, 0) }));
	}

	[Test]
	public void AChainThroughALocal_IsNamed() {
		var query = _authors.Query().WithId(1).JoinWithAuthorProfile();
		using var rows = query.ExecutePooled();

		Assert.That(rows.Map(r => r.AuthorProfile?.Bio).ToArray(), Is.EqualTo(new[] { "fantasy" }));
	}

	[Test]
	public void APreparedQuery_IsNamed() {
		var prepared = _authors.Prepare<int>().WithId(static id => id).JoinWithBook().BuildFrozen();
		using var rows = prepared.ExecutePooled(1);

		Assert.That(rows.Map(r => (r.Author.Name, r.Books.Count)).ToArray(), Is.EqualTo(new[] { ("Tolkien", 2) }));
	}

	[Test]
	public void ANestedJoin_NamesBothLevels() {
		using var rows = _authors.Query().WithId(1).JoinWithBook(b => b.JoinWithBookReview()).ExecutePooled();

		var books = rows[0].Books;
		Assert.That(books.Map(b => (b.Book.Title, b.BookReviews.Count)).ToArray(), Is.EquivalentTo(new[] { ("Hobbit", 2), ("LOTR", 1) }));
	}

	[Test]
	public void ANestedJoin_AfterAnotherJoin_NamesBothLevels() {
		using var rows = _authors.Query().WithId(1).JoinWithAuthorProfile().InnerJoinWithBook(b => b.JoinWithBookReview()).ExecutePooled();

		Assert.That(rows[0].AuthorProfile?.Bio, Is.EqualTo("fantasy"));
		Assert.That(rows[0].Books.Map(b => (b.Book.Title, b.BookReviews.Count)).ToArray(), Is.EquivalentTo(new[] { ("Hobbit", 2), ("LOTR", 1) }));
	}

	[Test]
	public void ATableJoinedToItself_NumbersTheSecondSlot() {
		var registry = new DataCacheRegistryBuilder().Register<FknCategoryCache>().Build();
		var categories = registry.GetCache<FknCategoryCache>();
		categories.AddOrUpdate(new FknCategory { Id = 1, ParentId = 0, Name = "root" });
		categories.AddOrUpdate(new FknCategory { Id = 2, ParentId = 1, Name = "child" });

		using var rows = categories.Query().JoinWithFknCategory().ExecutePooled();

		Assert.That(rows.Map(r => (r.FknCategory.Name, r.FknCategory2?.Name)).ToArray(),
			Is.EquivalentTo(new[] { ("root", (string?)null), ("child", "root") }));
	}
}
