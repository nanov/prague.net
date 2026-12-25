namespace Prague.CacheSources.Tests.Model;

using MessagePack;
using Prague.Core;

/// <summary>A cache whose rows are of the classes derived from its own; one of them has a cache as well.</summary>
[PragueCacheSource]
[MessagePackObject, UnionTag(typeof(Cash), 0), UnionTag(typeof(Wire), 1)]
public abstract partial class Receipt {
	[PragueCacheKey, Key(0)] public int Id { get; init; }
}

[MessagePackObject]
public partial class Cash : Receipt {
	[Key(1)] public string Till { get; init; } = "";
}

[PragueCacheSource]
[MessagePackObject]
public partial class Wire : Receipt {
	[Key(1)] public PragueList<string> Notes { get; init; }
}

[PragueCacheSource]
[MessagePackObject]
public partial record Label {
	[PragueCacheKey, Key(0)] public int Id { get; init; }
	[Key(1)] public PragueList<string> Tags { get; init; }
}
