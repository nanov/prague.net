namespace Prague.CacheSources.Tests.Model;

using Prague.Core;

public enum OrderStatus : byte { Open, Paid, Shipped }

[PragueCacheSource(Topic = "shop.users")]
public partial class User {
	[PragueCacheKey, PragueField(1)] public long Id { get; init; }
	[PragueField(2)] public string Name { get; init; } = "";
	[PragueCacheUnique, PragueField(3)] public string Email { get; init; } = "";
	[PragueField(4)] public string? City { get; init; }
}

/// <summary>One row per user: both sides of the join get one row.</summary>
[PragueCacheSource]
public partial class Profile {
	[PragueCacheKey, PragueField(1)] public long Id { get; init; }
	[PragueCacheForeignKey<User>, PragueCacheUnique, PragueField(2)] public long UserId { get; init; }
	[PragueField(3)] public string Bio { get; init; } = "";
}

/// <summary>Its key is the user's key.</summary>
[PragueCacheSource]
public partial class Settings {
	[PragueCacheKey, PragueCacheForeignKey<User>, PragueField(1)] public long UserId { get; init; }
	[PragueField(2)] public bool Dark { get; init; }
}

/// <summary>Two links to one table, nested rows, lists, a member that is one of several classes, headers and a timestamp.</summary>
[PragueCacheSource(Topic = "shop.orders")]
public partial class Order {
	private readonly string _note = "";

	[PragueCacheKey, PragueField(1)] public long Id { get; init; }
	[PragueCacheForeignKey<User>, PragueField(2)] public long BuyerId { get; init; }
	[PragueCacheForeignKey<User>, PragueField(3)] public long SellerId { get; init; }
	[PragueField(4)] public decimal Total { get; init; }
	[PragueField(5)] public OrderStatus Status { get; init; }
	[PragueField(6)] public PragueList<Line> Lines { get; init; }
	[PragueField(7)] public Address? ShipTo { get; init; }
	[PragueField(8)] public Payment? Payment { get; init; }
	[PragueField(9)] public PragueArray<byte> Signature { get; init; }
	[PragueField(10)] public PragueList<string> Tags { get; init; }
	[PragueField(11)] public string Note { get => _note; init => _note = value ?? ""; }
	[PragueField(12)] public int? Priority { get; init; }
	[PragueCacheIgnoreEquality, PragueField(13)] public long Version { get; init; }
	[PragueCacheHeader("trace-id")] public Guid TraceId { get; init; }
	[PragueCacheHeader] public string? Source { get; init; }
	[PragueCacheFromTimestamp] public DateTime WrittenAt { get; init; }
	public bool IsLarge => Total >= 1000;
}

public partial class Line {
	[PragueField(1)] public string Sku { get; init; } = "";
	[PragueField(2)] public int Quantity { get; init; }
	[PragueField(3)] public PragueList<PragueList<int>> Slots { get; init; }
}

public partial record Address {
	[PragueField(1)] public string City { get; init; } = "";
	[PragueField(2)] public string Street { get; init; } = "";
}

[PragueUnion<Card>(0), PragueUnion<Transfer>(1)]
public abstract partial class Payment {
	[PragueField(1)] public decimal Amount { get; init; }
}

public partial class Card : Payment {
	[PragueField(2)] public string Last4 { get; init; } = "";
}

public partial class Transfer : Payment {
	[PragueField(2)] public string Iban { get; init; } = "";
	[PragueField(3)] public Address? Bank { get; init; }
}

/// <summary>Links to its own table.</summary>
[PragueCacheSource]
public partial class Category {
	[PragueCacheKey, PragueField(1)] public int Id { get; init; }
	[PragueCacheForeignKey<Category>, PragueField(2)] public int ParentId { get; init; }
	[PragueField(3)] public string Name { get; init; } = "";
}

/// <summary>A key of two members, a list of foreign keys, and a service that only reads it, so it can be sealed.</summary>
[PragueCacheSource(CacheName = "SeatStore", Producible = false)]
public sealed partial class Seat {
	[PragueCacheKey] public (int Hall, int Number) Key => (Hall, Number);
	[PragueField(1)] public required int Hall { get; init; }
	[PragueField(2)] public required int Number { get; init; }
	[PragueCacheForeignKey<User>, PragueField(3)] public PragueList<long> WatcherIds { get; init; }
	[PragueCacheIndex, PragueField(4)] public ushort Row { get; init; }
	[PragueCacheIndex(Range = true), PragueField(5)] public DateTime? SoldAt { get; init; }
}
