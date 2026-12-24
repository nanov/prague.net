# Inner join: bind the left when the row is reserved

## Problem

The eager joined flow (`CacheQueryBuilderCombined.ExecuteCoreJoined`) ran in this order:

1. `PrepareIndexedInner` — populate the candidate key set.
2. `ExecuteIndexedInner` — the inner-join resolvers match rights and **create result rows keyed by the left
   key**, writing only the right slot; the candidates narrow to the row keys.
3. `ExecuteBase` — read the left values for the candidate keys and write `row.Left`.

A left removed by a concurrent writer between 2 and 3 was missed by the base read. Its row stayed in the
result with `Left == default` and `Count > TotalCount`. A consumer hit it as a `NullReferenceException` on
`row.Left`, for a query of the shape

```csharp
lefts.Query().WithGroup(id).InnerJoinWith{Right}(b => b.WithSomeIndex()).ExecutePooled()
```

(a ManyToOne foreign key: `JoinOneLeftSymResolver`, `InnerFanOutContainer`).

The same hole opened without a removal when the left had a `Where` and an update made a reserved left fail
it: the base read re-evaluated the predicate and skipped the row's left.

## Decision

A row and its left are created together. The first inner join of a chain — the only one that creates rows —
reads the left from the store **at the moment it reserves the row** and writes it into the row. The base
read that followed is skipped.

Behaviour:

- A left removed after its row was reserved stays in the result of the query that matched it, carrying the
  instance that query read. A query that starts after the removal does not see it.
- A left that is gone when its row would be reserved gets no row. The query held only its key.
- A left replaced by `AddOrUpdate` after the reservation: the row keeps the instance it read.
- With a left `Where`, the predicate runs on the value that goes into the row, so a returned left always
  satisfied the filter when it was read.
- No row is handed out with a default `Left`; `Count == TotalCount` on an unpaged result.

Rejected alternatives:

- **Drop the row** (filter the result map after the base read). Cheap, but loses a row the query had matched.
- **Snapshot every candidate's left before the inner phase.** Reads all candidates instead of the matched
  ones and rents one array per query.
- **Keep removed entries reachable in the store** (a ring of removed nodes). Zero cost on the read path, but
  the guarantee is bounded by the ring size and breaks under a removal burst, which is exactly when the
  race happens.

## Design

All eleven row-creation sites of the inner phase call one generated method,
`Unsafe{Right}Accessor.GetValueRefOrAddDefault` (`JoinResults.tt`). The change is carried there; no resolver
body is edited for it.

- `JoinResults.tt` emits, per slot, a twin `Unsafe{Right}BindingAccessor<TKey, TLeft, TJoinResult, TLeftRead>`
  from the same template body. Only `GetValueRefOrAddDefault` differs: it reads the left first
  (`TLeftRead.TryRead`); on a miss it returns a ref into a sink row so the resolver's write lands
  harmlessly; on a hit it reserves the row, writes `Left`, and returns the slot.
- `ILeftRead<TKey, TValue>` (`QueryBuilders/LeftRead.cs`) has three struct strategies, chosen once per
  execution as a type argument: `LeftRead` (store point read), `FilteredLeftRead` (point read and the left
  `Where`), `NoLeftRead` (`Count()`, binds nothing).
- `ExecuteIndexedInnerProcessor` gains `TLeftRead` and hands the binding accessor to the first inner
  resolver only (`TLeftRead.Binds && _isFirst`). Every later inner resolver meets candidates that are a
  subset of the row keys, so it never creates a row and keeps the plain accessor.
- The binding accessor does not narrow the candidates in its post-walks. With the base read gone, nothing
  reads them after a sole inner join, so the intersect was dead work. The processor narrows them to the row
  keys once, before a later inner resolver, which is the only reader left.
- `JoinedResultContaier.ExecuteIndexedInner` picks the strategy from two new `ICandidatesExecutor` members
  (`BaseStore`, `BaseFilter`), owns the sink, and records `LeftsBound`.
- `CacheQueryBuilderCombined.ExecuteBaseJoined` replaces the direct `ExecuteBase` call in `ExecuteCoreJoined`
  and `ExecuteCoreJoinedKeyed`. With bound lefts it calls `ConsumeBase` (the one-shot contract of `Execute`
  without the read) and `SealBoundLefts` (clone-on-add of the left for the surviving rows, and the total).
  Without an inner join it is the base read as before.
- `CountCoreJoined` uses `NarrowIndexedInnerForCount`: the old flow, unchanged.

`JoinManyNestedResolver` reserved a row for every candidate parent and let the post-walk drop the childless
ones. Through the binding accessor that would read a left per candidate, so it now skips a parent without
children before reserving.

Companion fix: the three `JoinMany` early-outs (`JoinManyRightListIndexResolver`, `JoinManyLeftSymResolver`,
`JoinManyCollectionResolver`) emptied the candidates and returned, leaving behind the slots they had just
materialised and the rows an earlier inner join had created. They now run `RetainNonEmptyManySlots`. Before
this change those rows surfaced with a default `Left`; after it they would have surfaced as valid rows.

Second companion fix, found in review: `CacheQueryBuilderCoreCombined.GetCandidates` left the candidate set
unseeded when the left store was empty, so the next resolver's call seeded again. A left written in between
reached a resolver whose result map had been sized to zero and the query threw `ValueDictionary capacity
exceeded`. The seed is now decided once: an empty store leaves an initialised empty set.

