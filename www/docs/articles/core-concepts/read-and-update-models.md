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
- With `Prague.Kafka`, each member says where it is [on the topic](#on-the-topic).
- Classes a row holds follow the same rules but need no `[PragueCacheSource]`. A class with derived classes works too.
- A key of several members is one computed property that returns a tuple.
- The project uses C# 14, the default for .NET 10.

The generator writes `PurchaseCache` and, for each class, its update class: `PurchaseUpdate`, `PurchaseLineUpdate`.

## On the topic

Every member that holds a value says how it travels. Forget one and the build fails with [CACHE066](../reference/diagnostics.md#cache066--what-a-praguecachesource-writes-to-a-topic). A project without `Prague.Kafka` needs none of this.

| The member is | Write |
|---|---|
| in the message | `[PragueField(2)]` |
| in a Kafka header | `[PragueCacheHeader("x-tier")]` |
| in both | `[PragueCacheHeader("x-region"), PragueField(3)]` |
| the message's timestamp | `[PragueCacheFromTimestamp]` |
| not on the topic | `[PragueIgnore]` |
| computed | nothing |

Numbers start at 1, as in a `.prague` schema. Never change or reuse one, because the topic holds the old records; a new member takes the next. A member in both places is read from the header, and from the message if the header is missing. Headers and the timestamp fill only the cache's own row class: a member of a class or struct it holds, or of a derived class, needs a number.

Before you remove a member whose value cannot be null, such as an `int`, update the consumers. A consumer that still has the member can skip the messages written without it.

Prague generates the code that reads and writes the messages, so the classes need no MessagePack attributes. A member that an older message lacks keeps the value its declaration gives it, such as `= ""`.

If a member's class has derived classes, number those on the base class. The message holds the number of the class that was written:

```csharp
[PragueUnion<Card>(0), PragueUnion<Transfer>(1)]
public abstract partial class Payment {
    [PragueField(1)] public decimal Amount { get; init; }
}

public partial class Card : Payment {
    [PragueField(2)] public string Last4 { get; init; } = "";
}
```

The bytes are those of a `[MessagePackObject]` class whose `[Key]` is the number less one, so services that use such a class can read and write the same topic.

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

Filters need no index attribute for strings, enums, `bool`, `char`, `Guid`, `DateTime`, `DateTimeOffset`, `decimal`, and the integer types except `sbyte` and `ushort`, or for lists of these. Members of other types, such as `double`, are filtered after you add `[PragueCacheIndex]`. The generator reads your `WithX` calls and registers the indexes they need when the application starts. `[PragueCacheIndex]` makes one that always exists, for a cache queried from code the generator does not see.

A foreign key gives joins in both directions. If the field is a key or has `[PragueCacheUnique]`, the other side gets one row, otherwise a list. Joined rows are read by table name: `row.Purchase`, `row.Account`. When two foreign keys lead to the same table, the name comes from the key: `BuyerId` gives `row.Buyer`, and `row.PurchasesByBuyer` from the other side. The same goes for a key to its own table, and for two tables that link to each other.

## Caches a service only reads

[!code-csharp[](../../../../samples/Prague.Samples/Concepts/ReadAndUpdateModels.cs#models-read-only)]

With `Producible = false` the cache has no public write or produce methods and the rows have no `ToUpdate()`. Rows can then be sealed and have `required` members. Tests fill such a cache through its interface:

[!code-csharp[](../../../../samples/Prague.Samples/Concepts/ReadAndUpdateModels.cs#models-read-only-test)]

## Kafka

`AddPurchaseCache()` on the Kafka builder feeds the cache from its `Topic`, or from the topic you pass. `[PragueCacheHeader]` and `[PragueCacheFromTimestamp]` fill a member from the message. See [Kafka Integration](../advanced/kafka-integration.md).
