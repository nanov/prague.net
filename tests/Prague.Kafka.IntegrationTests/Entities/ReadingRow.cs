namespace Prague.Kafka.IntegrationTests.Entities;

using Prague.Core;

/// <summary>A row that cannot be changed: filled by the consumer from the body, a header and the timestamp.</summary>
[PragueCacheSource]
public partial class ReadingRow {
	[PragueCacheKey, PragueField(1)] public int Id { get; init; }
	[PragueField(2)] public string Name { get; init; } = "";
	[PragueField(3)] public PragueList<ReadingPoint> Points { get; init; }
	[PragueCacheHeader("origin")] public string? Origin { get; init; }
	[PragueCacheFromTimestamp] public DateTime WrittenAt { get; init; }
}

public partial class ReadingPoint {
	[PragueField(1)] public int Value { get; init; }
}
