namespace Prague.DerivedIndexes.Tests;

using System.Reflection;
using Caches;
using NUnit.Framework;
using Prague.Core;
using Queries;

[TestFixture]
public class DerivedIndexesTests {
	private static ShowCache Fill() {
		var shows = new ShowCache();
		shows.AddOrUpdate(new Show { Id = 1, Code = "A-1", Status = ShowStatus.OnSale, Starts = 100, Venue = "Hall", Seats = 10 });
		shows.AddOrUpdate(new Show { Id = 2, Code = "A-2", Status = ShowStatus.OnSale, Starts = 200, Venue = "Hall", Seats = 20 });
		shows.AddOrUpdate(new Show { Id = 3, Code = "B-1", Status = ShowStatus.SoldOut, Starts = 150, Venue = "Club", Seats = 30 });
		shows.AddOrUpdate(new Show { Id = 4, Code = "B-2", Status = ShowStatus.OnSale, Starts = 900, Venue = "Club", Seats = 40 });
		return shows;
	}

	[Test]
	public void QueryInAReferencedLibrary_GetsItsIndexesFromTheExecutable() {
		var shows = Fill();

		using var rows = BoxOfficeQueries.OnSale(shows).ExecutePooled(new BoxOfficeQueries.Window(100, 500));

		Assert.That(rows.Select(r => r.Id).Order(), Is.EqualTo(new long[] { 1, 2 }));
		Assert.That(shows.Cache.HasDerivedIndex("Status", DerivedIndexUse.Equality), Is.True);
		Assert.That(shows.Cache.HasDerivedIndex("Starts", DerivedIndexUse.Range), Is.True);
	}

	[Test]
	public void QueryInTheExecutable_OnAUniqueMember_GetsAUniqueIndex() {
		var shows = Fill();

		using var rows = shows.Prepare().WithCode("B-1").BuildFrozen().ExecutePooled(default);

		Assert.That(rows.Select(r => r.Id), Is.EqualTo(new long[] { 3 }));
		Assert.That(shows.CodeDerivedIndex, Is.InstanceOf<CacheUniqueIndex<long, Show, string>>());
	}

	[Test]
	public void MemberNoQueryUses_GetsNoIndex() {
		var shows = Fill();

		Assert.That(shows.Cache.HasDerivedIndex("Venue", DerivedIndexUse.Equality), Is.False);
		Assert.That(shows.Cache.HasDerivedIndex("Status", DerivedIndexUse.Range), Is.False);
	}

	[Test]
	public void ChainTheGeneratorCannotSee_ThrowsWhenBuilt_NamingCacheAndMember() {
		var shows = Fill();
		var builder = shows.Prepare(); // split across a local: the chain no longer starts at Prepare()

		var error = Assert.Throws<InvalidOperationException>(() => builder.WithVenue("Hall").BuildFrozen());

		Assert.That(error!.Message, Does.Contain("ShowCache").And.Contain("Venue"));
	}

	[Test]
	public void QueryLibrary_RecordsItsUses() {
		var uses = typeof(BoxOfficeQueries).Assembly.GetCustomAttributes<PragueIndexUseAttribute>()
			.Select(u => $"{u.Cache.Name}.{u.Member}:{u.Use}")
			.Order()
			.ToArray();

		Assert.That(uses, Is.EqualTo(new[] { "ShowCache.Starts:Range", "ShowCache.Status:Equality" }));
	}
}
