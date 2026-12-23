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
		shows.AddOrUpdate(new Show { Id = 1, Code = "A-1", Status = ShowStatus.OnSale, Starts = 100, Venue = "Hall", Seats = 10, Promoter = "Live" });
		shows.AddOrUpdate(new Show { Id = 2, Code = "A-2", Status = ShowStatus.OnSale, Starts = 200, Venue = "Hall", Seats = 20 });
		shows.AddOrUpdate(new Show { Id = 3, Code = "B-1", Status = ShowStatus.SoldOut, Starts = 150, Venue = "Club", Seats = 30, CancelledAt = 50 });
		shows.AddOrUpdate(new Show { Id = 4, Code = "B-2", Status = ShowStatus.OnSale, Starts = 900, Venue = "Club", Seats = 40, CancelledAt = 0, Promoter = "Live" });
		return shows;
	}

	private static TicketCache Tickets() {
		var tickets = new TicketCache();
		tickets.AddOrUpdate(new Ticket { Id = 1, Row = 3, Section = "A", SoldAt = 5, Holder = "x" });
		tickets.AddOrUpdate(new Ticket { Id = 2, Row = 3, Section = "B", SoldAt = 15, Holder = "y", Discount = 0 });
		tickets.AddOrUpdate(new Ticket { Id = 3, Row = 7, Section = "C", SoldAt = 25, Holder = "z", Discount = 5 });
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
	public void LibraryChain_EqualityAfterARangeOrAKeySet_IsAnEqualityUse() {
		var shows = new ShowCache();
		shows.AddOrUpdate(new Show { Id = 1, Code = "a", Starts = 100, Doors = 2, Floor = 1 });
		shows.AddOrUpdate(new Show { Id = 2, Code = "b", Starts = 200, Doors = 3, Floor = 1, CancelledAt = 5 });
		shows.AddOrUpdate(new Show { Id = 3, Code = "c", Starts = 900, Doors = 2, Floor = 2 });

		using var doors = BoxOfficeQueries.StartingWithDoors(shows, 2).ExecutePooled(new BoxOfficeQueries.Window(0, 500));
		using var floor = BoxOfficeQueries.RunningOnFloor(shows, 1).ExecutePooled(default);

		Assert.That(Ids(doors, s => s.Id), Is.EqualTo(new[] { 1L }));
		Assert.That(Ids(floor, s => s.Id), Is.EqualTo(new[] { 1L }));
	}

	[Test]
	public void LibraryQuery_RecordsItsUses() {
		var uses = typeof(BoxOfficeQueries).Assembly.GetCustomAttributes<PragueIndexUseAttribute>()
			.Select(u => $"{u.Cache.Name}.{u.Member}:{u.Use}")
			.Order()
			.ToArray();

		Assert.That(uses, Is.EqualTo(new[] {
			"BookingCache.ShowId:ForeignKey", "GigCache.PerformerId:ForeignKey", "PaymentCache.BookingId:ForeignKey", "ShowCache.CancelledAt:NoValue", "ShowCache.CancelledAt:Range", "ShowCache.Doors:Equality", "ShowCache.Floor:Equality", "ShowCache.Genre:Equality", "ShowCache.Promoter:Equality", "ShowCache.Remaining:Window",
			"ShowCache.Starts:Range", "ShowCache.Status:Equality", "ShowCache.Tags:Equality", "ShowCache.Venue:Equality", "ShowCache.Venue:NotEqual"
		}));
	}

	// ---- nullable members: null rows are in no equality or range index ----

	[Test]
	public void NullableRange_LeavesNullRowsOut_EvenWhenTheWindowHoldsTheDefault() {
		var shows = Shows();

		using var rows = BoxOfficeQueries.CancelledIn(shows).ExecutePooled(new BoxOfficeQueries.Window(-10, 100));

		Assert.That(Ids(rows, r => r.Id), Is.EqualTo(new long[] { 3, 4 }));
	}

	[Test]
	public void NullableMember_WithoutX_IsTheNullRows() {
		var shows = Shows();

		using var rows = BoxOfficeQueries.Running(shows).ExecutePooled(default);

		Assert.That(Ids(rows, r => r.Id), Is.EqualTo(new long[] { 1, 2 }));
	}

	[Test]
	public void NullableReferenceMember_Equality() {
		var shows = Shows();

		using var rows = BoxOfficeQueries.PromotedBy(shows, "Live").ExecutePooled(default);

		Assert.That(Ids(rows, r => r.Id), Is.EqualTo(new long[] { 1, 4 }));
	}

	[Test]
	public void NullableMember_Updates_MoveRowsInAndOutOfItsIndexes() {
		var shows = Shows();
		var cancelled = BoxOfficeQueries.CancelledIn(shows);
		var running = BoxOfficeQueries.Running(shows);
		var window = new BoxOfficeQueries.Window(0, 1000);

		shows.AddOrUpdate(new Show { Id = 1, Code = "A-1", Status = ShowStatus.OnSale, Starts = 100, Venue = "Hall", CancelledAt = 70 });
		shows.AddOrUpdate(new Show { Id = 3, Code = "B-1", Status = ShowStatus.SoldOut, Starts = 150, Venue = "Club" });
		shows.AddOrUpdate(new Show { Id = 4, Code = "B-2", Status = ShowStatus.OnSale, Starts = 900, Venue = "Club", CancelledAt = 80 });

		using (var rows = cancelled.ExecutePooled(window))
			Assert.That(Ids(rows, r => r.Id), Is.EqualTo(new long[] { 1, 4 }));
		using (var rows = running.ExecutePooled(default))
			Assert.That(Ids(rows, r => r.Id), Is.EqualTo(new long[] { 2, 3 }));

		shows.Cache.Remove(4, out _);
		using (var rows = cancelled.ExecutePooled(window))
			Assert.That(Ids(rows, r => r.Id), Is.EqualTo(new long[] { 1 }));
	}

	[Test]
	public void SameProject_NullableValueMember_NullNeverMatchesTheDefault() {
		var tickets = Tickets();

		// Row narrows first or second depending on the plan; either way the null-discount row must not read as 0.
		using var equal = tickets.Prepare().WithRow(3).WithDiscount(0).BuildFrozen().ExecutePooled(default);
		using var range = tickets.Prepare().WithRow(3).WithDiscount(rb => rb.Lte(0)).BuildFrozen().ExecutePooled(default);
		using var present = tickets.Prepare().WithDiscount().BuildFrozen().ExecutePooled(default);

		Assert.That(Ids(equal, r => r.Id), Is.EqualTo(new long[] { 2 }));
		Assert.That(Ids(range, r => r.Id), Is.EqualTo(new long[] { 2 }));
		Assert.That(Ids(present, r => r.Id), Is.EqualTo(new long[] { 2, 3 }));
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

		Assert.That(shows.Cache.HasDerivedIndex("Rating", DerivedIndexUse.Equality), Is.False);
		Assert.That(tickets.Cache.HasDerivedIndex("Holder", DerivedIndexUse.Equality), Is.False);
		var error = Assert.Throws<InvalidOperationException>(() => _ = shows.RatingDerivedIndex);
		Assert.That(error!.Message, Does.Contain("ShowCache").And.Contain("Rating"));
	}

	// ---- joins: a foreign key's index exists only when a join or a filter goes through it ----

	[Test]
	public void LibraryReverseJoin_GetsTheDeclaringCachesForeignKeyIndex() {
		var shows = Shows();
		var bookings = new BookingCache();
		bookings.AddOrUpdate(new Booking { Id = 10, ShowId = 1, ReplacesShowId = 3, Seats = 2 });
		bookings.AddOrUpdate(new Booking { Id = 11, ShowId = 1, ReplacesShowId = 3, Seats = 4 });
		bookings.AddOrUpdate(new Booking { Id = 12, ShowId = 2, ReplacesShowId = 3, Seats = 1 });
		shows.AddJoinedCaches(bookings);

		using var rows = BoxOfficeQueries.OnSaleWithBookings(shows).ExecutePooled(default);

		var seats = rows.ToDictionary(r => r.Left.Id, r => r.Right!.Sum(b => b.Seats));
		Assert.That(seats, Is.EqualTo(new Dictionary<long, int> { [1] = 6, [2] = 1, [4] = 0 }));
		Assert.That(bookings.Cache.HasDerivedIndex("ShowId", DerivedIndexUse.ForeignKey), Is.True);
	}

	/// <summary>Reverse joins of a query library over another project's caches are read by table name.</summary>
	[Test]
	public void ReverseJoinsOverACompiledModel_HaveNamedSlots() {
		var shows = Shows();
		var bookings = new BookingCache();
		bookings.AddOrUpdate(new Booking { Id = 10, ShowId = 1, ReplacesShowId = 3, Seats = 2 });
		bookings.AddOrUpdate(new Booking { Id = 11, ShowId = 1, ReplacesShowId = 3, Seats = 4 });
		shows.AddJoinedCaches(bookings);
		var payments = new PaymentCache();
		payments.AddOrUpdate(new Payment { Id = 1, BookingId = 10, Amount = 5 });
		payments.AddOrUpdate(new Payment { Id = 2, BookingId = 10, Amount = 7 });
		bookings.AddJoinedCaches(shows, payments);

		Assert.That(BoxOfficeQueries.SeatsByShow(shows), Is.EquivalentTo(new[] { (1L, 6, 2), (2L, 0, 0), (3L, 0, 0), (4L, 0, 0) }));
		Assert.That(BoxOfficeQueries.PaidByBooking(shows), Is.EqualTo(new[] { "10:12", "11:0" }));
	}

	[Test]
	public void DualFormJoinsOverACompiledModel_HaveNamedSlots() {
		var gigs = Gigs();
		var performers = new PerformerCache();
		performers.AddOrUpdate(new Performer { Id = 1, Name = "a" });
		performers.AddJoinedCaches(gigs);
		gigs.AddJoinedCaches(performers, new HallCache(), new AgentCache(), new SponsorCache());

		Assert.That(BoxOfficeQueries.GigsBothWays(performers, gigs, 1), Is.EqualTo((2, "a")));
	}

	[Test]
	public void ForeignKeyNothingUses_GetsNoIndex() {
		var bookings = new BookingCache();

		Assert.That(bookings.Cache.HasDerivedIndex("ReplacesShowId", DerivedIndexUse.ForeignKey), Is.False);
		var error = Assert.Throws<InvalidOperationException>(() => _ = bookings.ReplacesShowIdIndex);
		Assert.That(error!.Message, Does.Contain("BookingCache").And.Contain("ReplacesShowId"));
	}

	// ---- dual-form foreign keys: declared on the anchor, indexed on the holder, built only when used ----

	private static GigCache Gigs() {
		var gigs = new GigCache();
		gigs.AddOrUpdate(new Gig { Id = 1, PerformerId = 1, HallId = 10, AgentId = 7, SponsorId = 3 });
		gigs.AddOrUpdate(new Gig { Id = 2, PerformerId = 1, HallId = 20, AgentId = 8, SponsorId = 3 });
		gigs.AddOrUpdate(new Gig { Id = 3, PerformerId = 2, HallId = 10, AgentId = 7, SponsorId = 4 });
		return gigs;
	}

	[Test]
	public void DualForm_LibraryJoinFromTheAnchor_GetsTheHoldersIndex() {
		var gigs = Gigs();
		var performers = new PerformerCache();
		performers.AddOrUpdate(new Performer { Id = 1, Name = "a" });
		performers.AddOrUpdate(new Performer { Id = 2, Name = "b" });
		performers.AddOrUpdate(new Performer { Id = 3, Name = "c" });
		performers.AddJoinedCaches(gigs);

		using var rows = BoxOfficeQueries.PerformersWithGigs(performers).ExecutePooled(default);

		var counts = rows.ToDictionary(r => r.Left.Id, r => r.Right!.Count);
		Assert.That(counts, Is.EqualTo(new Dictionary<long, int> { [1] = 2, [2] = 1, [3] = 0 }));
		Assert.That(gigs.Cache.HasDerivedIndex("PerformerId", DerivedIndexUse.ForeignKey), Is.True);
	}

	[Test]
	public void DualForm_JoinFromTheHolder_AndAFilter_AreIndexed() {
		var gigs = Gigs();
		var halls = new HallCache();
		halls.AddOrUpdate(new Hall { Id = 10, Name = "Main" });
		halls.AddOrUpdate(new Hall { Id = 20, Name = "Side" });
		gigs.AddJoinedCaches(new PerformerCache(), halls, new AgentCache(), new SponsorCache());

		using var joined = gigs.Query().JoinWithHall().ExecutePooled();
		using var forAgent = gigs.Query().WithAgentId(7).ExecutePooled();

		Assert.That(joined.Select(r => (r.Left.Id, r.Right!.Name)).Order(), Is.EqualTo(new[] { (1L, "Main"), (2L, "Side"), (3L, "Main") }));
		Assert.That(Ids(forAgent, g => g.Id), Is.EqualTo(new long[] { 1, 3 }));
		Assert.That(gigs.Cache.HasDerivedIndex("HallId", DerivedIndexUse.ForeignKey), Is.True);
		Assert.That(gigs.Cache.HasDerivedIndex("AgentId", DerivedIndexUse.ForeignKey), Is.True);
	}

	[Test]
	public void DualForm_NothingUses_GetsNoIndex_ButItsJoinsExist() {
		var gigs = new GigCache();

		Assert.That(gigs.Cache.HasDerivedIndex("SponsorId", DerivedIndexUse.ForeignKey), Is.False);
		var error = Assert.Throws<InvalidOperationException>(() => _ = gigs.SponsorIdIndex);
		Assert.That(error!.Message, Does.Contain("GigCache").And.Contain("SponsorId"));
		// The attribute still generates the joins both ways; using one is what would build the index.
		var extensions = typeof(GigCache).Assembly.GetTypes().SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static)).Select(m => m.Name).ToHashSet();
		Assert.That(extensions, Does.Contain("JoinWithSponsor").And.Contain("JoinWithGig"));
	}

	[Test]
	public void DualForm_SameProjectJoinFromTheAnchor_IsIndexed() {
		var shifts = new ShiftCache();
		shifts.AddOrUpdate(new Shift { Id = 1, CrewId = 5 });
		shifts.AddOrUpdate(new Shift { Id = 2, CrewId = 5 });
		var crews = new CrewCache();
		crews.AddOrUpdate(new Crew { Id = 5, Name = "night" });
		crews.AddJoinedCaches(shifts);

		using var rows = crews.Prepare().JoinWithShift().BuildFrozen().ExecutePooled(default);

		Assert.That(rows.Single().Right!.Select(s => s.Id).Order(), Is.EqualTo(new long[] { 1, 2 }));
		Assert.That(shifts.Cache.HasDerivedIndex("CrewId", DerivedIndexUse.ForeignKey), Is.True);
	}

	[Test]
	public void SameProject_ForwardJoin_AndForeignKeyFilter_AreIndexed() {
		var shows = Shows();
		var tickets = new TicketCache();
		tickets.AddOrUpdate(new Ticket { Id = 1, Row = 3, ShowId = 1 });
		tickets.AddOrUpdate(new Ticket { Id = 2, Row = 3, ShowId = 3 });
		tickets.AddOrUpdate(new Ticket { Id = 3, Row = 7, ShowId = 3 });
		tickets.AddJoinedCaches(shows);

		using var joined = tickets.Prepare().WithRow(3).JoinWithShow().BuildFrozen().ExecutePooled(default);
		using var forShow = tickets.Prepare().WithShowId(3).BuildFrozen().ExecutePooled(default);

		Assert.That(joined.Select(r => (r.Left.Id, r.Right!.Code)).Order(), Is.EqualTo(new[] { (1L, "A-1"), (2L, "B-1") }));
		Assert.That(Ids(forShow, r => r.Id), Is.EqualTo(new long[] { 2, 3 }));
		Assert.That(tickets.Cache.HasDerivedIndex("ShowId", DerivedIndexUse.ForeignKey), Is.True);
	}

	[Test]
	public void JoinFilter_NarrowsTheJoinedCacheThroughItsDerivedIndex() {
		var shows = Shows();
		var tickets = new TicketCache();
		tickets.AddOrUpdate(new Ticket { Id = 1, Row = 3, ShowId = 1 });
		tickets.AddOrUpdate(new Ticket { Id = 2, Row = 3, ShowId = 3 });
		tickets.AddJoinedCaches(shows);

		// Seats is narrowed nowhere else: its index exists only if this filter, on the joined cache, was found.
		using var joined = tickets.Prepare().WithRow(3).InnerJoinWithShow(q => q.WithSeats(30)).BuildFrozen().ExecutePooled(default);

		Assert.That(joined.Select(r => r.Left.Id), Is.EqualTo(new[] { 2L }));
		Assert.That(shows.Cache.HasDerivedIndex("Seats", DerivedIndexUse.Equality), Is.True);
	}

	// ---- the eager surface ----

	[Test]
	public void EagerQuery_FromTheLibrary_AndInTheSameProject_AreIndexed() {
		var shows = Shows();
		shows.AddOrUpdate(new Show { Id = 9, Code = "C-1", Venue = "Hall", Genre = "Jazz" });
		var tickets = new TicketCache();
		tickets.AddOrUpdate(new Ticket { Id = 1, Gate = "North" });
		tickets.AddOrUpdate(new Ticket { Id = 2, Gate = "South" });

		var jazz = BoxOfficeQueries.OfGenre(shows, "Jazz");
		using var north = tickets.Query().WithGate("North").ExecutePooled();

		Assert.That(jazz, Is.EqualTo(new[] { 9L }));
		Assert.That(north.Select(t => t.Id), Is.EqualTo(new[] { 1L }));
	}

	// ---- statistics ----

	[Test]
	public void DerivedIndexes_AreInTheCacheStatistics_UnderTheirExplicitNames() {
		var indexes = Shows().Statistics.Indexes;
		var bookings = new BookingCache().Statistics.Indexes;

		Assert.Multiple(() => {
			Assert.That(indexes["StatusIndex"].Type, Is.EqualTo(DataCacheIndexType.Many));
			Assert.That(indexes["CodeIndex"].Type, Is.EqualTo(DataCacheIndexType.Unique));
			Assert.That(indexes["StartsRangeIndex"].Type, Is.EqualTo(DataCacheIndexType.Range));
			Assert.That(indexes["CancelledAtRangeIndex"].Type, Is.EqualTo(DataCacheIndexType.Range));
			Assert.That(indexes.ContainsKey("RatingIndex"), Is.False);
			Assert.That(bookings.ContainsKey("ShowIdIndex"), Is.True);
			Assert.That(bookings.ContainsKey("ReplacesShowIdIndex"), Is.False);
		});
	}

	// ---- collection members ----

	[Test]
	public void CollectionMember_FromTheLibrary_MatchesTheRowsHoldingTheElement() {
		var shows = Shows();
		shows.AddOrUpdate(new Show { Id = 5, Code = "C-5", Tags = ["jazz", "late"] });
		shows.AddOrUpdate(new Show { Id = 6, Code = "C-6", Tags = ["late"] });

		using var late = BoxOfficeQueries.TaggedWith(shows, "late").ExecutePooled(default);
		Assert.That(Ids(late, s => s.Id), Is.EqualTo(new[] { 5L, 6L }));

		shows.AddOrUpdate(new Show { Id = 6, Code = "C-6", Tags = ["early"] });
		using var after = BoxOfficeQueries.TaggedWith(shows, "late").ExecutePooled(default);
		Assert.That(Ids(after, s => s.Id), Is.EqualTo(new[] { 5L }));
		Assert.That(shows.Statistics.Indexes["TagsIndex"].Type, Is.EqualTo(DataCacheIndexType.Many));
		Assert.That(shows.Cache.HasDerivedIndex("Sponsors", DerivedIndexUse.Equality), Is.False);
	}

	[Test]
	public void NullableCollectionMember_InTheSameProject_NullHoldsNothing() {
		var tickets = new TicketCache();
		tickets.AddOrUpdate(new Ticket { Id = 1, Perks = [7, 8] });
		tickets.AddOrUpdate(new Ticket { Id = 2 });
		tickets.AddOrUpdate(new Ticket { Id = 3, Perks = [8] });

		using var perk = tickets.Prepare().WithPerks(8L).BuildFrozen().ExecutePooled(default);

		Assert.That(Ids(perk, t => t.Id), Is.EqualTo(new[] { 1L, 3L }));
	}

	// ---- constant bounds: window indexes ----

	[Test]
	public void ConstantBounds_FromTheLibrary_GetAWindowIndex_AndNoRangeIndex() {
		var shows = Shows();
		shows.AddOrUpdate(new Show { Id = 5, Code = "C-5", Remaining = 3 });
		shows.AddOrUpdate(new Show { Id = 6, Code = "C-6", Remaining = 10 });
		shows.AddOrUpdate(new Show { Id = 7, Code = "C-7", Remaining = 11 });

		var sellingOut = BoxOfficeQueries.SellingOut(shows);
		using (var rows = sellingOut.ExecutePooled(default))
			Assert.That(Ids(rows, s => s.Id), Is.EqualTo(new[] { 5L, 6L }));

		shows.AddOrUpdate(new Show { Id = 6, Code = "C-6", Remaining = 0 });
		shows.AddOrUpdate(new Show { Id = 7, Code = "C-7", Remaining = 4 });
		using (var rows = sellingOut.ExecutePooled(default))
			Assert.That(Ids(rows, s => s.Id), Is.EqualTo(new[] { 5L, 7L }));

		Assert.Multiple(() => {
			Assert.That(shows.Cache.HasDerivedIndex("Remaining", DerivedIndexUse.Range), Is.False);
			// The window is a key set, as [DataCacheValueIndex] builds, and like it stays out of the statistics.
			Assert.That(shows.RemainingDerivedRangeIndexFor(static rb => rb.Gt(0).Lte(10)).Window, Is.Not.Null);
			Assert.That(shows.Statistics.Indexes.Keys.Any(k => k.StartsWith("Remaining", StringComparison.Ordinal)), Is.False);
		});
	}

	[Test]
	public void ConstantBounds_InTheSameProject_UseTheWindow_OtherBoundsTheRangeIndex() {
		var tickets = new TicketCache();
		tickets.AddOrUpdate(new Ticket { Id = 1, Price = 50 });
		tickets.AddOrUpdate(new Ticket { Id = 2, Price = 100 });
		tickets.AddOrUpdate(new Ticket { Id = 3, Price = 150 });

		using var premium = tickets.Query().WithPrice(rb => rb.Gte(100)).ExecutePooled();
		using var fromFloor = PricedFrom(tickets, 120).ExecutePooled(default);

		Assert.Multiple(() => {
			Assert.That(Ids(premium, t => t.Id), Is.EqualTo(new[] { 2L, 3L }));
			Assert.That(Ids(fromFloor, t => t.Id), Is.EqualTo(new[] { 3L }));
			Assert.That(tickets.PriceDerivedRangeIndexFor(static rb => rb.Gte(100)).Window, Is.Not.Null);
			Assert.That(tickets.PriceDerivedRangeIndexFor(static rb => rb.Gte(120)).Window, Is.Null);
			Assert.That(tickets.Cache.HasDerivedIndex("Price", DerivedIndexUse.Range), Is.True);
		});
	}

	[Test]
	public void ConstantBounds_OnANullableMember_AndAString_LeaveTheNullRowsOut() {
		var tickets = new TicketCache();
		tickets.AddOrUpdate(new Ticket { Id = 1, Discount = 5, Gate = "A" });
		tickets.AddOrUpdate(new Ticket { Id = 2, Discount = null, Gate = "C" });
		tickets.AddOrUpdate(new Ticket { Id = 3, Discount = 0, Gate = "B" });
		tickets.AddOrUpdate(new Ticket { Id = 4, Discount = 9, Gate = "D" });

		using var discounted = tickets.Prepare().WithDiscount(static rb => rb.Gt(0).Lt(10)).BuildFrozen().ExecutePooled(default);
		using var eager = tickets.Query().WithDiscount(static rb => rb.Gt(0).Lt(10)).ExecutePooled();
		using var lateGates = tickets.Prepare().WithGate(static rb => rb.Gt("B")).BuildFrozen().ExecutePooled(default);

		Assert.Multiple(() => {
			Assert.That(Ids(discounted, t => t.Id), Is.EqualTo(new[] { 1L, 4L }));
			Assert.That(Ids(eager, t => t.Id), Is.EqualTo(new[] { 1L, 4L }));
			Assert.That(Ids(lateGates, t => t.Id), Is.EqualTo(new[] { 2L, 4L }));
			Assert.That(tickets.DiscountDerivedRangeIndexFor(static rb => rb.Gt(0).Lt(10)).Window, Is.Not.Null);
			Assert.That(tickets.GateDerivedRangeIndexFor(static rb => rb.Gt("B")).Window, Is.Not.Null);
		});
	}

	[Test]
	public void ConstantBounds_ACapturedFloor_IsReadPerExecution_NotFrozenToTheWindow() {
		var tickets = new TicketCache();
		tickets.AddOrUpdate(new Ticket { Id = 1, Price = 50 });
		tickets.AddOrUpdate(new Ticket { Id = 2, Price = 100 });
		tickets.AddOrUpdate(new Ticket { Id = 3, Price = 150 });

		// Built while the floor equals the Gte(100) window: the prepared query still takes the range index.
		var floor = 100;
		var query = tickets.Prepare().WithPrice(rb => rb.Gte(floor)).BuildFrozen();
		floor = 120;

		using var rows = query.ExecutePooled(default);
		Assert.That(Ids(rows, t => t.Id), Is.EqualTo(new[] { 3L }));
	}

	[Test]
	public void AnExplicitKeySet_OnADerivedMember_KeepsItsOwnWithX() {
		var tickets = new TicketCache();
		tickets.AddOrUpdate(new Ticket { Id = 1, Note = "aisle" });
		tickets.AddOrUpdate(new Ticket { Id = 2 });

		using var noted = tickets.Prepare().WithNote().BuildFrozen().ExecutePooled(default);
		using var eager = tickets.Query().WithNote().ExecutePooled();

		Assert.Multiple(() => {
			Assert.That(Ids(noted, t => t.Id), Is.EqualTo(new[] { 1L }));
			Assert.That(Ids(eager, t => t.Id), Is.EqualTo(new[] { 1L }));
			Assert.That(typeof(TicketCacheDerivedPreparedQueryExtensions).GetMethods().Any(m => m.Name == "WithoutRefund"
				&& m.GetParameters().Length == 2), Is.False);
		});
	}

	[Test]
	public void ACacheNamedThroughAGlobalUsing_IsTraced() {
		var tickets = new TicketCache();
		tickets.AddOrUpdate(new Ticket { Id = 1, Seller = "Ann" });
		tickets.AddOrUpdate(new Ticket { Id = 2, Seller = "Bo" });

		using var rows = GlobalUsingProbe.SellerQueries.SoldBy(tickets, "Bo").ExecutePooled(default);
		Assert.That(Ids(rows, t => t.Id), Is.EqualTo(new[] { 2L }));
	}

	private static FrozenQuery<NoArgs, Ticket> PricedFrom(TicketCache tickets, int floor)
		=> tickets.Prepare().WithPrice(rb => rb.Gte(floor)).BuildFrozen();

	// ---- lambdas in the same project, classified by shape alone ----

	private readonly record struct Post(int Station) {
		public int StationId() => Station;
	}

	private static RosterCache Rosters() {
		var rosters = new RosterCache();
		rosters.AddOrUpdate(new Roster { Id = 1, Station = 1, Hours = 4, Pay = 10, Shifts = 1, ShowId = 1 });
		rosters.AddOrUpdate(new Roster { Id = 2, Station = 2, Hours = 8, Pay = 20, Shifts = 2, ShowId = 2 });
		rosters.AddOrUpdate(new Roster { Id = 3, Station = 2, Hours = 9, Pay = 30, Shifts = 5, ShowId = 1 });
		return rosters;
	}

	[Test]
	public void AMethodCalledOnTheArguments_IsAnEqualityUse() {
		using var rows = Rosters().Prepare<Post>().WithStation(static a => a.StationId()).BuildFrozen().ExecutePooled(new Post(2));

		Assert.That(Ids(rows, r => r.Id), Is.EqualTo(new[] { 2L, 3L }));
	}

	[TestCase(true, new[] { 2L, 3L })]
	[TestCase(false, new[] { 3L })]
	public void ARangeBuilder_WithABlockBodyOrAConditional_IsARangeUse(bool low, long[] paid) {
		var rosters = Rosters();
		using var hours = rosters.Prepare().WithHours(rb => { return rb.Gte(8); }).BuildFrozen().ExecutePooled(default);
		using var pay = rosters.Prepare().WithPay(rb => low ? rb.Gte(20) : rb.Gte(30)).BuildFrozen().ExecutePooled(default);

		Assert.That(Ids(hours, r => r.Id), Is.EqualTo(new[] { 2L, 3L }));
		Assert.That(Ids(pay, r => r.Id), Is.EqualTo(paid));
	}

	[Test]
	public void ATwoParameterLambda_IsARangeUse_WhateverItsBody() {
		using var rows = Rosters().Prepare<(int From, int To)>()
			.WithShifts(static (rb, a) => { var from = rb.Gte(a.From); return from.Lt(a.To); })
			.BuildFrozen().ExecutePooled((1, 5));

		Assert.That(Ids(rows, r => r.Id), Is.EqualTo(new[] { 1L, 2L }));
	}

	/// <summary>As below, for a dual-form one-to-one selector foreign key on the holder's key.</summary>
	[Test]
	public void AKeyThatIsADualSelectorForeignKey_StillFilters() {
		var lockers = new LockerCache();
		lockers.AddOrUpdate(new Locker { Id = 5 });

		using var rows = lockers.Prepare().WithId(5L).BuildFrozen().ExecutePooled(default);

		Assert.That(Ids(rows, l => l.Id), Is.EqualTo(new[] { 5L }));
	}

	/// <summary>Compiling is most of the test: the executable must not register a derived index the cache has no factory for.</summary>
	[Test]
	public void AForeignKeyWithAnExplicitIndex_FiltersAndJoinsThroughIt() {
		var rosters = Rosters();
		rosters.AddJoinedCaches(Shows());

		using var filtered = rosters.Prepare().WithShowId(1L).BuildFrozen().ExecutePooled(default);
		using var joined = rosters.Prepare().WithShowId(2L).JoinWithShow().BuildFrozen().ExecutePooled(default);

		Assert.That(Ids(filtered, r => r.Id), Is.EqualTo(new[] { 1L, 3L }));
		Assert.That(joined.Select(r => r.Right!.Code), Is.EqualTo(new[] { "A-2" }));
		Assert.That(rosters.Cache.HasDerivedIndex("ShowId", DerivedIndexUse.ForeignKey), Is.False);
	}

	// ---- not equal to a constant ----

	[Test]
	public void WithoutAConstant_FromTheLibrary_IsEveryOtherRow() {
		var shows = Shows();
		var away = BoxOfficeQueries.AwayFromTheClub(shows);

		using (var rows = away.ExecutePooled(default))
			Assert.That(Ids(rows, s => s.Id), Is.EqualTo(new[] { 1L, 2L }));
		shows.AddOrUpdate(new Show { Id = 1, Code = "A-1", Venue = "Club" });
		using (var rows = away.ExecutePooled(default))
			Assert.That(Ids(rows, s => s.Id), Is.EqualTo(new[] { 2L }));
	}

	[Test]
	public void WithoutAConstant_OnANullableMember_InTheSameProject_KeepsTheNullRows() {
		var tickets = Tickets();

		using var notFive = tickets.Prepare().WithoutDiscount(5).BuildFrozen().ExecutePooled(default);
		using var eager = tickets.Query().WithoutSection("B").ExecutePooled();

		Assert.Multiple(() => {
			Assert.That(Ids(notFive, t => t.Id), Is.EqualTo(new[] { 1L, 2L }));
			Assert.That(Ids(eager, t => t.Id), Is.EqualTo(new[] { 1L, 3L }));
			Assert.That(() => WithoutDiscount(tickets, 6), Throws.InvalidOperationException.With.Message.Contains("WithoutDiscount(6)"));
		});
	}

	// Not a constant: CACHE057 says so at compile time, and nothing is built for it.
#pragma warning disable CACHE057
	private static void WithoutDiscount(TicketCache tickets, int discount) => tickets.Prepare().WithoutDiscount(discount);
#pragma warning restore CACHE057
}
