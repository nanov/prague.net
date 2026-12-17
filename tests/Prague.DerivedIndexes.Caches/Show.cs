namespace Prague.DerivedIndexes.Caches;

using Prague.Core;

public enum ShowStatus {
	Draft,
	OnSale,
	SoldOut
}

[DataCache(DeriveIndexes = true)]
public partial class Show {
	[DataCacheKey]
	public long Id { get; set; }

	[DataCacheUnique]
	public string Code { get; set; } = "";

	public ShowStatus Status { get; set; }

	public long Starts { get; set; }

	public string Venue { get; set; } = "";

	public int Seats { get; set; }
}
