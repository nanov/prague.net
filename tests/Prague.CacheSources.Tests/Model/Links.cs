namespace Prague.CacheSources.Tests.Model;

using Prague.Core;

/// <summary>Two rows that link to each other, and members named the way a schema can keep them.</summary>
[PragueCacheSource]
public partial class Team {
	[PragueCacheKey] public int Id { get; init; }
	[PragueCacheForeignKey<Player>] public int CaptainId { get; init; }
	public int rank { get; init; }
	public string? outlet { get; init; }
}

[PragueCacheSource]
public partial class Player {
	[PragueCacheKey] public int Id { get; init; }
	[PragueCacheForeignKey<Team>] public int TeamId { get; init; }
}
