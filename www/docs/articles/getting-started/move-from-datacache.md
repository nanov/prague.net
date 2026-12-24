---
title: Move from DataCache
description: Replace [DataCache] with [PragueCacheSource] - the attribute table, the code that changes, the wire format that does not, and the features that have no replacement yet.
---

# Move from DataCache

`[PragueCacheSource]` replaces `[DataCache]`. The old attribute works exactly as before and will be removed in a later version. Until then each `[DataCache]` class reports the warning [CACHE070](../reference/diagnostics.md#cache070--datacache-is-replaced-by-praguecachesource). To postpone the move, add `CACHE070` to `NoWarn`; a build with `TreatWarningsAsErrors` needs that right away.

You can move a project one cache at a time, but a foreign key joins caches of the same kind only, so move joined caches together.

## Attributes

| `[DataCache]` | `[PragueCacheSource]` |
|---|---|
| `[DataCache("Name")]` | `[PragueCacheSource(CacheName = "Name")]` |
| `[DataCacheTopic("t")]` | `[PragueCacheSource(Topic = "t")]` |
| `[DataCacheKey]` | `[PragueCacheKey]` |
| `[DataCacheIndex]`, `Many` | nothing, or `[PragueCacheIndex]` |
| `[DataCacheIndex(DataCacheIndexType.Range)]` | nothing, or `[PragueCacheIndex(Range = true)]` |
| `[DataCacheIndex(DataCacheIndexType.Unique)]`, `[DataCacheUnique]` | `[PragueCacheUnique]` |
| `[DataCacheHasValueIndex]`, `[DataCacheHasNotValueIndex]` | nothing: `WithX()` and `WithoutX()` on a nullable member |
| `[DataCacheForeignKey<T>(DataCacheJoinType…)]` | `[PragueCacheForeignKey<T>]`, with `[PragueCacheUnique]` for one-to-one |
| `[DataCacheIgnoreEquality]` | `[PragueCacheIgnoreEquality]` |
| `[DataCacheHeader]`, `[DataCacheFromTimestamp]` | `[PragueCacheHeader]`, `[PragueCacheFromTimestamp]` |

## Code

| Before | After |
|---|---|
| `{ get; set; }` | `{ get; init; }` |
| `List<T>`, `T[]` | `PragueList<T>`, `PragueArray<T>` |
| `row.Clone()`, edit, `AddOrUpdate` | `row.ToUpdate()`, edit, `AddOrUpdate` |
| `ExecuteClone()`, `ExecutePooledClone()` | `Execute()`, `ExecutePooled()`: rows cannot be changed, so there is nothing to protect |
| foreign key declared one-to-many or many-to-one | read from the model: unique means one row, otherwise a list |

The bytes on the topic stay the same, so producers and consumers can move at different times. Keep your MessagePack attributes and property names.

## Not available yet

Stay on `[DataCache]` for a cache that needs one of these:

- `[DataCacheGlobalLastUpdateIndex]` and `UpdatedAfter`
- foreign keys that are nullable, or that pick the value with a selector
- `[DataCacheValueIndex]` and `[DataCacheNoValueIndex]`; `WithoutX(constant)` covers "not equal"
- `[DataCacheSort]`; pass a comparer to `Sort`
- `[DataCacheStringIntern]`
- dictionaries and sets in a row
- `[DataCache<T>]` for a class you cannot annotate, and `[DataCacheFrom<T>]`
- a join from a cache of a referenced project to rows of this one. The other direction works.
