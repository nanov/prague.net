# `[PragueCacheSource]`: rows that cannot be changed

```csharp
[PragueCacheSource(Topic = "shop.orders")]
public partial class Order {
	[PragueCacheKey] public long Id { get; init; }
	[PragueCacheForeignKey<User>] public long BuyerId { get; init; }
	[PragueCacheUnique] public string Number { get; init; } = "";
	public PragueList<Line> Lines { get; init; }
	[PragueCacheIgnoreEquality] public long Version { get; init; }
}
public partial class Line { public int Quantity { get; init; } }   // no attribute on held classes
```

## Rules

- `partial`, C# 14, `init` or get-only properties, at every depth.
- `PragueList<T>` for `List<T>`, `PragueArray<T>` for `T[]`. Same bytes on the wire. No dictionaries, sets, `object` or interfaces.
- One non-nullable key. Composite: `[PragueCacheKey] public (int A, int B) Key => (A, B);`
- Not sealed, no `required`, unless `Producible = false` (a topic this service only reads: no public writes, no `ToUpdate()`).
- Do not declare a relation type: `[PragueCacheUnique]` on the foreign key makes the join one-to-one, otherwise the other side gets a list.
- Do not add `[PragueCacheIndex]` by default. `WithX` calls register the indexes they need. Add it for queries built where the generator cannot see them.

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
