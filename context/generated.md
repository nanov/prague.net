# Prague.Codegen — source generation & T4

> **Read when:** changing the source generator, T4 templates, attributes, or anything that emits `*.generated.cs` / `XxxCache` partials.

Two generation mechanisms. **Never hand-edit `*.generated.cs`** — change the generator or the template and rebuild. After touching `Prague.Codegen` / T4, run `Prague.Generated.Tests`.

## Roslyn source generator (`CacheGenerator*.cs`)

One `partial class CacheGenerator`, split by feature: `CacheGenerator.cs` (pipeline, `Execute`), `.CacheClass`
(the `XxxCache` partial), `.QueryBuilders` (fluent/prepared builders, joins, register), `.QueryParser`, `.Clone`,
`.Equality`, `.Kafka` (producer, enrichers, `AddXxxCache`), `.Json`, `.Models`, `.Symbols` (attribute and type helpers).

**Incrementality** (`.Incremental`): every emitter reads symbols, so every output takes the `Compilation`, which is new on each IDE keystroke. Outputs sit behind a gate (`CacheGate`; `DerivedGate` adds the `WithX` sites and global usings) that carries the compilation and compares on a fingerprint: compilation options, each `[DataCache]` declaration's text and position, and the shape (accessibility, members, attributes, base, interfaces, and the type's and each member's position, where diagnostics point) of every source type those reach, subclasses included (the clone/equality emitters look for subclasses of a polymorphic member anywhere: the roots are interfaces and unsealed classes among the cache types and those reached as a member's type or a type argument, here or in a referenced assembly (a referenced type isn't written, but its members and bases are reached for roots); every declaration with a base list is resolved and walked if a root is anywhere in its base chain or interfaces; not roots, so missed: `object` and `System`/`Microsoft` types). Referenced assemblies compare by reference. The semantic walk covers the reached types only; the subclass scan resolves declarations with a base list, never method bodies. Don't move the walk into a per-declaration syntax provider: Roslyn re-runs a semantic transform for every matched node on each compilation change (the step reports `Unchanged`, not `Cached`), so that walks every type in the project. An edit that leaves the fingerprint unchanged leaves the outputs `Cached` (`CacheGeneratorIncrementalTests`). **An emitter that starts reading something new must add it to the fingerprint**, or the IDE shows stale output until the next relevant edit; command-line builds run a fresh driver and are unaffected. Costs: while the fingerprint holds, Roslyn keeps the last gate, so its compilation stays in memory beside the live one; the derived gate builds its own cache gate (one snapshot for its sites and its compilation), so the walk runs twice per edit.

Driven by `[DataCache]` POCOs. For each it emits a `partial XxxCache` with: index storage + `Cache.AddXxxIndex(...)` calls, the fluent `Query()` API, the `Cache` property, FK join-convenience methods, and the query-string API (`TryApplyParam`, `ApplyFilter`, `StringQueryInternal`). Every `[DataCache]` type must be `partial`.

## Attributes → codegen (public surface, `src/Prague.Attributes/`)

| Attribute | Effect |
|-----------|--------|
| `[DataCache]` | Marks a POCO as a cache item; emits its `XxxCache`. |
| `[DataCacheKey]` | Primary key property. |
| `[DataCacheIndex(type, Symmetric=)]` | Secondary index — impl + semantics in [`indexes.md`](indexes.md). |
| `[DataCacheForeignKey<T>(DataCacheJoinType)]` | FK → emits `JoinWith{T}` / `InnerJoinWith{T}` (`OneToOne` / `OneToMany` / `ManyToOne`). |
| `[DataCacheValueIndex]` / `[DataCacheNoValueIndex]` / `[DataCacheHasValueIndex]` / `[DataCacheHasNotValueIndex]` | Key-set indices — see [`indexes.md`](indexes.md). |
| `[DataCacheGlobalLastUpdateIndex]` | Group key for a global LastUpdated index. |
| `[DataCacheSort]` | Custom sort comparer. |
| `[DataCacheIgnoreEquality]` | Excludes a property from equality / hash (drives conditional-update change detection). |
| `[DataCacheTopic]` | Generates a cache topic constant. |
| `[DataCacheFrom]` / `[DataCacheFromTimestamp]` | Copy properties from a source type. |
| `[DataCacheHeader]` | Maps a property to a Kafka header (header SerDe in [`kafka-serde.md`](kafka-serde.md)). |

## `[PragueCacheSource]` caches

Rows that cannot be changed plus `XUpdate : X`. Design: `docs/superpowers/specs/2026-12-23-praguec-read-update-models-design.md`. All of it is in `CacheSource/` and `CacheGenerator.CacheSources.cs`, uses no `[DataCache]` emitter, and writes what praguec's `cs-prague1` writes for a table, so everything in the next section applies to its output too.

- **Pipeline:** type names → `CacheSourceReader` (model, CACHE059–066) → `RowEmitter`, `UpdateEmitter`, `CacheEmitter` (+ `CacheFilter`, `JoinEmitter`; fixed text in `CacheSourceText`) → files compared by text. The model is read again after every edit because it needs the whole compilation; the step `CacheSourceFiles` is what stays cached.
- **Calls in the same project do not bind**, since a generator does not see its own output. `ReadCalls` adds the output to a copy of the compilation and runs the two `[PragueCache]` readers (`GetLinkedRow`, `GetPragueIndexUse`) there.
- **`__TakeEdits`:** a write moves open lists and nested updates into the row. The row's own method walks its nested rows, because a plain row built in an initializer can hold updates. `__AsRow` turns an update into a plain row where the member's class has derived classes: MessagePack picks a union tag by `GetType() ==`. The cache does the same to a whole row whose class has derived classes (`TakenBody` in `CacheEmitter`).
- **Metadata** sits on the topmost class of a hierarchy that is a cache's row (`CacheSourceContext.MetadataOwner`); a derived row with a cache of its own shares it.
- **`PragueListUpdate.TakeArray` ends the list:** the array is the row's from then on, so every later use throws.
- **Setters** are `UnsafeAccessor` calls to `set_X`, so a custom `init` body runs.
- **Array stores:** a cache of `Order` holds `OrderUpdate` objects, which makes `T[]` stores pay the covariance check. Result buffers store through `ArrayStore.Set`.
- **On the topic (`WireModel`, `WireEmitter`):** `[PragueField(n)]` is slot `n - 1` of the message array, the bytes of `[Key(n - 1)]`. `WireModel` follows rows, keys and the types of all numbered members, computed ones too (a type it missed would be written by name, by reflection), and reports CACHE066; that does not reject the class, so the cache is still generated and the diagnostic is the only error. `WireEmitter` writes one `PragueWire.g.cs` per assembly: a formatter per type, a union formatter per class with `[PragueUnion]`, and a module initializer that calls `SourceGeneratedFormatterFactory.Instance.Register`. MessagePack's generator does not see Prague's output, so emitted MessagePack attributes would do nothing or throw. A class is written by its own project, a struct by every project that holds it. A setter of a generic base class is reached through an accessor in a class with the same type parameters (`SetterAccessor`). No unsafe code: consumers do not have `AllowUnsafeBlocks`. Off without `Prague.Kafka`. `WireBytesTests` compares the bytes with `[Key]` classes.
- CACHE070 (`CacheGenerator.Migration.cs`) warns on `[DataCache]`; `Directory.Build.props` silences it for this repo.
- Tests: `Prague.CacheSources.Tests` (runs them), `CacheSourceGeneratorTests` (diagnostics, writes that must not compile).

## praguec caches (`[PragueCache]`)

praguec writes these caches as ordinary C# source, so nothing is generated *from* the type. `Prague.Codegen` reads the calls a project makes on them. Every call binds, so there is no tracing through locals or callbacks as `[DataCache]` needs.

- **Indexes** (`CacheGenerator.PragueCacheIndexes.cs`): a `WithX` call names its cache through its extension class (`{Cache}DerivedQueryExtensions`, `{Cache}QueryExtensions` and the `Prepared` twins); a join names its foreign key in `[PragueGeneratedJoin]`. Every project records its uses (`PragueCacheIndexUses.g.cs`), an executable registers them for itself and its references (`PragueCacheIndexRegistrations.g.cs`). A foreign key counts only if the cache has `CreateDerivedForeignKeyIndex{Member}`.
- **Slot names** (`CacheGenerator.LinkedSlots.cs`): one extension block per closed row type, read from the call's return type (`PragueLinkedSlots.g.cs`, C# 14). A table joined twice is numbered in join order, unless its row type names the link: `Joined<TPrevious, TSlot, TLink>`, whose marker (`XCache.Links.Buyer`, `XCache.ReverseLinks.Buyer`) gives `row.Buyer` and `row.OrdersByBuyer`.
- Shared with `[DataCache]`: `CacheGenerator.IndexRegistrations.cs` and `CacheGenerator.SlotNames.cs`. The new files call nothing that exists only for `[DataCache]`; keep it that way, so that family can be deleted.
- Tests: `PragueCacheIndexesGeneratorTests`, `LinkedSlotsGeneratorTests`; praguec's `TestAgainstTheRuntime` (`PRAGUE_NET=<this checkout>`) runs real output against this code.

## FK join-convenience methods

`[DataCacheForeignKey<T>]` emits `.JoinWith{T}()` / `.InnerJoinWith{T}()`, outer + inner, at every chain level. Where the slot is a `QueryResults` (the rows resolved by `JoinManyRightListIndexResolver` / `JoinManyCollectionResolver` below) it also emits `.CountJoinWith{T}()` / `.InnerCountJoinWith{T}()` — same overloads and same sorted twin, a `JoinCount<T>` slot, resolver `JoinCountResolver` over that family's bucket read ([`joins.md`](joins.md) § Count join). Four overloads each: no-filter, filter lambda and filter + user-state `TArg` for `Query()`, and a filter lambda for `Prepare()` — forwarding to the lower-level join extensions and their `NoFilter`/`JoinFilter`/`JoinFilterWithArg` strategy structs ([`joins.md`](joins.md)).

Which method lands on which cache, by declared cardinality and FK shape. "Forward" = on the declaring cache; "reverse" = on the target cache. Every row emits all three filter flavors of both `JoinWith{T}` and `InnerJoinWith{T}`; the last column is the `Sort`/`SortBounded` twin, which is **outer and no-filter only** (a `SortedQuery<TInner>` discriminator is `IBaseJoinable` but not `ICacheCarrier`, so `InnerJoinWith` and the filtered flavors cannot bind — eager too).

| FK declaration | Direction | Auto index | Resolver | `Sort →` twin |
|---|---|---|---|---|
| `OneToMany` on a scalar | reverse (target cache) | `CacheKeyValueListIndex` on the declaring cache | `JoinManyRightListIndexResolver`; `CountJoinWith{T}` → `JoinCountResolver` + `JoinManyRightListBuckets` | yes |
| `OneToOne` on a scalar | reverse (target cache) | `CacheUniqueIndex` / `CacheSymmetricUniqueIndex` on the declaring cache | `JoinOneRightUniqueIndexResolver` | yes |
| `ManyToOne` on a scalar | forward | `CacheSymmetricKeyValueListIndex` | `JoinOneLeftSymResolver` (shape A1) | yes (#92) |
| `OneToOne` on a scalar, **not** the PK | forward (#92) | `CacheSymmetricUniqueIndex` | `JoinOneLeftUniqueIndexResolver` (shape L1) | yes (#92) |
| `OneToOne` on the **PK** property | forward (#92) | plain `CacheUniqueIndex` (unused by the join) | `JoinOneResolver` (PK-to-PK, no index step) | yes (#92) |
| `ManyToOne` on a `List<TKey>` | forward + reverse | `CacheCollectionSymmetricKeyValueListIndex` | `JoinManyCollectionResolver`; `CountJoinWith{T}` → `JoinCountResolver` + `JoinManyCollectionBuckets` (reverse) / `JoinManyCollectionForwardBuckets` (forward) | yes (both directions) |
| selector `OneToOne` on the PK | forward | none | `JoinOneResolver` + `KeySelector` (static method group) | no |
| selector `OneToOne` on a non-PK | forward | `CacheSymmetricUniqueIndex` (raw FK type) | `JoinOneLeftUniqueIndexResolver` + `KeySelector` | no |
| selector `ManyToOne` | forward | `CacheSymmetricKeyValueListIndex` (raw FK type) | `JoinOneLeftSymResolver` + `KeySelector` | no |

Notes:
- **Several FKs from one entity to one target** name every join `JoinWith{T}By{Prop}` (and the `Inner`/`CountJoin` forms), forward and reverse alike: `ForeignKeyJoinSuffix` counts the declaring entity's direct-form FKs to that target, and a single FK keeps the plain name. Dual-form declarations are not counted, so a direct FK plus a dual-form one to the same target still collide.
- **A self-referencing FK** gets the forward join only (reverse discovery skips the entity itself), and `Register` skips it as a dependency: registering itself before `AddCache` re-entered `Register` forever.
- **`OneToMany` has no forward method.** A scalar FK holds one right key, so the forward direction would be the same one-row lookup — but driving it needs the auto index upgraded to the symmetric variant, i.e. a reverse map on every `OneToMany` FK for a join the declared cardinality points away from. Declare `ManyToOne` (or the dual form, which `InvertJoinType` flips into it) to get the forward join.
- The non-PK `OneToOne` auto index **is** the symmetric variant since #92 — the forward join reads its `.Reverse`. `CacheSymmetricUniqueIndex` derives from `CacheUniqueIndex`, so `With{FkProperty}` and the reverse join are unchanged. A `OneToOne` FK on the PK keeps the plain index (PK-to-PK needs no reverse map).
- A forward `OneToOne` is skipped silently when its types cannot bind the identity overload: FK-on-PK with a different right PK type, or a non-PK FK whose property type is not the right PK type.

Enum FK (an enum whose underlying type is the target's key type; `GetEnumForeignKeyKeyType`): the auto index is keyed by the **key type** and filled with a cast (`(ushort)doc.Quote`), so every family above, reverse and sorted included, sees a plain key-typed FK. `ForeignKeyIndexKeyTypeName` / `ForeignKeyValue` are the only places the cast is spelled. An explicit `[DataCacheIndex]` on one is CACHE052; an enum collection stays CACHE049 (a `List<E>` cannot be read as a list of the key type without a copy).

A mismatched FK (CACHE009 / CACHE049 / CACHE052; `IsMismatchedForeignKey`) is dropped from every direct-form FK list after its diagnostic — the declaring cache's pipeline and the target side's reverse discovery alike — so it emits no index or join and the diagnostic is the only error. An explicit index on an enum FK (CACHE052) is not emitted either. Dual-form declarations are not filtered: a mismatched one (CACHE009 / CACHE044) still cascades on the anchor side, as before. Enum FKs are direct-form only.

Selector-form FK (`DataCacheForeignKey<T, TSelector>`): the auto-index is keyed by the FK property's **raw type** (selector applied at *join* time, not index-build), so `With{FkProperty}(rawType)` is usable as a plain standalone filter.

## Prepared queries (generated surface)

Next to the eager `Query()` the generator emits, per `[DataCache]` wrapper, the build-once / execute-on-demand twin (`GenerateQueryMethods` + `GeneratePreparedBuilderExtensions` in `CacheGenerator.QueryBuilders.cs`; engine in [`query.md`](query.md) → "Prepared queries"):

- **Entry points** on the wrapper: `Prepare()` (`TArgs = NoArgs`) and `Prepare<TArgs>()`, both `Cache.Prepare<XxxCache, TKey, TValue, TArgs>(this)` — the Core carrier overload. The discriminator is `PreparedQueryDiscriminator<XxxCache>`: it carries the **wrapper**, not the raw `InMemoryDataCache`, while the recorder (`PreparedNarrowers<TKey,TValue,TArgs,TChain>`) carries the raw cache.
- **Extension class** `XxxCachePreparedQueryExtensions`, receiver `in CacheQueryBuilderCombined<TDiscriminator, PreparedNarrowers<TKey,TValue,TArgs,TChain>, TKey, TValue, TResolverChain, TResult>`. Each overload forwards to the hand-written prepared `UseIndex` over the same wrapper index field the eager `WithXxx` reads, so the return type grows the chain by one `NarrowerLink<TChain, {Narrower}, …>`. Emitted per index kind:
  - Unique / Many / FK / collection-Many (`.Forward`) / key (`WithKey`, `With{KeyProp}` over `Cache.KeyIndex`): `WithXxx(T value)`, `WithXxx(Func<TArgs,T>)`, `WithXxx(ReadOnlyMemory<T>)`, `WithXxx(T[])`, `WithXxx(Func<TArgs, ReadOnlyMemory<T>>)` → `UniqueIndexEq/EqArg/In/InArg` or `ListIndexEq/EqArg/In/InArg`, plus `WithXxx(IReadOnlyCollection<T>)` → the same `In` narrower over a copy taken at the call (`CollectionKeys.Snapshot`). The eager `T? value` (null = skip), `ReadOnlySpan<T>` and `List<T>` forms have no twin: a recorder cannot skip a link at build time by value, store a span, or borrow a list (a `List<T>` argument binds the collection overload and is copied).
  - **Collection overloads are overloads of last resort.** Eager and prepared `With…(IReadOnlyCollection<T>)` carry `[OverloadResolutionPriority(-1)]`, as do the Core `UseIndex` overloads they forward to: an array, an `ArraySegment<T>` and a `QueryResults<T>` convert to a span *and* to a read-only collection, so without the priority every such call is CS0121. Applying the attribute needs C# 13, so the generator emits these overloads only when `SupportsOverloadResolutionPriority(compilation)`; below that the surface is what it was. `CollectionOverloadBindingTests` compiles consumer code at C# 12 / 13 / 14 and reads which overload each call bound.
  - Range: `WithXxx(Func<RangeQueryBuilder<T>, TRb>)` and `WithXxx(Func<RangeQueryBuilder<T>, TArgs, TRb>)` → `RangeNarrower` / `RangeArgNarrower`; optional bounds `WithXxx(Func<TArgs,T?> from, Func<TArgs,T?> to, bool fromInclusive = true, bool toInclusive = true)` → `RangeOptionalArgNarrower` (value-type key) or `RangeOptionalRefArgNarrower` (reference-type key; the generator picks by `IsValueType` because the emitted return type names the narrower) and `WithXxx(T? from, T? to, …)` → `RangeOptionalNarrower`. A `null` bound is the open side; both `null` records a no-op step.
  - Key-set (`[DataCacheHasValueIndex]` → `WithXxx()`, `[DataCacheHasNotValueIndex]` → `WithoutXxx()`, value / no-value indexes): parameterless → `KeySetNarrower`.
  - Global last-updated on the key: `UpdatedAfter(long | DateTime | DateTimeOffset)`, `UpdatedAfter(after, untilInclusive)` per time type, `UpdatedAfter(Func<TArgs,long>)`, `UpdatedAfter(Func<TArgs,long>, Func<TArgs,long>)` → `GlobalLastUpdatedAfter/Between/AfterArg/BetweenArg`. The eager `out long max` forms are execution-time outputs and are not emitted.
- **Carrier scoping rule** (same as eager): every prepared overload is constrained `TDiscriminator : struct, IIndexNarrower, ICacheCarrier<XxxCache>`, so it binds only on this wrapper's builders — a `WithXxx` of cache A on cache B's prepared builder is CS0315 — and reaches the index through `GetDiscriminator(ref …).Cache.XxxIndex`.
- **Branch rule**: `Or` / `If` / `IfElse` / `Match` branch and arm builders are discriminated by `PreparedNarrowOnly<XxxCache>` / `PreparedConditionalBranch<XxxCache>` carrying the **same** wrapper, so every generated `WithXxx` binds inside a branch or arm (bound and parameterized). `Match` / `If` / `Or` themselves are hand-written generic extensions that already bind on generated builders — nothing is emitted for them. `Where` binds in `If` branches and `Match` arms only; joins, sort and `Build()` never bind inside a branch (CS0315, exactly as eager `Or`).
- **FK `JoinWith{T}` / `InnerJoinWith{T}`: only the filter form has a twin.** The no-filter emission binds on `TExecutor : ICandidatesExecutor` (the recorder implements it) and `TDiscriminator : IBaseJoinable, ICacheCarrier<XxxCache>` (the top-level prepared discriminator implements both), so `Prepare().WithXxx(..).JoinWith{T}().Build()` compiles as-is for every FK shape, outer and inner. The eager filter overloads require `ILiveQuery`, which a prepared builder is not; `EmitPreparedFkJoinWithOverload` emits the prepared one, whose callback is a nested prepared query over `TArgs`. There is no filter + `TArg` form on `Prepare()`.
- **`Sort`/`SortBounded` → `JoinWith{T}` is emitted for every non-selector family** (#92 closed the two gaps), **outer and no-filter only**: the `SortedQuery<TInner>` discriminator is `IBaseJoinable` but not `ICacheCarrier`, so `InnerJoinWith` and the filtered flavors still cannot bind (CS1061 / CS0315, eager too). So `Prepare().SortBounded(cmp).JoinWith{T}()` compiles for reverse many, reverse one-to-one, both collection directions, the scalar forward many-to-one and both forward one-to-one shapes. Selector-form FKs have no sorted twin. `FrozenFkJoinBenchmarks` carries two of them, `Fk_SortBounded_OneToOneReverse` and `Fk_SortBounded_ManyToOne`.
- Query-string API (`TryApplyParam` / `StringQueryInternal`) is eager-only.

Tests: `tests/Prague.Generated.Tests/Prepared/` (differential vs eager per overload family, joins, branches, `Match` + optional range, allocation).

## T4 templates (`Prague.Core/*.tt`)

`JoinQueryBuilders.tt` and `JoinResults.tt` emit the **combinatorial** join builders and result accessors. Regenerate via the template, never edit the output. Load-bearing emitted members: per-accessor `RetainNonNullSlots<TKey,TRightValue>(ref candidates)` + `GetKeys` (chained-inner correctness); `Right{N}NonNullFilter` structs; per-accessor `RetainRows` / `PruneRows` (the inner post-walk by key for a struct right value, with the `RowKeyFilter` predicates in `QueryBuilders/RowKeyFilter.cs`) and `NarrowCandidatesToRows` (the first inner join's post-walk) — see `context/joins.md`. Phase 1B region emits `CacheQueryBuilderCombinedJoinNewLevel{N}Extensions` (chained joins) for every `JoinOne` family, left-symmetric included.

## Tests

`tests/Prague.Generated.Tests` — NUnit, exercises the **generated** layer using `[DataCache]` fixtures under `Fixtures/` (Entities, Enums). `Join/` mirrors `Prague.Core.Tests/Join/` but through codegen.
