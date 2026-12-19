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

	/// <summary>Narrowed only from a namespace that sees <c>TicketCache</c> through a global using.</summary>
	public string Seller { get; set; } = "";

	/// <summary>Null when no discount applies; 0 is a real discount of nothing.</summary>
	public int? Discount { get; set; }

	/// <summary>Narrowed only in this project: by an eager query and by a prepared (frozen) one.</summary>
	public string Gate { get; set; } = "";

	/// <summary>Compared to a constant by an eager query, and to a runtime floor by a prepared one.</summary>
	public int Price { get; set; }

	/// <summary>An explicit key set on a derived member: its <c>WithNote()</c> is the attribute's, not a second, ambiguous one.</summary>
	[DataCacheHasValueIndex]
	public string? Note { get; set; }

	/// <summary>A decimal has no constant an attribute can carry: no <c>WithoutRefund(value)</c> is emitted.</summary>
	public decimal Refund { get; set; }

	/// <summary>A nullable collection in the same project: a null array holds no perk.</summary>
	public long[]? Perks { get; set; }

	/// <summary>A forward join from this project to a cache in the library: <c>JoinWithShow()</c>.</summary>
	[DataCacheForeignKey<Show>(DataCacheJoinType.ManyToOne)]
	public long ShowId { get; set; }
}
