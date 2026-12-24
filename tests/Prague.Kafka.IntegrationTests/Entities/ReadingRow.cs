namespace Prague.Kafka.IntegrationTests.Entities;

using MessagePack;
using Prague.Core;

/// <summary>A row that cannot be changed: filled by the consumer from the body, a header and the timestamp.</summary>
[PragueCacheSource]
[MessagePackObject]
public partial class ReadingRow {
	[PragueCacheKey, Key(0)] public int Id { get; init; }
	[Key(1)] public string Name { get; init; } = "";
	[Key(2)] public PragueList<ReadingPoint> Points { get; init; }
	[PragueCacheHeader("origin"), IgnoreMember] public string? Origin { get; init; }
	[PragueCacheFromTimestamp, IgnoreMember] public DateTime WrittenAt { get; init; }
}

[MessagePackObject]
public partial class ReadingPoint {
	[Key(0)] public int Value { get; init; }
}
