namespace Prague.DerivedIndexes.Caches;

using Prague.Core;

/// <summary>Two foreign keys to <see cref="Show" />: one a query joins through, one nothing uses.</summary>
[DataCache(DeriveIndexes = true)]
public partial class Booking {
	[DataCacheKey]
	public long Id { get; set; }

	/// <summary>Reverse join on the show: <c>JoinWithBookingByShowId()</c>.</summary>
	[DataCacheForeignKey<Show>(DataCacheJoinType.OneToMany)]
	public long ShowId { get; set; }

	/// <summary>No query joins or filters through it, so it gets no index.</summary>
	[DataCacheForeignKey<Show>(DataCacheJoinType.ManyToOne)]
	public long ReplacesShowId { get; set; }

	public int Seats { get; set; }
}

/// <summary>Two joins away from <see cref="Show" />: <c>shows.JoinWithBookingByShowId(b =&gt; b.JoinWithPayment())</c>.</summary>
[DataCache(DeriveIndexes = true)]
public partial class Payment {
	[DataCacheKey]
	public long Id { get; set; }

	[DataCacheForeignKey<Booking>(DataCacheJoinType.ManyToOne)]
	public long BookingId { get; set; }

	public int Amount { get; set; }
}
