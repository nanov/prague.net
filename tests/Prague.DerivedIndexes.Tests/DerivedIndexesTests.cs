namespace Prague.DerivedIndexes.Tests;

using System.Reflection;
using Caches;
using Model;
using NUnit.Framework;
using Prague.Core;
using Queries;

[TestFixture]
public class DerivedIndexesTests {
	private static ShowCache Shows() {
		var shows = new ShowCache();
		shows.AddOrUpdate(new Show { Id = 1, Code = "A-1", Status = ShowStatus.OnSale, Starts = 100, Venue = "Hall", Seats = 10 });
		shows.AddOrUpdate(new Show { Id = 2, Code = "A-2", Status = ShowStatus.OnSale, Starts = 200, Venue = "Hall", Seats = 20 });
		shows.AddOrUpdate(new Show { Id = 3, Code = "B-1", Status = ShowStatus.SoldOut, Starts = 150, Venue = "Club", Seats = 30 });
		shows.AddOrUpdate(new Show { Id = 4, Code = "B-2", Status = ShowStatus.OnSale, Starts = 900, Venue = "Club", Seats = 40 });
		return shows;
	}

	private static TicketCache Tickets() {
		var tickets = new TicketCache();
		tickets.AddOrUpdate(new Ticket { Id = 1, Row = 3, Section = "A", SoldAt = 5, Holder = "x" });
		tickets.AddOrUpdate(new Ticket { Id = 2, Row = 3, Section = "B", SoldAt = 15, Holder = "y" });
		tickets.AddOrUpdate(new Ticket { Id = 3, Row = 7, Section = "C", SoldAt = 25, Holder = "z" });
		return tickets;
	}

	private static long[] Ids<T>(QueryResults<T> rows, Func<T, long> id) => rows.Select(id).Order().ToArray();

	// ---- a cache from a referenced library: each WithX binds, the extension class names the cache ----

	[Test]
	public void LibraryChain_GetsItsIndexesFromTheExecutable() {
		var shows = Shows();

		using var rows = BoxOfficeQueries.OnSale(shows).ExecutePooled(new BoxOfficeQueries.Window(100, 500));

		Assert.That(Ids(rows, r => r.Id), Is.EqualTo(new long[] { 1, 2 }));
		Assert.That(shows.Cache.HasDerivedIndex("Status", DerivedIndexUse.Equality), Is.True);
		Assert.That(shows.Cache.HasDerivedIndex("Starts", DerivedIndexUse.Range), Is.True);
	}

	[Test]
	public void LibraryChain_SplitAcrossALocal_WithAnOrBranch_IsIndexed() {
		var shows = Shows();

		using var rows = BoxOfficeQueries.SoldOutOrAt(shows, "Hall").ExecutePooled(default);

		Assert.That(Ids(rows, r => r.Id), Is.EqualTo(new long[] { 1, 2, 3 }));
		Assert.That(shows.Cache.HasDerivedIndex("Venue", DerivedIndexUse.Equality), Is.True);
	}

	[Test]
	public void ExecutableChain_OnAUniqueMember_GetsAUniqueIndex() {
		var shows = Shows();

		using var rows = shows.Prepare().WithCode("B-1").BuildFrozen().ExecutePooled(default);

		Assert.That(Ids(rows, r => r.Id), Is.EqualTo(new long[] { 3 }));
		Assert.That(shows.CodeDerivedIndex, Is.InstanceOf<CacheUniqueIndex<long, Show, string>>());
	}

	[Test]
	public void LibraryQuery_RecordsItsUses() {
		var uses = typeof(BoxOfficeQueries).Assembly.GetCustomAttributes<PragueIndexUseAttribute>()
			.Select(u => $"{u.Cache.Name}.{u.Member}:{u.Use}")
			.Order()
			.ToArray();

		Assert.That(uses, Is.EqualTo(new[] { "ShowCache.Starts:Range", "ShowCache.Status:Equality", "ShowCache.Venue:Equality" }));
	}

	// ---- a cache generated in this project: no WithX binds, each receiver is traced to a type name ----

	[Test]
	public void SameProject_ChainSplitAcrossALocal_IsIndexed() {
		var tickets = Tickets();
		var builder = tickets.Prepare();

		using var rows = builder.WithRow(3).BuildFrozen().ExecutePooled(default);

		Assert.That(Ids(rows, r => r.Id), Is.EqualTo(new long[] { 1, 2 }));
	}

	[Test]
	public void SameProject_OrBranches_AreIndexed() {
		var tickets = Tickets();

		using var rows = tickets.Prepare()
			.Or(b => b.WithSection("A"), b => b.WithSection("C"))
			.BuildFrozen()
			.ExecutePooled(default);

		Assert.That(Ids(rows, r => r.Id), Is.EqualTo(new long[] { 1, 3 }));
	}

	[Test]
	public void SameProject_HelperMethod_RangeUse_IsIndexed() {
		var tickets = Tickets();

		using var rows = SoldSince(tickets, 10).ExecutePooled(default);

		Assert.That(Ids(rows, r => r.Id), Is.EqualTo(new long[] { 2, 3 }));
		Assert.That(tickets.Cache.HasDerivedIndex("SoldAt", DerivedIndexUse.Range), Is.True);
		Assert.That(tickets.Cache.HasDerivedIndex("SoldAt", DerivedIndexUse.Equality), Is.False);
	}

	private static FrozenQuery<NoArgs, Ticket> SoldSince(TicketCache tickets, long since)
		=> tickets.Prepare().WithSoldAt(rb => rb.Gte(since)).BuildFrozen();

	// ---- members no query uses ----

	[Test]
	public void MemberNoQueryUses_GetsNoIndex_AndThrowsWhenReached() {
		var shows = Shows();
		var tickets = Tickets();

		Assert.That(shows.Cache.HasDerivedIndex("Seats", DerivedIndexUse.Equality), Is.False);
		Assert.That(tickets.Cache.HasDerivedIndex("Holder", DerivedIndexUse.Equality), Is.False);
		var error = Assert.Throws<InvalidOperationException>(() => _ = shows.SeatsDerivedIndex);
		Assert.That(error!.Message, Does.Contain("ShowCache").And.Contain("Seats"));
	}
}
