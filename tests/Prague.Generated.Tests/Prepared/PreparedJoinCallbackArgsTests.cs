namespace Prague.Generated.Tests.Prepared;

using NUnit.Framework;
using Prague.Core;
using Prague.Generated.Tests.Join;
using static PreparedParity;

/// <summary>
///   A prepared join's callback is a nested prepared query over the right cache: it gets the right cache's prepared
///   builder with the query's <c>TArgs</c>, runs once at build, and narrows the right side per execution from that
///   execution's arguments — selectors, an argument <c>Where</c>, a branch. Every shape is checked against the eager
///   query written with the same values, through <c>Build()</c> and <c>BuildFrozen()</c>, across executions whose
///   arguments change.
/// </summary>
[TestFixture]
public class PreparedJoinCallbackArgsTests {
	private readonly record struct Window(int MinYear, int BookId, bool OddOnly);

	private DataCacheRegistry _registry = null!;
	private AuthorCache _authors = null!;
	private BookCache _books = null!;
	private AuthorProfileCache _profiles = null!;

	private static readonly Window[] Windows = [new(1990, 3, false), new(1994, 14, true), new(1996, 25, false), new(2050, 0, true)];

	[SetUp]
	public void SetUp() {
		_registry = new DataCacheRegistryBuilder()
			.Register<AuthorCache>()
			.Register<BookCache>()
			.Register<AuthorProfileCache>()
			.Build();
		_authors = _registry.GetCache<AuthorCache>();
		_books = _registry.GetCache<BookCache>();
		_profiles = _registry.GetCache<AuthorProfileCache>();

		for (var a = 0; a < 12; a++)
			_authors.AddOrUpdate(new Author { Id = a, Name = $"A{a}", Country = a % 2 == 0 ? "UK" : "US" });
		for (var b = 0; b < 40; b++)
			_books.AddOrUpdate(new Book { Id = b, Title = $"B{b}", AuthorId = b % 11, Year = 1990 + b % 7 });
		for (var p = 0; p < 6; p++)
			_profiles.AddOrUpdate(new AuthorProfile { Id = p, AuthorId = p, Bio = $"bio{p}", Website = "" });
	}

	private static string ManyRow(JoinResult<Author, QueryResults<Book>> r) {
		var ids = new int[r.Right.Count];
		for (var i = 0; i < ids.Length; i++)
			ids[i] = r.Right[i].Id;
		Array.Sort(ids);
		return r.Left.Id + "|" + string.Join(',', ids);
	}

	private static string OneRow(JoinResult<Author, AuthorProfile?> r) => $"{r.Left.Id}|{(r.Right is null ? "-" : r.Right.Id.ToString())}";

	private static string CountRow(JoinResult<Author, int> r) => $"{r.Left.Id}|{r.Right}";

	[Test]
	public void JoinMany_ArgWhere_FollowsTheArguments() {
		var built = _authors.Prepare<Window>().JoinWithBook(static q => q.Where(static (b, in a) => b.Year >= a.MinYear)).Build();
		var frozen = _authors.Prepare<Window>().JoinWithBook(static q => q.Where(static (b, in a) => b.Year >= a.MinYear)).BuildFrozen();
		foreach (var w in Windows) {
			var eager = () => _authors.Query().JoinWithBook(q => q.Where(b => b.Year >= w.MinYear));
			AssertSame(eager().Execute(), built.Execute(w), ManyRow);
			AssertSame(eager().Execute(), frozen.Execute(w), ManyRow);
			using var pooled = frozen.ExecutePooled(w);
			AssertSame(eager().Execute(), pooled, ManyRow);
			Assert.That(frozen.Count(w), Is.EqualTo(eager().Count()));
		}
	}

	[Test]
	public void JoinMany_KeySelector_FollowsTheArguments() {
		var built = _authors.Prepare<Window>().JoinWithBook(static q => q.WithId(static a => a.BookId)).Build();
		var frozen = _authors.Prepare<Window>().JoinWithBook(static q => q.WithId(static a => a.BookId)).BuildFrozen();
		foreach (var w in Windows) {
			var eager = () => _authors.Query().JoinWithBook(q => q.WithId(w.BookId));
			AssertSame(eager().Execute(), built.Execute(w), ManyRow);
			AssertSame(eager().Execute(), frozen.Execute(w), ManyRow);
		}
	}

	[Test]
	public void InnerJoinMany_And_CountJoin_FollowTheArguments() {
		var inner = _authors.Prepare<Window>().InnerJoinWithBook(static q => q.Where(static (b, in a) => b.Year >= a.MinYear)).BuildFrozen();
		var count = _authors.Prepare<Window>().CountJoinWithBook(static q => q.Where(static (b, in a) => b.Year >= a.MinYear)).BuildFrozen();
		var innerCount = _authors.Prepare<Window>().InnerCountJoinWithBook(static q => q.Where(static (b, in a) => b.Year >= a.MinYear)).Build();
		foreach (var w in Windows) {
			AssertSame(_authors.Query().InnerJoinWithBook(q => q.Where(b => b.Year >= w.MinYear)).Execute(), inner.Execute(w), ManyRow);
			Assert.That(inner.Count(w), Is.EqualTo(_authors.Query().InnerJoinWithBook(q => q.Where(b => b.Year >= w.MinYear)).Count()));
			AssertSame(_authors.Query().CountJoinWithBook(q => q.Where(b => b.Year >= w.MinYear)).Execute(), count.Execute(w), CountRow);
			AssertSame(_authors.Query().InnerCountJoinWithBook(q => q.Where(b => b.Year >= w.MinYear)).Execute(), innerCount.Execute(w), CountRow);
		}
	}