## Cost

Counted per execution, `M` = rows the first inner join creates, `Mf` = rows that survive every inner join.

| Shape | Left-store reads | Result-map operations |
|---|---|---|
| One inner `JoinOne` (the production shape) | `M` → `M` | `2M` → `M` |
| Chained inner joins | `Mf` → `M` | `M + Mf` → `M` |
| `JoinMany` / count / nested join as first inner join | `Mf` → one per candidate with a bucket | unchanged |
| Outer-only chains, bounded top-K, frozen pipeline, `Count()` | unchanged | unchanged |

No new heap allocation and no new pooled rental. The left `Where` is evaluated as many times as before on
the single-join shape (the base read's evaluation moved to the reservation).

A sole inner join also drops the intersect of the candidates with the row keys (one hash probe per row).

Measured, pinned to CCD0, builds alternating (`benchmarks/Prague.Benchmarks/RESULTS.MD`, 2026-12-24): one
left-symmetric inner join 60.82 → 58.23 µs with the untouched control at −1.0 %; PK-to-PK 36.59 → 34.80 µs;
`InnerJoinMany` 131.50 → 120.96 µs; chained inner joins whose second join keeps half the rows +2–7 %.
Allocations unchanged.

## Boundaries

- "Found" means "its row was reserved". Before that the query holds a key, not a value.
- Removing a left also removes it from its own indexes, so a later join that finds the left through a
  left-side index reads a live index that no longer lists it. A later join keyed by the left key or by a
  right-side index is not affected. For the left-symmetric `JoinOne` (a ManyToOne foreign key) this is closed
  where the rows carry their Left — see *Later joins through a left-side index* below. Elsewhere the
  guarantee is the reserving join's, not the whole chain's: a later inner join drops the row, a later outer
  join leaves its right null. Either way the result is well formed.
- The match-map path (a first inner `JoinOne` with a key selector and shared rights) records matches during
  the walk and reserves rows afterwards, so a left removed in between gets no row. It still cannot produce a
  default `Left`.
- The bounded top-K path and the frozen pipeline read the left first and were never affected; they are not
  changed.
- `Count()` counts store membership after narrowing, as before; under a race it can differ by the lefts
  removed mid-query from what a concurrent `Execute` returns.

## Later joins through a left-side index

`JoinOneLeftSymResolver` asks the index's reverse map for a left's lookup key. Over rows that carry their
Left, a miss now falls back to the key the index's own selector gives for that Left (`TryRightKeyAt`,
`TryLookupKeyOfRow`). The fallback is out of line and runs on a miss only, so a query that is not racing a
writer does the work it did before. It covers the eager unfiltered outer fill, the filtered outer seeding and
the frozen fused fill (outer and inner).

A later inner left-symmetric join without a filter callback used to seed a pair per lookup key and walk each
right's live index bucket; a left that had left the index was not in the bucket. It now answers each row on
its own with the frozen fused fill's code (`FillRows` and the null-slot post-walk), which also drops the pair
set, the paired core and the bucket walk.

Not covered, and why:

- A later inner left-symmetric join with a filter callback: the callback narrows a pair set, and delivering
  by row instead of by bucket would add three pooled rentals to that shape.
- `JoinOneLeftUniqueIndexResolver`, `JoinManyLeftSymResolver`, the count join over left-symmetric buckets and
  the forward collection join: the same idea, not done here. The forward collection join has no scalar
  selector and needs its own design.
- Struct lefts: a default struct is a value, so a row whose Left was never written cannot be told apart.
- `Count()` and the frozen bounded narrowing: they hold keys, not lefts.

Side effects to know:

- A left-symmetric index registered on an already filled cache is not backfilled. Its lefts used to miss in
  the reverse map; they now resolve through the selector on the covered paths, and still miss in a first
  inner join, a later inner join with a filter callback, a `Count()`, the frozen bounded narrowing and the
  other joins listed above as not covered. For such lefts the result depends on the path: the same chain
  with and without a no-op `Where` on its second join can differ.
- A selector that throws on the fallback is a miss. A left whose selector threw when it was written is
  resident but unlisted, and a query must not start failing for it.
- The later unfiltered inner join reads the right store once per row instead of once per distinct right, and
  a key-selector shape calls the join's selector once per row instead of once per distinct lookup key.

## Tests

`tests/Prague.Core.Tests/Join/InnerJoinLeftBoundAtReservationCoreTests.cs`. The removal is made deterministic
from inside the join's right-side `Where` predicate, which the paired walk calls just before delivering that
right. A left that is gone at its reservation is landed from the left `Where` instead, which runs while the
index-seeded candidates are filtered. Covered: left-symmetric (execute / pooled / cloned, index-seeded,
replaced, under a left `Where`), PK-to-PK (after and just before the reservation, a stored default struct
left, a left made to fail the filter just before its reservation), a left gone at its reservation on
`InnerJoinMany`, `InnerCountJoin` (both branches) and the match-map path, chained inner joins including the
left-index boundary, an outer join before the inner one (slot 2), the three `JoinMany` early-outs, prepared
`Build()` and frozen replay, pool balance under a throwing left `Where` and a throwing `Clone()`, and a live
writer against eager readers.
