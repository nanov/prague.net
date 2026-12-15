namespace Prague.Generated.Tests.Query;

using System.Collections.Frozen;
using System.Collections.Immutable;
using Prague.Core;
using Prague.Generated.Tests.Fixtures.Entities;
using Prague.Generated.Tests.Fixtures.Enums;
using NUnit.Framework;
using static Prague.Generated.Tests.Prepared.PreparedParity;

// The generated With…(IReadOnlyCollection<T>) overloads against the array call over the same values, for every
// With family the generator emits (Many, Unique, an enum key, the key property), in the places a With call can
// stand (top level, a later lane, an Or branch, a join's filter), eager and prepared. The overload only
// forwards to the hand-written UseIndex, so a divergence here is a codegen bug.
[TestFixture]
public class CollectionOverloadGeneratedTests {
	private ProductListingCache _cache = null!;

	[SetUp]
	public void SetUp() => _cache = LoadListings();

	private static readonly long[] Departments = [1, 3, 5];
	private static readonly long[] Ids = [2, 4, 8, 16, 9999];
	private static readonly SalesChannel[] Channels = [SalesChannel.Web, SalesChannel.Store];
	private static readonly string[] CompositeIds = ["P7_2", "P10_2", "missing"];

	[Test]
	public void Many_LikeArray() {
		AssertSame(_cache.Query().WithDepartmentId(Departments).Execute(), _cache.Query().WithDepartmentId(new HashSet<long>(Departments)).Execute());
		AssertSame(_cache.Query().WithDepartmentId(Departments).Execute(), _cache.Query().WithDepartmentId(Departments.ToImmutableArray()).Execute());
		AssertSame(_cache.Query().WithDepartmentId(Departments).Execute(), _cache.Query().WithDepartmentId(Departments.ToDictionary(static d => d).Keys).Execute());
		AssertSame(_cache.Query().WithChannelId(Channels).Execute(), _cache.Query().WithChannelId(new HashSet<SalesChannel>(Channels)).Execute());
	}

	[Test]
	public void Many_FrozenSet_SameRows() {
		// A frozen set enumerates in its own order, so the rows match as a set.
		using var viaArray = _cache.Query().WithDepartmentId(Departments).Execute();
		using var viaSet = _cache.Query().WithDepartmentId(Departments.ToFrozenSet()).Execute();

		Assert.That(viaSet.Select(static p => p.CompositeId), Is.EquivalentTo(viaArray.Select(static p => p.CompositeId)));
	}

	[Test]
	public void Unique_And_KeyProperty_LikeArray() {
		AssertSame(_cache.Query().WithId(Ids).Execute(), _cache.Query().WithId(new HashSet<long>(Ids)).Execute());
		AssertSame(_cache.Query().WithCompositeId(CompositeIds).Execute(), _cache.Query().WithCompositeId(new HashSet<string>(CompositeIds)).Execute());
	}

	[Test]
	public void LaterLane_And_OrBranch_LikeArray() {
		var departments = new HashSet<long>(Departments);
		var ids = new HashSet<long>(Ids);

		AssertSame(
			_cache.Query().WithChannelId(SalesChannel.Web).WithDepartmentId(Departments).Execute(),
			_cache.Query().WithChannelId(SalesChannel.Web).WithDepartmentId(departments).Execute());
		AssertSame(
			_cache.Query().WithChannelId(SalesChannel.Web).Or(b => b.WithDepartmentId(Departments), b => b.WithId(Ids)).Execute(),
			_cache.Query().WithChannelId(SalesChannel.Web).Or(b => b.WithDepartmentId(departments), b => b.WithId(ids)).Execute());
	}

	// The generated With methods keep one rule for every multi-value overload: nothing to match on adds no
	// narrowing. The collection overload follows it, null included.
	[Test]
	public void NullOrEmptyCollection_AddsNoNarrowing_AsAnEmptyArray() {
		IReadOnlyCollection<long>? none = null;
		var webOnly = _cache.Query().WithChannelId(SalesChannel.Web).Count();

		Assert.Multiple(() => {
			Assert.That(_cache.Query().WithDepartmentId(new HashSet<long>()).Count(), Is.EqualTo(_cache.Query().WithDepartmentId(Array.Empty<long>()).Count()), "many, empty");
			Assert.That(_cache.Query().WithDepartmentId(none).Count(), Is.EqualTo(ListingCount), "many, null");
			Assert.That(_cache.Query().WithId(new HashSet<long>()).Count(), Is.EqualTo(_cache.Query().WithId(Array.Empty<long>()).Count()), "unique, empty");
			Assert.That(_cache.Query().WithChannelId(SalesChannel.Web).WithId(new HashSet<long>()).Count(), Is.EqualTo(webOnly), "unique, later lane");
		});
	}

