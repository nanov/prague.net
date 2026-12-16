namespace Prague.DI.Tests;

using Prague.Core;

[DataCache]
public partial class DiCustomer {
	[DataCacheKey]
	public required int CustomerId { get; init; }

	public required string Name { get; init; }
}

[DataCache]
public partial class DiOrder {
	[DataCacheKey]
	public required string OrderId { get; init; }

	[DataCacheForeignKey<DiCustomer>(DataCacheJoinType.ManyToOne)]
	public required int CustomerId { get; init; }
}
