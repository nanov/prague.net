namespace Prague.DerivedIndexes.Queries;

using Caches;
using Prague.Core;

public static class BoxOfficeQueries {
	public readonly record struct Window(long From, long To);

	/// <summary>Shows on sale starting in the window: an equality use of Status and a range use of Starts.</summary>
	public static FrozenQuery<Window, Show> OnSale(ShowCache shows)
		=> shows.Prepare<Window>()
			.WithStatus(ShowStatus.OnSale)
			.WithStarts(static (rb, a) => rb.Gte(a.From).Lt(a.To))
			.BuildFrozen();

	/// <summary>An equality after a range: the call is classified by its own narrower, not by the chain's.</summary>
	public static FrozenQuery<Window, Show> StartingWithDoors(ShowCache shows, int doors)
		=> shows.Prepare<Window>().WithStarts(static (rb, a) => rb.Gte(a.From).Lt(a.To)).WithDoors(doors).BuildFrozen();

	/// <summary>An equality after a key set.</summary>
	public static FrozenQuery<NoArgs, Show> RunningOnFloor(ShowCache shows, int floor)
		=> shows.Prepare().WithoutCancelledAt().WithFloor(floor).BuildFrozen();

	/// <summary>Range over a nullable member: shows that never got cancelled are not in the index.</summary>
	public static FrozenQuery<Window, Show> CancelledIn(ShowCache shows)
		=> shows.Prepare<Window>().WithCancelledAt(static (rb, a) => rb.Gte(a.From).Lt(a.To)).BuildFrozen();

	/// <summary>A nullable member that is null.</summary>
	public static FrozenQuery<NoArgs, Show> Running(ShowCache shows)
		=> shows.Prepare().WithoutCancelledAt().BuildFrozen();

	/// <summary>Equality on a nullable reference member.</summary>
	public static FrozenQuery<NoArgs, Show> PromotedBy(ShowCache shows, string promoter)
		=> shows.Prepare().WithPromoter(promoter).BuildFrozen();

	/// <summary>A reverse join: on-sale shows with their bookings, through Booking.ShowId's derived index.</summary>
	public static FrozenQuery<NoArgs, JoinResult<Show, QueryResults<Booking>>> OnSaleWithBookings(ShowCache shows)
		=> shows.Prepare().WithStatus(ShowStatus.OnSale).JoinWithBookingByShowId().BuildFrozen();

	/// <summary>A dual-form reverse join: from the anchor, through Gig.PerformerId's derived index.</summary>
	public static FrozenQuery<NoArgs, JoinResult<Performer, QueryResults<Gig>>> PerformersWithGigs(PerformerCache performers)
		=> performers.Prepare().JoinWithGig().BuildFrozen();

	// Slot names over a model compiled elsewhere: that these compile is the test.

	/// <summary>Reverse joins, many and count, and a slot after them.</summary>
	public static (long Show, int Seats, int Count)[] SeatsByShow(ShowCache shows) {
		using var rows = shows.Query().JoinWithBookingByShowId().CountJoinWithBookingByShowId().ExecutePooled();
		return rows.Map(r => (r.Show.Id, r.Bookings.Sum(b => b.Seats), (int)r.BookingCount)).ToArray();
	}

	/// <summary>A reverse join whose rows join on inside its callback: the nested rows are named too.</summary>
	public static string[] PaidByBooking(ShowCache shows) {
		using var rows = shows.Query().WithKey(1).JoinWithBookingByShowId(b => b.JoinWithPayment()).ExecutePooled();
		return rows[0].Bookings.Select(b => $"{b.Booking.Id}:{b.Payments.Sum(p => p.Amount)}").Order().ToArray();
	}

	/// <summary>The dual form from both ends: the anchor's many, the holder's one.</summary>
	public static (int Gigs, string? Performer) GigsBothWays(PerformerCache performers, GigCache gigs, long performer) {
		using var forward = performers.Query().WithKey(performer).JoinWithGig().ExecutePooled();
		using var back = gigs.Query().JoinWithPerformer().ExecutePooled();
		return (forward[0].Gigs.Count, back.First(r => r.Gig.PerformerId == performer).Performer?.Name);
	}

	private const int Few = 10;

	/// <summary>Constant bounds: the executable builds an index holding only the shows inside them.</summary>
	public static FrozenQuery<NoArgs, Show> SellingOut(ShowCache shows)
		=> shows.Prepare().WithRemaining(static rb => rb.Gt(0).Lte(Few)).BuildFrozen();

	/// <summary>Not equal to a constant: a key set of the shows anywhere else.</summary>
	public static FrozenQuery<NoArgs, Show> AwayFromTheClub(ShowCache shows)
		=> shows.Prepare().WithoutVenue("Club").BuildFrozen();

	/// <summary>An element of a collection member.</summary>
	public static FrozenQuery<NoArgs, Show> TaggedWith(ShowCache shows, string tag)
		=> shows.Prepare().WithTags(tag).BuildFrozen();

	/// <summary>The eager surface: a derived WithX on Query().</summary>
	public static long[] OfGenre(ShowCache shows, string genre) {
		using var rows = shows.Query().WithGenre(genre).ExecutePooled();
		return rows.Select(s => s.Id).ToArray();
	}

	/// <summary>Split across a local, with the venue inside an Or branch: each WithX is found on its own.</summary>
	public static FrozenQuery<NoArgs, Show> SoldOutOrAt(ShowCache shows, string venue) {
		var builder = shows.Prepare();
		return builder
			.Or(b => b.WithStatus(ShowStatus.SoldOut),
				b => b.WithVenue(venue))
			.BuildFrozen();
	}
}
