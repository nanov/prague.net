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

	/// <summary>Seats left. Only ever compared to constants: it gets window indexes, never a range index.</summary>
	public int Remaining { get; set; }

	/// <summary>A collection member: <c>WithTags(tag)</c> matches the shows holding that tag.</summary>
	public List<string> Tags { get; set; } = new();

	/// <summary>Narrowed only after a range in the same prepared chain, whose type then names a range narrower too.</summary>
	public int Doors { get; set; }

	/// <summary>Narrowed only after a key set in the same prepared chain.</summary>
	public int Floor { get; set; }

	/// <summary>A collection no query narrows.</summary>
	public List<string> Sponsors { get; set; } = new();
}
