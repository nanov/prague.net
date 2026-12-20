namespace Prague.Generated.Tests.Prepared;

using System.Reflection;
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
			.Register<FknCategoryCache>()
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
		_categories = _registry.GetCache<FknCategoryCache>();
		for (var c = 0; c < 20; c++)
			_categories.AddOrUpdate(new FknCategory { Id = c, ParentId = c / 3, Name = $"C{c}" });
	}

	private FknCategoryCache _categories = null!;

	private static string CategoryRow(JoinResult<FknCategory, FknCategory?> r) => $"{r.Left.Id}|{(r.Right is null ? "-" : r.Right.Id.ToString())}";

	private static string ManyRow(JoinResult<Author, QueryResults<Book>> r) {
		var ids = new int[r.Right.Count];
		for (var i = 0; i < ids.Length; i++)
			ids[i] = r.Right[i].Id;
		Array.Sort(ids);
		return r.Left.Id + "|" + string.Join(',', ids);
	}

	private static string OneRow(JoinResult<Author, AuthorProfile?> r) => $"{r.Left.Id}|{(r.Right is null ? "-" : r.Right.Id.ToString())}";

	private static string CountRow<T>(JoinResult<Author, JoinCount<T>> r) => $"{r.Left.Id}|{r.Right}";

	[Test]
	public void JoinMany_ArgWhere_FollowsTheArguments() {
		var built = _authors.Prepare<Window>().JoinWithBook(static q => q.Where(static (b, in a) => b.Year >= a.MinYear)).Build();
		var frozen = _authors.Prepare<Window>().JoinWithBook(static q => q.Where(static (b, in a) => b.Year >= a.MinYear)).BuildFrozen();
		foreach (var w in Windows) {
			var eager = () => _authors.Query().JoinWithBook(q => q.Where(b => b.Year >= w.MinYear));
			AssertSame(eager().Execute(), built.Execute(w), ManyRow);
			AssertSame(eager().Execute(), frozen.Execute(w), ManyRow);
			// AssertSame disposes both: the pooled result is handed over, not disposed again.
			AssertSame(eager().Execute(), frozen.ExecutePooled(w), ManyRow);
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
		Assert.That(frozen.Explain(), Does.Contain("executor: Pipeline").And.Contain("joins: 1 (fused: 1,"));
		foreach (var w in Windows)
			AssertSame(_authors.Query().WithId(w.BookId % 12).JoinWithBook(q => q.Where(b => b.Year >= 1993)).Execute(), frozen.Execute(w), ManyRow);
	}

	// ── Fused: an argument callback compiled into checks bound per execution ─────────────────────────────

	private readonly record struct At(int AuthorId, int MinYear, int BookId, bool OddOnly);

	// Every author against every window: the frozen pipeline's fused fill against the eager query written with the values.
	private static IEnumerable<At> Everywhere() {
		foreach (var w in Windows)
			for (var author = 0; author < 12; author++)
				yield return new(author, w.MinYear, w.BookId, w.OddOnly);
	}

	private static void AssertFused<T>(FrozenQuery<At, T> frozen)
		=> Assert.That(frozen.Explain(), Does.Contain("executor: Pipeline").And.Contain("joins: 1 (fused: 1,"), frozen.Explain());

	[Test]
	public void AnArgumentWhere_Fuses() {
		var frozen = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.JoinWithBook(static q => q.Where(static (b, in a) => b.Year >= a.MinYear)).BuildFrozen();
		var inner = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.InnerJoinWithBook(static q => q.Where(static (b, in a) => b.Year >= a.MinYear)).BuildFrozen();
		AssertFused(frozen);
		AssertFused(inner);
		var depth = ArgPredicatePool<Book, At>.Mark();
		foreach (var at in Everywhere()) {
			var eager = () => _authors.Query().WithId(at.AuthorId).JoinWithBook(q => q.Where(b => b.Year >= at.MinYear));
			var eagerInner = () => _authors.Query().WithId(at.AuthorId).InnerJoinWithBook(q => q.Where(b => b.Year >= at.MinYear));
			AssertSame(eager().Execute(), frozen.Execute(at), ManyRow);
			AssertSame(eager().Execute(), frozen.ExecutePooled(at), ManyRow);
			AssertSame(eagerInner().Execute(), inner.Execute(at), ManyRow);
			Assert.That(inner.Count(at), Is.EqualTo(eagerInner().Count()));
		}
		Assert.That(ArgPredicatePool<Book, At>.Mark(), Is.EqualTo(depth));
	}

	[Test]
	public void CountJoins_WithAnArgumentWhere_Fuse() {
		var count = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.CountJoinWithBook(static q => q.Where(static (b, in a) => b.Year >= a.MinYear)).BuildFrozen();
		var innerCount = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.InnerCountJoinWithBook(static q => q.Where(static (b, in a) => b.Year >= a.MinYear)).BuildFrozen();
		AssertFused(count);
		AssertFused(innerCount);
		foreach (var at in Everywhere()) {
			AssertSame(_authors.Query().WithId(at.AuthorId).CountJoinWithBook(q => q.Where(b => b.Year >= at.MinYear)).Execute(), count.Execute(at), CountRow);
			AssertSame(_authors.Query().WithId(at.AuthorId).InnerCountJoinWithBook(q => q.Where(b => b.Year >= at.MinYear)).Execute(), innerCount.Execute(at), CountRow);
			Assert.That(innerCount.Count(at), Is.EqualTo(_authors.Query().WithId(at.AuthorId).InnerCountJoinWithBook(q => q.Where(b => b.Year >= at.MinYear)).Count()));
		}
	}

	// An index narrowing from the arguments next to constant and argument Wheres: one step bound per execution, the
	// Wheres composed into one predicate in declaration order.
	[Test]
	public void AnArgumentKeyStep_WithMixedWheres_Fuses() {
		var frozen = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.JoinWithBook(static q => q.WithId(static a => a.BookId).Where(static b => b.Id % 2 == 0).Where(static (b, in a) => b.Year >= a.MinYear))
			.BuildFrozen();
		var wheres = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.JoinWithBook(static q => q.Where(static b => b.Id % 2 == 0).Where(static (b, in a) => b.Year >= a.MinYear)).BuildFrozen();
		AssertFused(frozen);
		AssertFused(wheres);
		foreach (var at in Everywhere()) {
			AssertSame(_authors.Query().WithId(at.AuthorId).JoinWithBook(q => q.WithId(at.BookId).Where(b => b.Id % 2 == 0).Where(b => b.Year >= at.MinYear)).Execute(),
				frozen.Execute(at), ManyRow);
			AssertSame(_authors.Query().WithId(at.AuthorId).JoinWithBook(q => q.Where(b => b.Id % 2 == 0).Where(b => b.Year >= at.MinYear)).Execute(),
				wheres.Execute(at), ManyRow);
		}
	}

	[Test]
	public void JoinOne_AnArgumentWhere_Fuses() {
		var outer = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.JoinWithAuthorProfile(static q => q.Where(static (p, in a) => p.Id % 2 == (a.OddOnly ? 1 : 0))).BuildFrozen();
		var inner = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.InnerJoinWithAuthorProfile(static q => q.Where(static (p, in a) => p.Id % 2 == (a.OddOnly ? 1 : 0))).BuildFrozen();
		AssertFused(outer);
		AssertFused(inner);
		var depth = ArgPredicatePool<AuthorProfile, At>.Mark();
		foreach (var at in Everywhere()) {
			var parity = at.OddOnly ? 1 : 0;
			AssertSame(_authors.Query().WithId(at.AuthorId).JoinWithAuthorProfile(q => q.Where(p => p.Id % 2 == parity)).Execute(), outer.Execute(at), OneRow);
			AssertSame(_authors.Query().WithId(at.AuthorId).InnerJoinWithAuthorProfile(q => q.Where(p => p.Id % 2 == parity)).Execute(), inner.Execute(at), OneRow);
			Assert.That(inner.Count(at), Is.EqualTo(_authors.Query().WithId(at.AuthorId).InnerJoinWithAuthorProfile(q => q.Where(p => p.Id % 2 == parity)).Count()));
		}
		Assert.That(ArgPredicatePool<AuthorProfile, At>.Mark(), Is.EqualTo(depth));
	}

	[Test]
	public void FusedExecutions_RunConcurrently_EachWithItsOwnArguments() {
		var frozen = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.JoinWithBook(static q => q.Where(static (b, in a) => b.Year >= a.MinYear)).BuildFrozen();
		AssertFused(frozen);
		var cases = Everywhere().ToArray();
		var expected = cases.Select(at => Rows(_authors.Query().WithId(at.AuthorId).JoinWithBook(q => q.Where(b => b.Year >= at.MinYear)).Execute())).ToArray();
		Parallel.For(0, 4000, i => {
			var at = cases[i % cases.Length];
			Assert.That(Rows(frozen.Execute(at)), Is.EqualTo(expected[i % cases.Length]));
		});

		static string Rows(QueryResults<JoinResult<Author, QueryResults<Book>>> rows) => string.Join(";", rows.Select(ManyRow).Order());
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

	// A cache joined to itself: the left and the right argument Where rent from one pool, and every execution must
	// hand back what it rented — the depth ratcheting up by one per execution was the bug.
	[Test]
	public void SelfJoin_ArgWhereOnBothSides_ReturnsThePool() {
		var built = _categories.Prepare<int>().Where(static (c, in min) => c.Id >= min)
			.JoinWithFknCategory(static q => q.Where(static (p, in min) => p.Id >= min / 2)).Build();
		var frozen = _categories.Prepare<int>().Where(static (c, in min) => c.Id >= min)
			.JoinWithFknCategory(static q => q.Where(static (p, in min) => p.Id >= min / 2)).BuildFrozen();
		var depth = ArgPredicatePool<FknCategory, int>.Mark();
		for (var round = 0; round < 50; round++) {
			foreach (var min in new[] { 0, 4, 9, 30 }) {
				var eager = _categories.Query().Where(c => c.Id >= min).JoinWithFknCategory(q => q.Where(p => p.Id >= min / 2)).Execute();
				AssertSame(eager, built.Execute(min), CategoryRow);
				AssertSame(_categories.Query().Where(c => c.Id >= min).JoinWithFknCategory(q => q.Where(p => p.Id >= min / 2)).Execute(), frozen.ExecutePooled(min),
					CategoryRow);
			}
		}
		Assert.That(ArgPredicatePool<FknCategory, int>.Mark(), Is.EqualTo(depth));
	}

	// BuildFrozen() inside a running execution with the same TArgs: the build probe must not see that execution's
	// arguments, or a fused check would keep them for good.
	[Test]
	public void BuildFrozenInsideAnExecution_DoesNotKeepItsArguments() {
		FrozenQuery<Window, JoinResult<Author, QueryResults<Book>>>? inner = null;
		var outer = _authors.Prepare<Window>().JoinWithBook(q => q.Where((b, in a) => {
			inner ??= _authors.Prepare<Window>().WithId(static a => a.BookId % 12)
				.JoinWithBook(static q => q.Where(static (b, in a) => b.Year >= a.MinYear)).BuildFrozen();
			return b.Year >= a.MinYear;
		})).Build();
		outer.Execute(Windows[2]);
		Assert.That(inner, Is.Not.Null);
		foreach (var w in Windows)
			AssertSame(_authors.Query().WithId(w.BookId % 12).JoinWithBook(q => q.Where(b => b.Year >= w.MinYear)).Execute(), inner!.Execute(w), ManyRow);
	}

	[Test]
	public void OrAndMatchInTheCallback_FollowTheArguments() {
		var or = _authors.Prepare<Window>()
			.JoinWithBook(static q => q.Or(static b => b.WithId(static a => a.BookId), static b => b.WithId(5))).BuildFrozen();
		var match = _authors.Prepare<Window>()
			.JoinWithBook(static q => q.Match(static a => a.OddOnly, static m => m
				.Case(true, static b => b.Where(static x => x.Id % 2 == 1))
				.Default(static b => b.Where(static (x, in a) => x.Year >= a.MinYear))))
			.Build();
		foreach (var w in Windows) {
			AssertSame(_authors.Query().JoinWithBook(q => q.Or(b => b.WithId(w.BookId), b => b.WithId(5))).Execute(), or.Execute(w), ManyRow);
			var eager = w.OddOnly
				? _authors.Query().JoinWithBook(q => q.Where(x => x.Id % 2 == 1)).Execute()
				: _authors.Query().JoinWithBook(q => q.Where(x => x.Year >= w.MinYear)).Execute();
			AssertSame(eager, match.Execute(w), ManyRow);
		}
	}

	[Test]
	public void Build_CountAndInnerCount_WithAKeySelector() {
		var count = _authors.Prepare<Window>().CountJoinWithBook(static q => q.WithId(static a => a.BookId)).Build();
		var innerCount = _authors.Prepare<Window>().InnerCountJoinWithBook(static q => q.WithId(static a => a.BookId)).Build();
		foreach (var w in Windows) {
			AssertSame(_authors.Query().CountJoinWithBook(q => q.WithId(w.BookId)).Execute(), count.Execute(w), CountRow);
			AssertSame(_authors.Query().InnerCountJoinWithBook(q => q.WithId(w.BookId)).Execute(), innerCount.Execute(w), CountRow);
			Assert.That(innerCount.Count(w), Is.EqualTo(_authors.Query().InnerCountJoinWithBook(q => q.WithId(w.BookId)).Count()));
		}
	}

	// Decided at build: only a chain with a recorded join filter that reads the arguments binds them per execution.
	[Test]
	public void OnlyAPlanWithAPreparedJoinFilter_BindsTheArguments() {
		Assert.That(PreparedJoinPlan.BindsArgs(_authors.Prepare<Window>().JoinWithBook()._resolverChain), Is.False);
		Assert.That(PreparedJoinPlan.BindsArgs(_authors.Query().JoinWithBook(static q => q.Where(static b => b.Year > 0))._resolverChain), Is.False);
		Assert.That(PreparedJoinPlan.BindsArgs(_authors.Prepare<Window>().JoinWithBook(static q => q.Where(static b => b.Year > 0))._resolverChain), Is.False);
		Assert.That(PreparedJoinPlan.BindsArgs(_authors.Prepare<Window>().JoinWithBook(static q => q.Where(static (b, in a) => b.Year > a.MinYear))._resolverChain), Is.True);
		Assert.That(PreparedJoinPlan.BindsArgs(_authors.Prepare<Window>().JoinWithAuthorProfile()
			.JoinWithBook(static q => q.WithId(static a => a.BookId))._resolverChain), Is.True);
	}

	// A constant callback the build probe refuses (an Or) compiles through the pipeline; its pooled frame needs a scope
	// only where the plan fuses the join. Unfused, it replays and reads no argument; uncompiled (a replay), likewise.
	[Test]
	public void APipelineBoundFilter_BindsAScopeOnlyWhereItFuses() {
		var chain = _authors.Prepare<At>().JoinWithBook(static q => q.Or(static b => b.WithId(3), static b => b.WithId(14)))._resolverChain;
		Assert.That(PreparedJoinPlan.BindsArgs(chain), Is.False, "uncompiled");
		var compiler = new FusedFilterCompiler();
		chain.Execute(ref compiler);
		Assert.That(PreparedJoinPlan.BindsArgs(chain, 1 << 1), Is.True, "fused at its position");
		Assert.That(PreparedJoinPlan.BindsArgs(chain, 0), Is.False, "left unfused");

		var reads = _authors.Prepare<At>().JoinWithBook(static q => q.Or(static b => b.WithId(static a => a.BookId), static b => b.WithId(14)))._resolverChain;
		Assert.That(PreparedJoinPlan.BindsArgs(reads, 0), Is.True, "reads the arguments: an unfused replay needs them");
	}

	// BindsArgs reads FilterTarget; a filtered resolver that kept the interface's null default would make an
	// argument-reading callback throw at its first execution. Every Core resolver with a parameter constrained to IJoinFilter<> overrides it.
	[Test]
	public void EveryFilteredResolver_ExposesItsFilterTarget() {
		var resolvers = typeof(IJoinResolver).Assembly.GetTypes()
			.Where(t => t.IsValueType && typeof(IJoinResolver).IsAssignableFrom(t)
				&& t.GetGenericArguments().Any(a => a.GetGenericParameterConstraints()
					.Any(c => c.IsGenericType && c.GetGenericTypeDefinition() == typeof(IJoinFilter<>))))
			.ToArray();
		Assert.That(resolvers, Has.Length.GreaterThanOrEqualTo(8));
		var getter = typeof(IJoinResolver).GetProperty("FilterTarget", BindingFlags.Instance | BindingFlags.NonPublic)!.GetMethod!;
		foreach (var resolver in resolvers) {
			var map = resolver.GetInterfaceMap(typeof(IJoinResolver));
			var target = map.TargetMethods[Array.IndexOf(map.InterfaceMethods, getter)];
			Assert.That(target.DeclaringType, Is.EqualTo(resolver), resolver.Name);
		}
	}

	// Fused, a cache joined to itself: the main chain's argument Where and the join's fused predicate rent from one
	// pool, and each execution hands both back.
	[Test]
	public void SelfJoin_Fused_ReturnsThePool() {
		var frozen = _categories.Prepare<int>().WithId(static id => id % 20).Where(static (c, in id) => c.Id >= id / 3)
			.JoinWithFknCategory(static q => q.Where(static (p, in id) => p.Id <= id)).BuildFrozen();
		Assert.That(frozen.Explain(), Does.Contain("executor: Pipeline").And.Contain("joins: 1 (fused: 1,"), frozen.Explain());
		var depth = ArgPredicatePool<FknCategory, int>.Mark();
		for (var round = 0; round < 20; round++)
			for (var id = 0; id < 40; id++) {
				AssertSame(_categories.Query().WithId(id % 20).Where(c => c.Id >= id / 3).JoinWithFknCategory(q => q.Where(p => p.Id <= id)).Execute(), frozen.Execute(id),
					CategoryRow);
				AssertSame(_categories.Query().WithId(id % 20).Where(c => c.Id >= id / 3).JoinWithFknCategory(q => q.Where(p => p.Id <= id)).Execute(),
					frozen.ExecutePooled(id), CategoryRow);
			}
		Assert.That(ArgPredicatePool<FknCategory, int>.Mark(), Is.EqualTo(depth));
	}

	// A fused JoinOne's argument predicate is bound per execution through BindFusedArgs; one that kept the interface's
	// default would run it on a boxed copy and pass every right. Every fused-lookup resolver implements it.
	[Test]
	public void EveryFusedLookupResolver_BindsItsArguments() {
		var getter = typeof(IJoinResolver).GetMethod("BindFusedArgs", BindingFlags.Instance | BindingFlags.NonPublic)!;
		var supports = typeof(IJoinResolver).GetProperty("SupportsFusedLookup", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!.GetMethod!;
		var resolvers = typeof(IJoinResolver).Assembly.GetTypes()
			.Where(t => t.IsValueType && typeof(IJoinResolver).IsAssignableFrom(t))
			.Where(t => {
				var map = t.GetInterfaceMap(typeof(IJoinResolver));
				return map.TargetMethods[Array.IndexOf(map.InterfaceMethods, supports)].DeclaringType == t;
			})
			.ToArray();
		Assert.That(resolvers, Has.Length.GreaterThanOrEqualTo(4));
		foreach (var resolver in resolvers) {
			var map = resolver.GetInterfaceMap(typeof(IJoinResolver));
			Assert.That(map.TargetMethods[Array.IndexOf(map.InterfaceMethods, getter)].DeclaringType, Is.EqualTo(resolver), resolver.Name);
		}
	}

	// A resolver that keeps a compiled filter may hold a pipeline frame, pooled per execution: without HoldsFusedFrame
	// the plan binds no scope, and the frame is never handed back. Every resolver with a _fusedFilter reports it.
	[Test]
	public void EveryResolverKeepingAFusedFilter_ReportsItsFrame() {
		var holds = typeof(IJoinResolver).GetProperty("HoldsFusedFrame", BindingFlags.Instance | BindingFlags.NonPublic)!.GetMethod!;
		var resolvers = typeof(IJoinResolver).Assembly.GetTypes()
			.Where(t => t.IsValueType && typeof(IJoinResolver).IsAssignableFrom(t))
			.Where(t => t.GetField("_fusedFilter", BindingFlags.Instance | BindingFlags.NonPublic) is not null)
			.ToArray();
		Assert.That(resolvers, Has.Length.GreaterThanOrEqualTo(4));
		foreach (var resolver in resolvers) {
			var map = resolver.GetInterfaceMap(typeof(IJoinResolver));
			Assert.That(map.TargetMethods[Array.IndexOf(map.InterfaceMethods, holds)].DeclaringType, Is.EqualTo(resolver), resolver.Name);
		}
	}

	// A fused execution inside a fused predicate on the same thread: the inner one binds, rents and hands back its own
	// frame and box; the outer one's are where it left them.
	[Test]
	public void AFusedExecutionInsideAFusedPredicate_KeepsTheOuterBinding() {
		var innerQuery = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.JoinWithBook(static q => q.WithId(static a => a.BookId).Where(static (b, in a) => b.Year >= a.MinYear)).BuildFrozen();
		var outer = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.JoinWithBook(q => q.WithId(static a => a.BookId).Where((b, in a) => innerQuery.Count(new At(a.AuthorId, 2050, b.Id, false)) >= 0 && b.Year >= a.MinYear))
			.BuildFrozen();
		AssertFused(innerQuery);
		AssertFused(outer);
		var books = ArgPredicatePool<Book, At>.Mark();
		foreach (var at in Everywhere())
			AssertSame(_authors.Query().WithId(at.AuthorId).JoinWithBook(q => q.WithId(at.BookId).Where(b => b.Year >= at.MinYear)).Execute(), outer.Execute(at), ManyRow);
		Assert.That(ArgPredicatePool<Book, At>.Mark(), Is.EqualTo(books));
		Assert.That(FusedArgFramePool<At>.Mark(), Is.Zero);
	}

	// ── Composites fuse: the pipeline's own binder chooses the arms and binds the Ors once per execution ─────

	[Test]
	public void AnIfInTheCallback_Fuses() {
		var whereArm = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.JoinWithBook(static q => q.If(static a => a.OddOnly, static b => b.Where(static (x, in a) => x.Year >= a.MinYear))).BuildFrozen();
		var stepArm = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.JoinWithBook(static q => q.If(static a => a.OddOnly, static b => b.WithId(static a => a.BookId))).BuildFrozen();
		AssertFused(whereArm);
		AssertFused(stepArm);
		foreach (var at in Everywhere()) {
			var eagerWhere = at.OddOnly
				? _authors.Query().WithId(at.AuthorId).JoinWithBook(q => q.Where(x => x.Year >= at.MinYear)).Execute()
				: _authors.Query().WithId(at.AuthorId).JoinWithBook().Execute();
			var eagerStep = at.OddOnly
				? _authors.Query().WithId(at.AuthorId).JoinWithBook(q => q.WithId(at.BookId)).Execute()
				: _authors.Query().WithId(at.AuthorId).JoinWithBook().Execute();
			AssertSame(eagerWhere, whereArm.Execute(at), ManyRow);
			AssertSame(eagerStep, stepArm.Execute(at), ManyRow);
		}
	}

	[Test]
	public void AMatchInTheCallback_Fuses() {
		var frozen = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.JoinWithBook(static q => q.Match(static a => a.OddOnly, static m => m
				.Case(true, static b => b.Where(static x => x.Id % 2 == 1))
				.Default(static b => b.WithId(static a => a.BookId).Where(static (x, in a) => x.Year >= a.MinYear))))
			.BuildFrozen();
		var inner = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.InnerJoinWithBook(static q => q.Match(static a => a.OddOnly, static m => m
				.Case(true, static b => b.Where(static x => x.Id % 2 == 1))
				.Default(static b => b.WithId(static a => a.BookId).Where(static (x, in a) => x.Year >= a.MinYear))))
			.BuildFrozen();
		AssertFused(frozen);
		AssertFused(inner);
		foreach (var at in Everywhere()) {
			var eager = () => at.OddOnly
				? _authors.Query().WithId(at.AuthorId).JoinWithBook(q => q.Where(x => x.Id % 2 == 1))
				: _authors.Query().WithId(at.AuthorId).JoinWithBook(q => q.WithId(at.BookId).Where(x => x.Year >= at.MinYear));
			var eagerInner = () => at.OddOnly
				? _authors.Query().WithId(at.AuthorId).InnerJoinWithBook(q => q.Where(x => x.Id % 2 == 1))
				: _authors.Query().WithId(at.AuthorId).InnerJoinWithBook(q => q.WithId(at.BookId).Where(x => x.Year >= at.MinYear));
			AssertSame(eager().Execute(), frozen.Execute(at), ManyRow);
			AssertSame(eagerInner().Execute(), inner.Execute(at), ManyRow);
			Assert.That(inner.Count(at), Is.EqualTo(eagerInner().Count()));
		}
	}

	[Test]
	public void AnOrInTheCallback_Fuses() {
		var frozen = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.JoinWithBook(static q => q.Or(static b => b.WithId(static a => a.BookId), static b => b.WithId(static a => a.BookId + 11))
				.Where(static (x, in a) => x.Year >= a.MinYear)).BuildFrozen();
		var count = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.CountJoinWithBook(static q => q.Or(static b => b.WithId(static a => a.BookId), static b => b.WithId(static a => a.BookId + 11))).BuildFrozen();
		AssertFused(frozen);
		AssertFused(count);
		foreach (var at in Everywhere()) {
			AssertSame(_authors.Query().WithId(at.AuthorId).JoinWithBook(q => q.Or(b => b.WithId(at.BookId), b => b.WithId(at.BookId + 11)).Where(x => x.Year >= at.MinYear))
				.Execute(), frozen.Execute(at), ManyRow);
			AssertSame(_authors.Query().WithId(at.AuthorId).CountJoinWithBook(q => q.Or(b => b.WithId(at.BookId), b => b.WithId(at.BookId + 11))).Execute(),
				count.Execute(at), CountRow);
		}
	}

	// Past four narrowings (the first fused form's limit), up to the pipeline's own.
	[Test]
	public void ManyNarrowings_Fuse() {
		var frozen = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.JoinWithBook(static q => q.WithId(static a => a.BookId).WithId(static a => a.BookId).WithId(static a => a.BookId).WithId(static a => a.BookId)
				.WithId(static a => a.BookId).WithId(static a => a.BookId).Where(static (b, in a) => b.Year >= a.MinYear)).BuildFrozen();
		AssertFused(frozen);
		foreach (var at in Everywhere())
			AssertSame(_authors.Query().WithId(at.AuthorId).JoinWithBook(q => q.WithId(at.BookId).Where(b => b.Year >= at.MinYear)).Execute(), frozen.Execute(at), ManyRow);
	}

	// Composite executions on many threads: each binds its own arms and Ors into its own pooled frame.
	[Test]
	public void FusedComposites_RunConcurrently() {
		var frozen = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.JoinWithBook(static q => q.Match(static a => a.OddOnly, static m => m
				.Case(true, static b => b.Or(static o => o.WithId(static a => a.BookId), static o => o.WithId(static a => a.BookId + 11)))
				.Default(static b => b.Where(static (x, in a) => x.Year >= a.MinYear))))
			.BuildFrozen();
		AssertFused(frozen);
		var cases = Everywhere().ToArray();
		var expected = cases.Select(at => Rows(at.OddOnly
			? _authors.Query().WithId(at.AuthorId).JoinWithBook(q => q.Or(o => o.WithId(at.BookId), o => o.WithId(at.BookId + 11))).Execute()
			: _authors.Query().WithId(at.AuthorId).JoinWithBook(q => q.Where(x => x.Year >= at.MinYear)).Execute())).ToArray();
		Parallel.For(0, 4000, i => Assert.That(Rows(frozen.Execute(cases[i % cases.Length])), Is.EqualTo(expected[i % cases.Length])));

		static string Rows(QueryResults<JoinResult<Author, QueryResults<Book>>> rows) => string.Join(";", rows.Select(ManyRow).Order());
	}

	// A constant prepared callback the build probe cannot turn into checks (an Or) plans itself through the pipeline.
	[Test]
	public void AConstantOr_Fuses() {
		var frozen = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.JoinWithBook(static q => q.Or(static b => b.WithId(3), static b => b.WithId(14)).Where(static x => x.Year >= 1993)).BuildFrozen();
		AssertFused(frozen);
		foreach (var at in Everywhere())
			AssertSame(_authors.Query().WithId(at.AuthorId).JoinWithBook(q => q.Or(b => b.WithId(3), b => b.WithId(14)).Where(x => x.Year >= 1993)).Execute(),
				frozen.Execute(at), ManyRow);
		Assert.That(FusedArgFramePool<At>.Mark(), Is.Zero);
	}

	// ── Edges of the pipeline-bound form (review of the composite fusion) ─────────────────────────────

	// Both branches narrowed to nothing: no right passes.
	[Test]
	public void AnOrOfEmptyBranches_Fuses() {
		var empty = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.JoinWithBook(static q => q.Or(static b => b.WithId(static a => a.BookId + 1000), static b => b.WithId(static a => a.BookId + 2000))).BuildFrozen();
		AssertFused(empty);
		foreach (var at in Everywhere())
			AssertSame(_authors.Query().WithId(at.AuthorId).JoinWithBook(q => q.Or(b => b.WithId(at.BookId + 1000), b => b.WithId(at.BookId + 2000))).Execute(),
				empty.Execute(at), ManyRow);
	}

	// A projected list In rents its keys when it binds: the frame's owner returns them when the execution ends.
	[Test]
	public void AProjectedListIn_Fuses_AndReturnsWhatItRents() {
		var index = _books.AuthorIdIndex;
		var values = new ReadOnlyMemory<string>(["2", "5", "7"]);
		var frozen = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.JoinWithBook(q => q.UseIndex(index, values, int.Parse).Where(static (x, in a) => x.Year >= a.MinYear)).BuildFrozen();
		AssertFused(frozen);
		foreach (var at in Everywhere()) {
			var eager = _authors.Query().WithId(at.AuthorId).JoinWithBook(q => q.UseIndex(index, values.Span, int.Parse).Where(x => x.Year >= at.MinYear)).Execute();
			using var ledger = new PoolLedger();
			var rows = frozen.Execute(at);
			ledger.AssertBalanced();
			AssertSame(eager, rows, ManyRow);
			Assert.That(FusedArgFramePool<At>.Mark(), Is.Zero);
		}
	}

	// A JoinOne keeps its paired read for a constant Or, and its results.
	[Test]
	public void AJoinOneWithAConstantOr_StaysCorrect() {
		var frozen = _authors.Prepare<At>().JoinWithAuthorProfile(static q => q.Or(static b => b.WithId(1), static b => b.WithId(3))).BuildFrozen();
		foreach (var at in Everywhere().Take(3))
			AssertSame(_authors.Query().JoinWithAuthorProfile(q => q.Or(b => b.WithId(1), b => b.WithId(3))).Execute(), frozen.Execute(at), OneRow);
		Assert.That(FusedArgFramePool<At>.Mark(), Is.Zero);
	}

	// A selector that throws mid-bind, after a step rented: what bound goes back to its pool; the next execution is
	// unaffected.
	[Test]
	public void ASelectorThrowingMidBind_ReturnsWhatBound() {
		var index = _books.AuthorIdIndex;
		var values = new ReadOnlyMemory<string>(["1", "2"]);
		var frozen = _authors.Prepare<At>().WithId(static a => a.AuthorId)
			.JoinWithBook(q => q.UseIndex(index, values, int.Parse)
				.If(static a => a.BookId < 0 ? throw new InvalidOperationException("boom") : a.OddOnly,
					static b => b.Where(static (x, in a) => x.Year >= a.MinYear))).BuildFrozen();
		AssertFused(frozen);
		using (var ledger = new PoolLedger()) {
			Assert.That(() => frozen.Execute(new At(1, 1990, -1, true)), Throws.InvalidOperationException);
			ledger.AssertBalanced();
		}

		Assert.That(FusedArgFramePool<At>.Mark(), Is.Zero);
		AssertSame(_authors.Query().WithId(1).JoinWithBook(q => q.UseIndex(index, values.Span, int.Parse).Where(x => x.Year >= 1993)).Execute(),
			frozen.Execute(new At(1, 1993, 3, true)), ManyRow);
	}

	/// <summary>
	///   Every array rented from a shared <see cref="System.Buffers.ArrayPool{T}" /> on this thread while it lives,
	///   by the runtime's own pool events (dispatched on the renting thread): what is still out is a leak.
	/// </summary>
	private sealed class PoolLedger : System.Diagnostics.Tracing.EventListener {
		private readonly int _thread = Environment.CurrentManagedThreadId;
		private readonly HashSet<int> _out = [];
		private bool _recording = true;

		protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source) {
			if (source.Name == "System.Buffers.ArrayPoolEventSource")
				EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Verbose);
		}

		protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e) {
			if (!_recording || Environment.CurrentManagedThreadId != _thread || e.Payload is not { Count: > 0 })
				return;
			if (e.EventName == "BufferRented")
				_out.Add((int)e.Payload[0]!);
			else if (e.EventName == "BufferReturned")
				_out.Remove((int)e.Payload[0]!);
		}

		internal void AssertBalanced() {
			_recording = false;
			Assert.That(_out, Is.Empty, "arrays rented and never returned");
		}
	}
}
