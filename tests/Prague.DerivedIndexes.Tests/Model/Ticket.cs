namespace Prague.DerivedIndexes.Tests.Model;

using Prague.Core;

/// <summary>A derived cache generated in the executable itself: its WithX calls do not bind while the generator runs.</summary>
[DataCache(DeriveIndexes = true)]
public partial class Ticket {
	[DataCacheKey]
	public long Id { get; set; }

	public int Row { get; set; }

	public string Section { get; set; } = "";

	public long SoldAt { get; set; }

	public string Holder { get; set; } = "";
}
