namespace Prague.DerivedIndexes.Caches;

using Prague.Core;

/// <summary>
///   Holds four dual-form foreign keys, each declared on the document it points at. The attributes generate the
///   joins either way; an index is built only for a key some join or filter uses.
/// </summary>
[DataCache(DeriveIndexes = true)]
public partial class Gig {
	[DataCacheKey]
	public long Id { get; set; }

	/// <summary>Joined from the anchor: the library's <c>performers.JoinWithGig()</c>.</summary>
	public long PerformerId { get; set; }

	/// <summary>Joined from the holder: <c>gigs.JoinWithHall()</c> in the executable.</summary>
	public long HallId { get; set; }

	/// <summary>Only filtered: <c>gigs.WithAgentId(id)</c> in the executable.</summary>
	public long AgentId { get; set; }

	/// <summary>Nothing joins or filters through it, so it gets no index.</summary>
	public long SponsorId { get; set; }
}

[DataCache(DeriveIndexes = true)]
public partial class Performer {
	[DataCacheKey]
	[DataCacheForeignKey<Gig>(DataCacheJoinType.OneToMany, nameof(Gig.PerformerId))]
	public long Id { get; set; }

	public string Name { get; set; } = "";
}

[DataCache(DeriveIndexes = true)]
public partial class Hall {
	[DataCacheKey]
	[DataCacheForeignKey<Gig>(DataCacheJoinType.OneToMany, nameof(Gig.HallId))]
	public long Id { get; set; }

	public string Name { get; set; } = "";
}

[DataCache(DeriveIndexes = true)]
public partial class Agent {
	[DataCacheKey]
	[DataCacheForeignKey<Gig>(DataCacheJoinType.OneToMany, nameof(Gig.AgentId))]
	public long Id { get; set; }
}

[DataCache(DeriveIndexes = true)]
public partial class Sponsor {
	[DataCacheKey]
	[DataCacheForeignKey<Gig>(DataCacheJoinType.OneToMany, nameof(Gig.SponsorId))]
	public long Id { get; set; }
}
