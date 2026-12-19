namespace Prague.DerivedIndexes.Tests.Model;

using Caches;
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

	/// <summary>Null when no discount applies; 0 is a real discount of nothing.</summary>
	public int? Discount { get; set; }

	/// <summary>Narrowed only by an eager query in this project.</summary>
	public string Gate { get; set; } = "";

	/// <summary>Compared to a constant by an eager query, and to a runtime floor by a prepared one.</summary>
	public int Price { get; set; }

	/// <summary>A nullable collection in the same project: a null array holds no perk.</summary>
	public long[]? Perks { get; set; }

	/// <summary>A forward join from this project to a cache in the library: <c>JoinWithShow()</c>.</summary>
	[DataCacheForeignKey<Show>(DataCacheJoinType.ManyToOne)]
	public long ShowId { get; set; }
}
