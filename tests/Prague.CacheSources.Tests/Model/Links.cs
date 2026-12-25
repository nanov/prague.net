namespace Prague.CacheSources.Tests.Model;

using MessagePack;
using Prague.Core;

/// <summary>Two rows that link to each other, and members named the way a schema can keep them.</summary>
[PragueCacheSource]
[MessagePackObject]
public partial class Team {
	[PragueCacheKey, Key(0)] public int Id { get; init; }
	[PragueCacheForeignKey<Player>, Key(1)] public int CaptainId { get; init; }
	[Key(2)] public int rank { get; init; }
	[Key(3)] public string? outlet { get; init; }
}

[PragueCacheSource]
[MessagePackObject]
public partial class Player {
	[PragueCacheKey, Key(0)] public int Id { get; init; }
	[PragueCacheForeignKey<Team>, Key(1)] public int TeamId { get; init; }
}
