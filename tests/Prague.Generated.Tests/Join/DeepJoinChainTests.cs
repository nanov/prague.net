namespace Prague.Generated.Tests.Join;

using NUnit.Framework;
using Prague.Core;

/// <summary>
///   A chain of 15 joins, the deepest a 16-slot row holds: one-to-one, many and count joins, five times each. The
///   eager, pooled, prepared and frozen executions must agree, and a pooled chain holding more than two many slots
///   rents the disposer's overflow and still returns everything when disposed.
/// </summary>
[TestFixture]
public class DeepJoinChainTests {
	private DataCacheRegistry _registry = null!;
	private AuthorCache _authors = null!;

	[SetUp]
	public void SetUp() {
		_registry = new DataCacheRegistryBuilder()
			.Register<AuthorCache>()
			.Register<BookCache>()
			.Register<BookReviewCache>()
			.Register<AuthorProfileCache>()
			.Build();
		_authors = _registry.GetCache<AuthorCache>();
		var books = _registry.GetCache<BookCache>();
		var profiles = _registry.GetCache<AuthorProfileCache>();

		_authors.AddOrUpdate(new Author { Id = 1, Name = "Tolkien" });
		_authors.AddOrUpdate(new Author { Id = 2, Name = "Asimov" });
		_authors.AddOrUpdate(new Author { Id = 3, Name = "Orphan" });
		profiles.AddOrUpdate(new AuthorProfile { Id = 1, AuthorId = 1, Bio = "fantasy" });
		books.AddOrUpdate(new Book { Id = 101, AuthorId = 1, Title = "Hobbit" });
		books.AddOrUpdate(new Book { Id = 102, AuthorId = 1, Title = "LOTR" });
		books.AddOrUpdate(new Book { Id = 201, AuthorId = 2, Title = "Foundation" });
	}

	private static readonly (int Id, string? Bio, int Books, int Count)[] Expected = [(1, "fantasy", 2, 2), (2, null, 1, 1), (3, null, 0, 0)];

	[Test]
	public void FifteenJoins_Eager() {
		var rows = _authors.Query()
			.JoinWithAuthorProfile().JoinWithBook().CountJoinWithBook()
			.JoinWithAuthorProfile().JoinWithBook().CountJoinWithBook()
			.JoinWithAuthorProfile().JoinWithBook().CountJoinWithBook()
			.JoinWithAuthorProfile().JoinWithBook().CountJoinWithBook()
			.JoinWithAuthorProfile().JoinWithBook().CountJoinWithBook()
			.Execute();

		Assert.That(rows.Map(r => (r.Left.Id, r.Right?.Bio, r.Right2.Count, r.Right3)).ToArray(), Is.EquivalentTo(Expected));
		Assert.That(rows.Map(r => (r.Left.Id, r.Right13?.Bio, r.Right14.Count, r.Right15)).ToArray(), Is.EquivalentTo(Expected));
	}

	[Test]
	public void FifteenJoins_Pooled_ReturnsEveryBuffer() {
		using var ledger = new PoolLedger();
		using (var rows = _authors.Query()
			       .JoinWithAuthorProfile().JoinWithBook().CountJoinWithBook()
			       .JoinWithAuthorProfile().JoinWithBook().CountJoinWithBook()
			       .JoinWithAuthorProfile().JoinWithBook().CountJoinWithBook()
			       .JoinWithAuthorProfile().JoinWithBook().CountJoinWithBook()
			       .JoinWithAuthorProfile().JoinWithBook().CountJoinWithBook()
			       .ExecutePooled()) {
			// Map consumes the result, so one projection reads every level checked.
			var read = rows.Map(r => (r.Left.Id, r.Right4?.Bio, r.Right8.Count, r.Right12,
				Titles: string.Join(",", r.Right14.AsSpan().ToArray().Select(b => b.Title).Order()))).ToArray();
			Assert.That(read.Select(r => (r.Id, r.Bio, r.Count, r.Right12)).ToArray(), Is.EquivalentTo(Expected));
			Assert.That(read.Select(r => r.Titles).ToArray(), Is.EquivalentTo(new[] { "Hobbit,LOTR", "Foundation", "" }));
		}
		ledger.AssertBalanced();
	}

	[TestCase(false)]
	[TestCase(true)]
	public void FifteenJoins_Prepared_MatchesEager(bool frozen) {
		var builder = _authors.Prepare<int>().WithId(static id => id)
			.JoinWithAuthorProfile().JoinWithBook().CountJoinWithBook()
			.JoinWithAuthorProfile().JoinWithBook().CountJoinWithBook()
			.JoinWithAuthorProfile().JoinWithBook().CountJoinWithBook()
			.JoinWithAuthorProfile().JoinWithBook().CountJoinWithBook()
			.JoinWithAuthorProfile().JoinWithBook().CountJoinWithBook();

		foreach (var (id, bio, books, count) in Expected) {
			var rows = frozen ? builder.BuildFrozen().Execute(id) : builder.Build().Execute(id);
			Assert.That(rows.Map(r => (r.Left.Id, r.Right10?.Bio, r.Right11.Count, r.Right15)).ToArray(), Is.EqualTo(new[] { (id, bio, books, count) }));
			using var pooled = frozen ? builder.BuildFrozen().ExecutePooled(id) : builder.Build().ExecutePooled(id);
			Assert.That(pooled.Map(r => (r.Right13?.Bio, r.Right14.Count, r.Right3)).ToArray(), Is.EqualTo(new[] { (bio, books, count) }));
		}
	}
}
