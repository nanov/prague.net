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

	/// <summary>Split across a local, with the venue inside an Or branch: each WithX is found on its own.</summary>
	public static FrozenQuery<NoArgs, Show> SoldOutOrAt(ShowCache shows, string venue) {
		var builder = shows.Prepare();
		return builder
			.Or(b => b.WithStatus(ShowStatus.SoldOut),
				b => b.WithVenue(venue))
			.BuildFrozen();
	}
}
