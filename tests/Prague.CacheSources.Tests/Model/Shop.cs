namespace Prague.CacheSources.Tests.Model;

using MessagePack;
using Prague.Core;

public enum OrderStatus : byte { Open, Paid, Shipped }

[PragueCacheSource(Topic = "shop.users")]
[MessagePackObject]
public partial class User {
	[PragueCacheKey, Key(0)] public long Id { get; init; }
	[Key(1)] public string Name { get; init; } = "";
	[PragueCacheUnique, Key(2)] public string Email { get; init; } = "";
	[Key(3)] public string? City { get; init; }
}

/// <summary>One row per user: both sides of the join get one row.</summary>
[PragueCacheSource]
[MessagePackObject]
public partial class Profile {
	[PragueCacheKey, Key(0)] public long Id { get; init; }
	[PragueCacheForeignKey<User>, PragueCacheUnique, Key(1)] public long UserId { get; init; }
	[Key(2)] public string Bio { get; init; } = "";
}

/// <summary>Its key is the user's key.</summary>
[PragueCacheSource]
[MessagePackObject]
public partial class Settings {
	[PragueCacheKey, PragueCacheForeignKey<User>, Key(0)] public long UserId { get; init; }
	[Key(1)] public bool Dark { get; init; }
}

/// <summary>Two links to one table, nested rows, lists, a member that is one of several classes, headers and a timestamp.</summary>
[PragueCacheSource(Topic = "shop.orders")]
[MessagePackObject]
public partial class Order {
	private readonly string _note = "";

	[PragueCacheKey, Key(0)] public long Id { get; init; }
	[PragueCacheForeignKey<User>, Key(1)] public long BuyerId { get; init; }
	[PragueCacheForeignKey<User>, Key(2)] public long SellerId { get; init; }
	[Key(3)] public decimal Total { get; init; }
	[Key(4)] public OrderStatus Status { get; init; }
	[Key(5)] public PragueList<Line> Lines { get; init; }
	[Key(6)] public Address? ShipTo { get; init; }
	[Key(7)] public Payment? Payment { get; init; }
	[Key(8)] public PragueArray<byte> Signature { get; init; }
	[Key(9)] public PragueList<string> Tags { get; init; }
	[Key(10)] public string Note { get => _note; init => _note = value ?? ""; }
	[Key(11)] public int? Priority { get; init; }
	[PragueCacheIgnoreEquality, Key(12)] public long Version { get; init; }
	[PragueCacheHeader("trace-id"), IgnoreMember] public Guid TraceId { get; init; }
	[PragueCacheHeader, IgnoreMember] public string? Source { get; init; }
	[PragueCacheFromTimestamp, IgnoreMember] public DateTime WrittenAt { get; init; }
	[IgnoreMember] public bool IsLarge => Total >= 1000;
}

[MessagePackObject]
public partial class Line {
	[Key(0)] public string Sku { get; init; } = "";
	[Key(1)] public int Quantity { get; init; }
	[Key(2)] public PragueList<PragueList<int>> Slots { get; init; }
}

[MessagePackObject]
public partial record Address {
	[Key(0)] public string City { get; init; } = "";
	[Key(1)] public string Street { get; init; } = "";
}

[MessagePackObject, UnionTag(typeof(Card), 0), UnionTag(typeof(Transfer), 1)]
public abstract partial class Payment {
	[Key(0)] public decimal Amount { get; init; }
}

[MessagePackObject]
public partial class Card : Payment {
	[Key(1)] public string Last4 { get; init; } = "";
}

[MessagePackObject]
public partial class Transfer : Payment {
	[Key(1)] public string Iban { get; init; } = "";
	[Key(2)] public Address? Bank { get; init; }
}

/// <summary>Links to its own table.</summary>
[PragueCacheSource]
[MessagePackObject]
public partial class Category {
	[PragueCacheKey, Key(0)] public int Id { get; init; }
	[PragueCacheForeignKey<Category>, Key(1)] public int ParentId { get; init; }
	[Key(2)] public string Name { get; init; } = "";
}

/// <summary>A key of two members, a list of foreign keys, and a service that only reads it, so it can be sealed.</summary>
[PragueCacheSource(CacheName = "SeatStore", Producible = false)]
[MessagePackObject]
public sealed partial class Seat {
	[PragueCacheKey, IgnoreMember] public (int Hall, int Number) Key => (Hall, Number);
	[Key(0)] public required int Hall { get; init; }
	[Key(1)] public required int Number { get; init; }
	[PragueCacheForeignKey<User>, Key(2)] public PragueList<long> WatcherIds { get; init; }
	[PragueCacheIndex, Key(3)] public ushort Row { get; init; }
	[PragueCacheIndex(Range = true), Key(4)] public DateTime? SoldAt { get; init; }
}