	// ── Prepared: bound at build time, so the collection is copied ───────────────

	[Test]
	public void Prepared_LikeEager() {
		var departments = new HashSet<long>(Departments);
		var ids = new List<long>(Ids);
		var compositeIds = new HashSet<string>(CompositeIds);

		AssertSame(_cache.Query().WithDepartmentId(departments).Execute(), _cache.Prepare().WithDepartmentId(departments).Build().Execute());
		AssertSame(_cache.Query().WithId(ids).Execute(), _cache.Prepare().WithId(ids).Build().Execute());
		AssertSame(_cache.Query().WithCompositeId(compositeIds).Execute(), _cache.Prepare().WithCompositeId(compositeIds).Build().Execute());
		AssertSame(
			_cache.Query().WithChannelId(SalesChannel.Web).Or(b => b.WithDepartmentId(departments), b => b.WithId(ids)).Execute(),
			_cache.Prepare().WithChannelId(SalesChannel.Web).Or(b => b.WithDepartmentId(departments), b => b.WithId(ids)).Build().Execute());
	}

	[Test]
	public void Prepared_CopiesTheCollectionAtBuild() {
		var departments = new HashSet<long> { 3 };
		var prepared = _cache.Prepare().WithDepartmentId(departments).Build();
		var before = prepared.Count();

		departments.Add(1);
		departments.Add(5);

		Assert.Multiple(() => {
			Assert.That(prepared.Count(), Is.EqualTo(before));
			Assert.That(before, Is.EqualTo(_cache.Query().WithDepartmentId(3).Count()));
		});
	}

	// ── A join's filter: the same overload over the paired core ─────────────────

	[Test]
	public void JoinFilter_LikeArray() {
		var registry = new DataCacheRegistryBuilder()
			.Register<PairedOrJoinBookCache>()
			.Register<PairedOrJoinAuthorCache>()
			.Build();
		var books = registry.GetCache<PairedOrJoinBookCache>();
		var authors = registry.GetCache<PairedOrJoinAuthorCache>();
		(string Country, string Genre)[] seed = [("US", "Mystery"), ("US", "Romance"), ("GB", "Mystery"), ("FR", "Romance"), ("DE", "Mystery")];
		for (var i = 0; i < seed.Length; i++) {
			authors.AddOrUpdate(new PairedOrJoinAuthor { Id = 100 + i, Name = "A" + i, Country = seed[i].Country, Genre = seed[i].Genre });
			books.AddOrUpdate(new PairedOrJoinBook { Id = i + 1, AuthorId = 100 + i, Title = "B" + i });
		}

		string[] countries = ["US", "DE"];
		string[] genres = ["Romance"];
		var countrySet = new HashSet<string>(countries);
		var genreSet = new HashSet<string>(genres);

		var viaArray = books.Query().JoinOne(books.AuthorIdIndex, authors, q => q.WithCountry(countries)).Execute();
		var viaSet = books.Query().JoinOne(books.AuthorIdIndex, authors, q => q.WithCountry(countrySet)).Execute();
		var orViaArray = books.Query().JoinOne(books.AuthorIdIndex, authors, q => q.Or(b => b.WithCountry(countries), b => b.WithGenre(genres))).Execute();
		var orViaSet = books.Query().JoinOne(books.AuthorIdIndex, authors, q => q.Or(b => b.WithCountry(countrySet), b => b.WithGenre(genreSet))).Execute();

		Assert.Multiple(() => {
			Assert.That(viaSet.Select(static r => (r.Left.Id, r.Right?.Id)), Is.EquivalentTo(viaArray.Select(static r => (r.Left.Id, r.Right?.Id))));
			Assert.That(viaSet.Count(static r => r.Right is not null), Is.EqualTo(3), "US, US, DE");
			Assert.That(orViaSet.Select(static r => (r.Left.Id, r.Right?.Id)), Is.EquivalentTo(orViaArray.Select(static r => (r.Left.Id, r.Right?.Id))));
			Assert.That(orViaSet.Count(static r => r.Right is not null), Is.EqualTo(4), "all but GB/Mystery");
		});
	}
}
