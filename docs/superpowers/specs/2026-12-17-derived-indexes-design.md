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

1. **Every project records its usage.** The generator finds every `WithX` call, wherever it is (a chain,
   a local, a helper method, an `Or` / `If` / `Match` branch), works out which cache it narrows, and records
   the member and how, as an assembly attribute the user never sees:

   ```csharp
   [assembly: PragueIndexUse(typeof(Common.Caches.ShowCache), "Status", DerivedIndexUse.Equality)]
   ```

   Which cache a call narrows:
   - **A cache from another assembly:** the call binds to a compiled `WithX`, and the
     `{Cache}DerivedPreparedQueryExtensions` class that holds it names the cache. Exact, any shape.
   - **A cache generated in the same project:** the call does not bind (a generator cannot see its own
     output). Its receiver is traced back to where the cache's type is written in source: a parameter,
     field, property, typed local or method return type; through `var` locals, builder steps and branch
     lambdas. That name is resolved the way C# will resolve it once the class exists: aliases, enclosing
     namespaces, file, namespace and global usings, matched against the caches this run generates.
   - **Untraceable** (a builder whose type is never written along the way): warning CACHE056 at the call.
     No index is guessed.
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
  they state facts, name a comparer, or tie several caches to one shared index. A direct-form foreign key
  keeps declaring the relation and its join methods, but its index is derived like any other (see Joins).
- `[DataCacheIndex]` is not needed. It is still honoured and adds to the derived set; its `InitialCapacity`
  hint cannot be derived and may return later as a hint attribute.
- `[DataCacheHasValueIndex]` / `[DataCacheHasNotValueIndex]` are derived from the parameterless `WithX()` /
  `WithoutX()` of a nullable member. `[DataCacheValueIndex]` is derived from a range with constant bounds,
  `[DataCacheNoValueIndex]` from `WithoutX(constant)` (see Constant bounds).

## The query surface

