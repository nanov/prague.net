namespace Prague.CacheSources.Tests.Model;

using Prague.Core;

/// <summary>Two rows that link to each other, and members named the way a schema can keep them.</summary>
[PragueCacheSource]
public partial class Team {
	[PragueCacheKey, PragueField(1)] public int Id { get; init; }
	[PragueCacheForeignKey<Player>, PragueField(2)] public int CaptainId { get; init; }
	[PragueField(3)] public int rank { get; init; }
	[PragueField(4)] public string? outlet { get; init; }
}

[PragueCacheSource]
public partial class Player {
	[PragueCacheKey, PragueField(1)] public int Id { get; init; }
	[PragueCacheForeignKey<Team>, PragueField(2)] public int TeamId { get; init; }
}
