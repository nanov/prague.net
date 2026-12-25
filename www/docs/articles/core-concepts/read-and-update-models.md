---
title: Read and Update Models
description: "[PragueCacheSource] caches: rows that cannot be changed at any depth, ToUpdate() to edit a copy and write it, indexes and joins the queries ask for themselves."
---

# Read and update models

A `[PragueCacheSource]` class describes one row of a cache. Its rows cannot be changed, at any depth: a query hands you the stored object itself, and the compiler refuses to write to it. To change a row, you ask it for an update, edit that and write it.

`[DataCache]` is the older attribute. It keeps working and reports [CACHE070](../reference/diagnostics.md#cache070--datacache-is-replaced-by-praguecachesource); [Move from DataCache](../getting-started/move-from-datacache.md) lists what changes.

Every block here compiles and runs in [`ReadAndUpdateModels.cs`](https://github.com/nanov/prague.net/blob/main/samples/Prague.Samples/Concepts/ReadAndUpdateModels.cs).

## Declare the rows

[!code-csharp[](../../../../samples/Prague.Samples/Concepts/ReadAndUpdateModels.cs#models-declare)]

The rules, each checked at build time:

- The class is `partial` and its properties are `init` or get-only.
- Collections are `PragueList<T>` and `PragueArray<T>`. On the wire they are a `List<T>` and a `T[]`.
- Each class has `[MessagePackObject]` and each member a number, `[Key(0)]`, `[Key(1)]` and so on. The number is the member's place on the topic, so never change or reuse one; a new member takes the next. `[IgnoreMember]` leaves a member off the topic: a header, the timestamp, a computed property. A project without `Prague.Kafka` needs none of this.
- Classes a row holds follow the same rules but need no `[PragueCacheSource]`. A class with derived classes works too.
- A key of several members is one computed property that returns a tuple, with `[IgnoreMember]`.
- The project uses C# 14, the default for .NET 10.

The generator writes `PurchaseCache` and, for each class, its update class: `PurchaseUpdate`, `PurchaseLineUpdate`.

## Edit and write

[!code-csharp[](../../../../samples/Prague.Samples/Concepts/ReadAndUpdateModels.cs#models-update)]

`ToUpdate()` allocates one object. `PurchaseUpdate` derives from `Purchase`, so the cache stores the update itself and copies nothing on the write. A nested row or a list is copied only when your edit reads it; the rest is shared with the original.

Two members are replaced instead of edited in place: a list inside a list, and a member whose class has derived classes. For the second, take the update of the class it is and assign it: `update.Payment = card.ToUpdate()`.

> [!IMPORTANT]
> After a write the update is the stored row. A list you took from it before the write throws when used, but Prague does not check the other members. To edit again, call `ToUpdate()` on the row.

A callback can edit the row at the moment it is stored:

[!code-csharp[](../../../../samples/Prague.Samples/Concepts/ReadAndUpdateModels.cs#models-on-write)]

It runs under the store's lock, so it must not use the cache. Changing the key in it throws and stores nothing.

## Query

[!code-csharp[](../../../../samples/Prague.Samples/Concepts/ReadAndUpdateModels.cs#models-query)]

Filters need no index attribute. The generator reads your `WithX` calls and registers the indexes they need when the application starts. `[PragueCacheIndex]` makes one that always exists, for a cache queried from code the generator does not see.

A foreign key gives joins in both directions. If the field is a key or has `[PragueCacheUnique]`, the other side gets one row, otherwise a list. Joined rows are read by table name: `row.Purchase`, `row.Account`. When two foreign keys lead to the same table, the name comes from the key: `BuyerId` gives `row.Buyer`, and `row.PurchasesByBuyer` from the other side. The same goes for a key to its own table, and for two tables that link to each other.

## Caches a service only reads

[!code-csharp[](../../../../samples/Prague.Samples/Concepts/ReadAndUpdateModels.cs#models-read-only)]

With `Producible = false` the cache has no public write or produce methods and the rows have no `ToUpdate()`. Rows can then be sealed and have `required` members. Tests fill such a cache through its interface:

[!code-csharp[](../../../../samples/Prague.Samples/Concepts/ReadAndUpdateModels.cs#models-read-only-test)]

## Kafka

`AddPurchaseCache()` on the Kafka builder feeds the cache from its `Topic`, or from the topic you pass. `[PragueCacheHeader]` and `[PragueCacheFromTimestamp]` fill a member from the message. See [Kafka Integration](../advanced/kafka-integration.md).