Without `DeriveIndexes`, `WithX` exists only for an indexed member. With it, every member of a supported
type (scalars, strings, enums, `DateTime`, their nullable forms) gets the `WithX` overloads that exist today
for indexed members, prepared (`{Cache}DerivedPreparedQueryExtensions`) and eager
(`{Cache}DerivedQueryExtensions`, which `Query()` and a join's filter callback bind to): equality and `In`
for every member, the range family for an orderable one, `WithX()` / `WithoutX()` for a nullable one,
`WithoutX(value)` for every non-collection one, `WithX(element)` for a list or array. They are emitted in the cache's project, by the existing emitters fed the derived members.

Per member, the uses decide the index:

| Uses of the member | Index |
|---|---|
| any range use | range; an equality use as well adds a unique or many index beside it |
| equality only, member `[DataCacheUnique]` | unique |
| equality only | many |
| `WithX()` on a nullable member | key set of the rows with a value |
| `WithoutX()` on a nullable member | key set of the null rows |
| equality on a `List<T>` / `T[]` member (`WithTags(tag)`) | element → rows; a null list holds nothing |
| a range with constant bounds (`rb => rb.Gt(0).Lte(Few)`) | key set of the rows inside them, as `[DataCacheValueIndex]` |
| `WithoutX(constant)` | key set of the rows whose member is anything else, null included, as `[DataCacheNoValueIndex]` |
| none | none |

### Nullable members

An index over a nullable member is keyed by the underlying type (`long?` → `long`) and holds only the rows
with a value. Writes go through `OptionalMemberIndex`, which hands a row to the inner index only when the
member has a value, so existing indexes' write paths are unchanged. Queries: the unique step already probes
by key; a list index over a nullable member is marked `IsOptional`, so its step probes the bucket instead of
reading the selector (a null row cannot read as `0`); a range index carries `HasKey`, and the plan builds an
`OptionalRangeStep` that checks it before comparing. All three are decided when the plan is built.

### Constant bounds

A range whose bounds are all constants (literals, `const` fields, enum members) is recorded as a `Window` use with
its bounds, not as a `Range` use. The executable builds, per window, the key set `[DataCacheValueIndex]` builds,
with the same comparison written out (`doc.Stock > 0`; the default comparer for a string). The derived `WithX`
with fixed bounds asks the cache, when the query is built, for the key set matching exactly its bounds, and falls
back to the member's range index (`DerivedRangeNarrower` makes the choice for a prepared query). A member only ever
compared to constants gets no range index.

`WithoutX(value)` records `NotEqual` with its constant; the executable builds `[DataCacheNoValueIndex]`'s key set,
`doc.Venue != "Club"`, so null rows are included. A value that is not a constant gets warning CACHE057 at the argument and records nothing:
building that query throws unless another query passes the same constant. An attribute cannot hold a decimal:
a decimal window falls back to a range use, and `WithoutX(decimal)` gets CACHE057.

### Joins

A direct-form `[DataCacheForeignKey<T>]` on a derived cache gets no index until something uses it: a
`JoinWith{T}` / `InnerJoinWith{T}` / `CountJoinWith{T}` (forward on the declaring cache or reverse on the
target), or a `With{FkMember}` filter. The cache's project emits the index field as a lazy property and its
creation as a static `CreateDerivedForeignKeyIndex{Member}` factory; the executable's registration calls the
factory, so the foreign key's shape (symmetric, unique, collection, selector) is decided where it is declared.
A call is matched to its foreign key by the join's name (`{T}[By{Prop}]`) in both directions; a bound call's
return type supplies the documents a reverse join needs from metadata. A `WithX` inside a join's filter
narrows the far side of the join. A dual-form foreign key (declared on the document it points at, hoisted onto the
one holding the key) is derived the same way: its attribute still generates the joins both ways, `JoinWith{T}[By{Prop}]`
on the holder and plain `JoinWith{T}` on the anchor, and the index is built once one of them or `With{FkMember}` is
used. A local call finds the anchor among the documents the run generates; for a compiled cache, the registration
trusts the `CreateDerivedForeignKeyIndex{Member}` factory its project emitted, since the anchor need not be visible.

### Statistics

After applying the registered sets, the cache's constructor lists its derived indexes in `Statistics.Indexes`
(and so in `GET /prague`) under the names the explicit indexes would have: `StatusIndex`, `StartsRangeIndex`,
`ShowIdIndex`. Key sets (has-value, windows, not-equal) are left out, as explicit ones are.

### Same indexes as the attributes

For the same uses, the derived set is the explicit one: the same factory and the same selector or comparison per
member. `DerivedIndexBenchmarks` (100k rows, explicit vs derived on one model): before windows and not-equal sets
became the attributes' key sets (they were a filtered range index and a comparer-based key set), eager `Group` +
window measured 28×; after, the eager shapes and writes measured 1.01–1.02× (short job, loaded machine). The write figure is to be measured again: until the pre-push
review of 2026-12-23 the benchmark rewrote most members with the value they had. A 4–5 ns gap on a frozen unique
lookup is per type: a second explicit cache measured as slow as the derived one.

## Scope

- `WithX` / `WithoutX` calls in any shape, prepared and eager: chains, locals, helper methods, `Or` / `If` /
  `Match` branches, join filters. Equality, `In`, range and has-value narrowers.
- Unique, many, range and key-set indexes; nullable members; foreign keys, direct-form and dual-form.
- Not yet:
  - windows on the optional-bounds form (`WithX(from, to)`);
  - a range builder passed as a method group or a delegate variable rather than a lambda: its bounds can't be
    read from syntax, so the use is classified unbound;
  - in the cache's own project, a one-parameter range lambda that goes through a method of the user's own
    (`rb => rb.Within(…)`): it reads as an equality;
  - the lower-level `JoinOne` / `JoinMany` called with an index directly;
  - `[DataCache<T>]` external caches;
  - CACHE056 for an untraceable `JoinWith{T}` (only `WithX` reports it);
  - in same-project name lookup: nested `namespace` blocks, a cache written with its namespace, and the innermost of
    two caches with one name.

## Later

1. The index set as one array entry (see Write cost).
2. praguec drops `[index]` from views.

## Open questions

- A member used both ways gets both indexes: a unique or many index for equality, a range index for ranges.
  (Decided: no single range index serving equality as `[v, v]`.)
- Two executables in one compilation graph (a test project referencing the app) both register a set for
  the same cache: the registry has to merge them, deduplicated by member and kind, rather than let one win.
- Whether `DeriveIndexes` becomes the default.

## State

Built: the attributes; `InMemoryDataCache` derived-index table (`TryAddDerivedIndex` / `GetDerivedIndex`, cold path),
the `Optional*Index` factories and `OptionalMemberIndex`, and the `DerivedIndexes<TCache>` registry; in the
generator (`CacheGenerator.DerivedIndexes.cs`) the per-member lookup properties, the derived prepared and
eager extension classes, the lazy foreign-key index properties and factories, the call finder (`WithX`,
`WithoutX`, joins and their filters, with same-project name resolution and CACHE056),
`[assembly: PragueIndexUse]` and the executable's module-initializer registrations. Existing caches' generated
output is byte-identical (462 files). Fixture: `tests/Prague.DerivedIndexes.{Caches,Queries,Tests}` — a cache
library, a query-only library and the hosting test executable with its own derived cache; 19 tests.

Not yet: an info diagnostic listing the derived indexes; a test for CACHE056; generator unit tests over single compilations (aliases, nested namespaces, global usings, a
partial shell of the cache class, every foreign-key shape).
