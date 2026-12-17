# Derived indexes: indexes from queries, not attributes (experimental)

Status: step 1 MVP implemented 2026-12-17 (see "MVP state" at the end). Branch `nextgen-derive-indexes`, on top of `nextgen`.

## Goal

A `[DataCache]` type declares only facts about its data: its key, which members are unique
(`[DataCacheUnique]`) and its relations (`[DataCacheForeignKey]`). It declares no `[DataCacheIndex]`. Every
index is generated at compile time from the queries that use it, and nothing is created at runtime: a member
no query uses gets no index and costs no memory or write time.

No project that queries a cache writes anything beyond its queries. A shared `Common.Caches` project holds
the `[DataCache]` types; services and libraries that reference it query them; the executable that hosts
them gets the indexes.

This matches praguec's split, where `[unique]` is the producer's fact and `[index]` the consumer's choice:
the consumer's choice moves from the view into its queries.

## How it works

1. **Every project records its usage.** The generator finds each query chain that starts at a cache's
   `Prepare()` / `Prepare<TArgs>()` and ends in `BuildFrozen()`, and records every member the chain
   narrows and how, as an assembly attribute the user never sees:

   ```csharp
   [assembly: PragueIndexUse(typeof(Common.Caches.ShowCache), "Status", IndexUse.Equality)]
   ```

   The project also gets the `WithX` overloads its chains call (below).
2. **The main project generates the indexes.** In an executable (`OutputType=Exe`, which test projects
   are too), the generator reads `PragueIndexUse` from every referenced assembly, transitive ones included,
   adds its own chains' uses, and emits per cache an index set: the index fields and one sealed method that
   adds them to the cache. A `[ModuleInitializer]` registers each set before any code of the assembly runs,
   so it is in place before a cache is constructed.
3. **The cache adds what is registered.** A cache with `DeriveIndexes` is generated, in its own project,
   with its key index and a constructor that asks the registry for its index set and adds those indexes
   to the same `ICacheIndex<TKey,TValue>[]` the generated indexes go into today.
4. **`WithX` binds at build time.** The `WithX` a library calls was compiled before the main project's
   index set existed, so it finds its index in the cache's set when `BuildFrozen()` runs, once; the frozen
   query keeps the reference. An execution costs what it costs today, 0 B.

**A missing index throws when the query is built**, naming the cache, the member and the use. It happens
only when the main project was compiled without seeing the chain, for instance a plugin loaded at runtime;
falling back to a scan would hide that mistake. (Decided for now; revisit if a real case wants the scan.)

### Write cost

None added. Today a write loops over the cache's `ICacheIndex<TKey,TValue>[]` with one interface call per
index (`InMemoryDataCache.cs`, the `_indeces` loop), and derived indexes join that array. A later step can
register the whole set as one array entry whose method calls each index directly: one interface call per
write instead of one per index, cheaper than today for a cache with two or more indexes.

## Attributes

| Attribute | Who writes it | Meaning |
|---|---|---|
| `[DataCacheUnique]` (new) | the user, on a member | No two rows share the value. A fact, not an index: an equality use of the member gets a unique index instead of a many one. |
| `[DataCache(DeriveIndexes = true)]` (new property) | the user | Turns derivation on for this cache while the feature is experimental. |
| `[assembly: PragueIndexUse(...)]` (new) | the generator | What a project's chains use. In `Prague.Attributes`, hidden from IntelliSense. |

Existing attributes under `DeriveIndexes`:

- `[DataCacheKey]`, `[DataCacheForeignKey]`, `[DataCacheSort]`, `[DataCacheGlobalLastUpdateIndex<T>]` stay:
  they state facts, name a comparer, or tie several caches to one shared index.
- `[DataCacheIndex]` is not needed. It is still honoured and adds to the derived set; its `InitialCapacity`
  hint cannot be derived and may return later as a hint attribute.
- `[DataCacheHasValueIndex]` / `[DataCacheHasNotValueIndex]` become derivable from the parameterless
  `WithX()` / `WithoutX()` forms, and `[DataCacheValueIndex]` / `[DataCacheNoValueIndex]` from a comparison
  against a constant. Neither is in step 1.

## The query surface

Without `DeriveIndexes`, `WithX` exists only for an indexed member. With it, every member of a supported
type (scalars, strings, enums, `DateTime`, their nullable forms) gets the prepared `WithX` overloads that
exist today for indexed members: equality and `In` for every member, the range family for an orderable one.
They are emitted in the project whose chains call them, as extensions on that cache's prepared builder.

Per member, the uses decide the index:

| Uses of the member | Index |
|---|---|
| any range use | range; an equality use as well adds a unique or many index beside it (MVP; see open questions) |
| equality only, member `[DataCacheUnique]` | unique |
| equality only | many |
| none | none |

## Step 1 scope

- Frozen queries only: `Prepare()` / `Prepare<TArgs>()` chains ending in `BuildFrozen()`, written as one
  expression. Equality, `In` and range narrowers, inside `Or` / `If` / `Match` branches too.
- Unique, many and range indexes.
- Not yet: the eager `Query()`, `Build()` without `Freeze`, chains split across variables or helper methods,
  joins, key-set and value indexes.

## Later

1. Joins: a detected `JoinWith{T}()` / `JoinMany` adds the many index on the foreign key it looks up.
2. The eager `Query()` surface.
3. Chains split across locals and helper methods.
4. The index set as one array entry (see Write cost).
5. praguec drops `[index]` from views.

## Open questions

- A member used both ways gets both indexes in the MVP. A range index alone could serve equality as `[v, v]` with less memory; measure before switching.
- Two executables in one compilation graph (a test project referencing the app) both register a set for
  the same cache: the registry has to merge them, deduplicated by member and kind, rather than let one win.
- Whether `DeriveIndexes` becomes the default once the eager surface is covered.

## MVP state

Built: the attributes; `InMemoryDataCache` derived-index table (`TryAddDerivedIndex` / `GetDerivedIndex`, cold path)
and the `DerivedIndexes<TCache>` registry; in the generator (`CacheGenerator.DerivedIndexes.cs`) the per-member
lookup properties and `{Cache}DerivedPreparedQueryExtensions` (the existing prepared emitter, fed derived members),
the chain finder, `[assembly: PragueIndexUse]` and the executable's module-initializer registrations. Existing
caches' generated output is byte-identical (462 files). Fixture: `tests/Prague.DerivedIndexes.{Caches,Queries,Tests}`
— a cache library, a query-only library and the hosting test executable; 5 tests.

Not yet: the diagnostics above; derived indexes in the cache's statistics; `[DataCache<T>]` external caches;
nullable members; members compared by a foreign-key `JoinWith`; the eager surface; generator unit tests over
single compilations (chain shapes, `Or` / `If` branches, a partial shell of the cache class).
