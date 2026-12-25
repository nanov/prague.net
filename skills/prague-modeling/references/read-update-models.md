# `[PragueCacheSource]`: rows that cannot be changed

```csharp
[PragueCacheSource(Topic = "shop.orders")]
public partial class Order {
	[PragueCacheKey, PragueField(1)] public long Id { get; init; }
	[PragueCacheForeignKey<User>, PragueField(2)] public long BuyerId { get; init; }
	[PragueCacheUnique, PragueField(3)] public string Number { get; init; } = "";
	[PragueField(4)] public PragueList<Line> Lines { get; init; }
	[PragueCacheIgnoreEquality, PragueField(5)] public long Version { get; init; }
	[PragueCacheHeader("trace-id")] public string? TraceId { get; init; }
}
public partial class Line { [PragueField(1)] public int Quantity { get; init; } }   // held classes: no [PragueCacheSource]
```

## Rules

- `partial`, C# 14, `init` or get-only properties, at every depth.
- On the topic (CACHE066, only with `Prague.Kafka`): every member that holds a value, in held classes and structs too, has `[PragueField(n)]` (in the message, from 1), `[PragueCacheHeader("name")]` (header only; add `[PragueField(n)]` for both), `[PragueCacheFromTimestamp]`, or `[PragueIgnore]` (not on the topic). Headers and the timestamp work only on the cache's own row class; members of held and derived classes need a number. Computed members need nothing. Never change or reuse a number; a new member takes the next.
- No MessagePack attributes: Prague generates that code. When converting, add one: `[Key(0)]` becomes `[PragueField(1)]`, same bytes.
- A held class with derived classes: `[PragueUnion<Card>(0), PragueUnion<Transfer>(1)]` on the base, one for each class that is not abstract, the base included. `[UnionTag(typeof(Card), 0)]` keeps its number.
- Moving a `[DataCache]` class whose topic holds property names (no `[Key(n)]` on it): the new class cannot read those records. Do not add numbers and keep the topic; rows have to be written to a new topic. Ask before doing this.
- `PragueList<T>` for `List<T>`, `PragueArray<T>` for `T[]`. Same bytes on the wire. No dictionaries, sets, `object` or interfaces.
- One non-nullable key. Composite: `[PragueCacheKey] public (int A, int B) Key => (A, B);`
- Not sealed, no `required`, unless `Producible = false` (a topic this service only reads: no public writes, no `ToUpdate()`).
- Do not declare a relation type: `[PragueCacheUnique]` on the foreign key makes the join one-to-one, otherwise the other side gets a list.
- Do not add `[PragueCacheIndex]` by default. `WithX` calls register the indexes they need. Add it for queries built where the generator cannot see them, and to filter by a `double`, `float`, `sbyte`, `ushort`, `TimeSpan` or `DateOnly` member, which has no `WithX` without it.

## Edit

```csharp
cache.TryGet(id, out var row);
var update = row!.ToUpdate();      // OrderUpdate : Order
update.Lines[0].Quantity = 2;
cache.AddOrUpdate(update);         // stored as is: never touch update again
```

To set a value from the stored row: `cache.AddOrUpdate(update, static (next, current) => next.Version = (current?.Version ?? 0) + 1)`. The callback must not use the cache or change the key.

There is no `Clone()` and no `ExecuteClone()`; rows from a query are safe to hold.

## Joined rows

`orders.Query().JoinWithUser()` gives `row.Order`, `row.User`. With two foreign keys to `User`: `JoinWithUserByBuyerId()` gives `row.Buyer`, and `users.Query().JoinWithOrderByBuyerId()` gives `row.OrdersByBuyer`. A key to its own table is named by the link: `row.Parent`.

## Tests

Fill a `Producible = false` cache through its interface: `((IDataCache<long, Rate>)cache).AddOrUpdate(row)`.

## Use `[DataCache]` instead for

The global last-update index (`UpdatedAfter`), nullable or selector foreign keys, value indexes, `[DataCacheSort]`, string interning, dictionaries and sets, `[DataCache<T>]`, `[DataCacheFrom<T>]`.