	[Test]
	public void JoinOne_ArgWhere_FollowsTheArguments() {
		var outer = _authors.Prepare<Window>().JoinWithAuthorProfile(static q => q.Where(static (p, in a) => p.Id % 2 == (a.OddOnly ? 1 : 0))).BuildFrozen();
		var inner = _authors.Prepare<Window>().InnerJoinWithAuthorProfile(static q => q.Where(static (p, in a) => p.Id % 2 == (a.OddOnly ? 1 : 0))).Build();
		foreach (var w in Windows) {
			var parity = w.OddOnly ? 1 : 0;
			AssertSame(_authors.Query().JoinWithAuthorProfile(q => q.Where(p => p.Id % 2 == parity)).Execute(), outer.Execute(w), OneRow);
			AssertSame(_authors.Query().InnerJoinWithAuthorProfile(q => q.Where(p => p.Id % 2 == parity)).Execute(), inner.Execute(w), OneRow);
		}
	}

	[Test]
	public void BranchInTheCallback_FollowsTheArguments() {
		var frozen = _authors.Prepare<Window>()
			.JoinWithBook(static q => q.If(static a => a.OddOnly, static b => b.Where(static x => x.Id % 2 == 1)))
			.BuildFrozen();
		foreach (var w in Windows) {
			var eager = w.OddOnly
				? _authors.Query().JoinWithBook(q => q.Where(x => x.Id % 2 == 1)).Execute()
				: _authors.Query().JoinWithBook().Execute();
			AssertSame(eager, frozen.Execute(w), ManyRow);
		}
	}

	[Test]
	public void TheCallbackRunsOnce_AtBuild() {
		var calls = 0;
		var built = _authors.Prepare<Window>().JoinWithBook(q => {
			calls++;
			return q.Where(static (b, in a) => b.Year >= a.MinYear);
		}).Build();
		Assert.That(calls, Is.EqualTo(1));
		foreach (var w in Windows)
			built.Execute(w);
		Assert.That(calls, Is.EqualTo(1));
	}

	[Test]
	public void AConstantCallback_StillFuses() {
		var frozen = _authors.Prepare<Window>().WithId(static a => a.BookId % 12).JoinWithBook(static q => q.Where(static b => b.Year >= 1993)).BuildFrozen();
		Assert.That(frozen.Explain(), Does.Contain("executor: Pipeline").And.Contain("fused: 1"));
		foreach (var w in Windows)
			AssertSame(_authors.Query().WithId(w.BookId % 12).JoinWithBook(q => q.Where(b => b.Year >= 1993)).Execute(), frozen.Execute(w), ManyRow);
	}

	[Test]
	public void AnArgumentCallback_RunsUnfused_AfterTheNarrowing() {
		var frozen = _authors.Prepare<Window>().WithId(static a => a.BookId % 12)
			.JoinWithBook(static q => q.Where(static (b, in a) => b.Year >= a.MinYear)).BuildFrozen();
		TestContext.Out.WriteLine(frozen.Explain());
		foreach (var w in Windows)
			AssertSame(_authors.Query().WithId(w.BookId % 12).JoinWithBook(q => q.Where(b => b.Year >= w.MinYear)).Execute(), frozen.Execute(w), ManyRow);
	}

	[Test]
	public void ConcurrentExecutions_EachSeeTheirOwnArguments() {
		var frozen = _authors.Prepare<Window>().JoinWithBook(static q => q.Where(static (b, in a) => b.Year >= a.MinYear)).BuildFrozen();
		var expected = Windows.Select(w => _authors.Query().JoinWithBook(q => q.Where(b => b.Year >= w.MinYear)).Execute().Select(ManyRow).Order().ToArray()).ToArray();
		Parallel.For(0, 2000, i => {
			var k = i % Windows.Length;
			using var rows = frozen.ExecutePooled(Windows[k]);
			Assert.That(rows.Select(ManyRow).Order().ToArray(), Is.EqualTo(expected[k]));
		});
	}

	[Test]
	public void AnExecutionInsideAPredicate_DoesNotDisturbTheOuterArguments() {
		var innerQuery = _authors.Prepare<Window>().JoinWithBook(static q => q.Where(static (b, in a) => b.Year >= a.MinYear)).Build();
		var outer = _authors.Prepare<Window>()
			.JoinWithBook(q => q.Where((b, in a) => innerQuery.Count(new Window(2050, 0, false)) >= 0 && b.Year >= a.MinYear))
			.Build();
		foreach (var w in Windows)
			AssertSame(_authors.Query().JoinWithBook(q => q.Where(b => b.Year >= w.MinYear)).Execute(), outer.Execute(w), ManyRow);
	}
}
