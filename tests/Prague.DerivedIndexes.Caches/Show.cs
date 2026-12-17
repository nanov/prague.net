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

	/// <summary>Narrowed only by the library's eager query.</summary>
	public string Genre { get; set; } = "";

	/// <summary>No query narrows it.</summary>
	public int Rating { get; set; }

	/// <summary>Null while the show runs.</summary>
	public long? CancelledAt { get; set; }

	public string? Promoter { get; set; }
}
