namespace Prague.CacheSources.Tests.Model;

using Prague.Core;

/// <summary>A cache whose rows are of the classes derived from its own; one of them has a cache as well.</summary>
[PragueCacheSource]
[PragueUnion<Cash>(0), PragueUnion<Wire>(1)]
public abstract partial class Receipt {
	[PragueCacheKey, PragueField(1)] public int Id { get; init; }
}

public partial class Cash : Receipt {
	[PragueField(2)] public string Till { get; init; } = "";
}

[PragueCacheSource]
public partial class Wire : Receipt {
	[PragueField(2)] public PragueList<string> Notes { get; init; }
}

[PragueCacheSource]
public partial record Label {
	[PragueCacheKey, PragueField(1)] public int Id { get; init; }
	[PragueField(2)] public PragueList<string> Tags { get; init; }
}
