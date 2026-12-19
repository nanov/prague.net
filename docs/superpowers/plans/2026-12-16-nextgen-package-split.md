# nextgen package split — plan

Status: decisions taken 2026-12-16 (§2). Only `nextgen` ships next, so every step lands on `nextgen` (§3). Research: Fable agent read-only pass over `nextgen` on 2026-12-16
(every csproj, the packed nuspecs, a build with Core's `InternalsVisibleTo` to Kafka removed, and a throwaway consumer
referencing only `Prague`). Key claims re-checked by hand.

## 1. Findings

**The structure is better than it feels; the problems are four specific defects, not the layering.**

What is fine:

- `Prague.Core` has zero package references and only `System.*` usings. No MessagePack, JSON, Kafka, OTel or logging.
- `Prague.Kafka` has no ASP.NET reference. A worker service or console host uses it without ASP.NET today. The one
  leftover is the `EndpointsMapped` flag on `KafkaCachesGlobalOptions` (`Options/Options.cs:21`), used only by `Prague.Api`.
- Core's `InternalsVisibleTo` to Kafka protects one type: `QuickLookupCache<,>`, used by
  `OpenTelemetry/PragueKafkaMetricsReporter.cs:47-51`.

What is wrong:

1. **The `Prague` package means "everything".** It is an empty assembly that references Attributes, Codegen, Core and
   Kafka, and it is the only package carrying agent skills. A cache-only user who wants the skills gets the MessagePack
   preview, librdkafka natives, Hosting, HealthChecks and OTel.
2. **DI exists only inside Kafka.** No `IServiceCollection` registration exists for a plain cache. The "no Kafka" path,
   `AddInternalCache` (`DependencyInjection.cs:709`), still requires the Kafka interfaces and still goes through
   `AddKafkaCaches`, which registers a producer, consumer and hosted service.
   `AddKafkaCaches` (`DependencyInjection.cs:829-895`) does five jobs in one method:
   | Lines | Job |
   |---|---|
   | 834-845 | Kafka options binding |
   | 847-851 | MessagePack configuration (process-global static) |
   | 853-860 | Generic registry DI |
   | 862-890 | Kafka producer, consumer and handlers |
   | 892-893 | Hosting |
3. **Option types are mislabelled.**
   - `KafkaCachesGlobalOptionsBuilder` configures only MessagePack.
   - `KafkaCachesGlobalOptions` mixes a Core setting (`StatisticsEnabled`), an ASP.NET flag (`EndpointsMapped`) and
     Kafka (`ClusterNames`).
4. **Hidden contracts in the generator.**
   - It emits different code depending on which types it finds in the compilation; there are 7 such probes.
   - Two are dead: `ExecuteKafkaDependencyInjectionExtensions`, never called, and the TestAdaptor branch, whose project
     was removed.
   - It matches `KafkaCacheHandlersBuilder.AddCache` parameters by the names `"topicName"`/`"isInternal"`
     (`CacheGenerator.Kafka.cs`, `GenerateExtensionMethodsForCache`), so renaming a parameter in Kafka silently changes the generated surface.
   - `CacheGenerator.cs` is 9,079 lines.

Constraint that survives any layout: Kafka members are emitted as partial parts of the user's entity and cache types, so
**the assembly declaring a `[DataCache]` type must reference `Prague.Kafka` to be Kafka-fed.** This follows from the
static-abstract design and is not a packaging defect.

## 2. Decisions for the owner

| # | Question | Decision |
|---|---|---|
| D1 | Should `Prague` become the cache-only package, with the Kafka skills moving to `Prague.Kafka`? | **Not now; later.** `Prague` stays "everything". Changing what it means is itself a breaking change, so it lands on nextgen or waits for the next major. |
| D2 | Merge `Prague.Attributes` into Core? | **No.** The attributes stay a separate package for the generator. |
| D3 | Pack the generator into the cache package and retire `Prague.Codegen`? | **No.** The generator stays a separate package. |
| D4 | Should `Prague.Api` / `Api.UI` work without Kafka? | **Yes, if cheap**, and it is: step 12. |
| D5 | Name of the new DI package | `Prague.DependencyInjection` (recommended). Choose `Prague.Hosting` only if it should grow into a hosting layer (§4, option B). |
| D6 | Move generic handler concepts (`ICacheAfterHandler`, `UpdateType`, key/value filters, `FilterDecision`) out of namespace `Prague.Kafka`? | **Yes, namespace only**, while breaking is free. They stay in the Kafka assembly. |
| D7 | Kafka vocabulary in Core (`TopicTemplate`, `PersistenceInfo.Partition`, `LoadingCompletion`) | **Leave it.** It costs no dependencies. |
| D8 | `Prague.Kafka.Internal` / `IO` types that generated code compiles against (`Enricher<T>`, `KafkaCacheProducer`, `PartitionRouting`) | Move them to a `Prague.Kafka.Generated` namespace with `[EditorBrowsable(Never)]`. They are public API in practice, so say so. |

The shipped set after this plan; only `Prague.DependencyInjection` is new:

```
Prague.Attributes, Prague.Core, Prague.Codegen   unchanged
Prague.DependencyInjection   AddPragueCaches, registry singleton, options     → Core, M.E.DI.Abstractions, M.E.Options
Prague.Kafka                 transport, serde, hosting, health, OTel          → Core, Prague.DependencyInjection, …
Prague                       facade + all skills                              unchanged (D1)
Prague.Api / Prague.Api.UI   HTTP inspection + UI                             → Core, Prague.DependencyInjection (step 12)
```

## 3. Migration sequence

Each step builds and passes `Prague.Tests.slnf` on its own.

**Where each step lands:** on `nextgen`, as one commit or small PR per step. Main gets no further release, so breaking changes need no `[Obsolete]` forwarders: options and namespaces move outright.

Steps 4 and 9 are deferred with D1–D3.

1. **Delete dead code.** *Done 2026-12-16.* The TestAdaptor and Kafka-DI generator branches, the commented-out
   `DependencyInjection` class, the empty `Serializers` class, `IKafkaCacheBuilderProvider.NewProducerBuilder`, and
   `[DataCacheJsonSerializables]` (the generator only matched it, never read it).
2. **Drop Core → Kafka `InternalsVisibleTo`.** *Done 2026-12-16.* `QuickLookupCache<,>` was used only by Kafka, so it
   moved to `Prague.Kafka.Internal`; Kafka now builds against Core's public API.
3. **Untangle the test graph.** *Done 2026-12-16.* The two perf-tooling tests that pulled `Prague.Core.Tests` through
   `Prague.Baseline.Scenario` to Kafka moved to `Prague.Kafka.Tests`.
4. *Deferred (D1–D3).* Package consolidation.
5. **Add `Prague.DependencyInjection`.** *Done 2026-12-16.* `services.AddPragueCaches(c => c.AddCache<T>(...), o => ...)`
   in namespace `Microsoft.Extensions.DependencyInjection`, with `PragueCachesOptions { CollectStatistics = true }`.
   Repeated calls add to one registry. Core's `DataCacheRegistryBuilder.Register<T>(config)` used to drop a config for a
   type already registered; every config now runs, in order, so Kafka can layer its topic setup on a plain registration.
   `Prague.DI.Tests` has real tests and is in `Tests.slnf`.
6. **Re-point Kafka DI at it.** *Done 2026-12-16.* `AddKafkaCaches` is gone; Kafka plugs into the base builder:
   `services.AddPragueCaches(c => c.AddCache<ViewCache>().AddKafka("section", k => k.AddOrderCache()))`. `AddKafka`
   keeps the old overload set and lives in namespace `Microsoft.Extensions.DependencyInjection`. Each Kafka cache
   registers through `PragueCachesBuilder.AddCache<T>(config)`, whose constructor registers the registry.
   `KafkaCachesGlobalOptions.StatisticsEnabled` became `KafkaStatisticsEnabled` (Kafka client statistics only);
   cache counters are `PragueCachesOptions.CollectStatistics`. `EndpointsMapped` is gone: `MapPragueEndpoints` guards
   itself per service provider.
7. **Rename the MessagePack options builder.** *Done 2026-12-16.* `KafkaCachesGlobalOptionsBuilder` is now
   `PragueSerializationBuilder`, and `AddKafka`'s last parameter is `serialization`:
   `AddKafka(o => ..., b => ..., s => s.WithMessagePackFormatterFactory(def => ...))`. `PragueMessagePack.Configure`
   still runs at registration time.
8. **Namespaces** (D6, D8). *Done 2026-12-16.*
   - D6: `ICacheAfterHandler<,>` and `UpdateType` moved to namespace `Prague.Core` (still in the Kafka assembly).
     The key/value/header filters needed nothing: their types are internal and the filters are methods on the
     cache builder.
   - D8: `Enricher<T>`, `NoOpEnricher<T>`, `PartitionRouting` and `CacheSerde<T>` moved to `Prague.Kafka.Generated`
     with `[EditorBrowsable(Never)]`. The generator's per-type enrichers are now emitted into that namespace too,
     instead of into `Prague.Kafka.Internal`. `KafkaCacheProducer` stays in `Prague.Kafka.IO`, because samples and
     skills use it directly.
   - `Prague.Kafka.Internal` has no public types left: `HeadersCollection`/`HeaderValues` were unused and are
     deleted, and `KafkaErrorHandling` is internal. Two uncalled generator methods (`GenerateEnricherProvider`,
     `GenerateEnrichMethod`) are deleted.
9. *Deferred (D1).* Skills split. When it happens, keep each skill name in exactly one package, and first check whether
   the cache-side skills mention Kafka.
10. **Split the generator file.** *Done 2026-12-16.* `CacheGenerator` is one partial class in ten files by feature
    (listed in `context/generated.md`). The generated output for Samples, Generated.Tests, Kafka.Tests and DI.Tests
    (461 files) is byte-identical before and after.
11. **Replace the `AddCache` parameter-name reflection.** *Done 2026-12-16.* The generator emits four fixed shorthands
    (`Add{X}()`, `Add{X}(string topicName)`, `Add{X}(Func<IServiceProvider, string>)`, `AddInternal{X}()`) and no
    longer reads `KafkaCacheHandlersBuilder`'s members. The `isInternal` flag left the public `AddCache` overload:
    `AddCache(Func<IServiceProvider, string>)` is public, and the flag lives on a private `AddCacheCore`.
    Bug fixed on the way: `AddInternal{X}()` passed the topic `"Prague..Internal"`, because the template it
    interpolated was never set. It now forwards to `AddInternalCache<X, K, V>()`, which uses the cache's own template.
12. **Make Api Kafka-free** (D4). *Done 2026-12-17.* `Prague.DependencyInjection` has `PragueFeedsStatistics`, which
    collects `PragueFeedStatistics` (name, kind, initial load time, caches) from every registered
    `IPragueFeedStatisticsSource`; each cache entry is a `Source` (the topic) over the cache's live Core statistics.
    `AddKafka` registers a source that reports one feed per consumer. `/prague` serves `{ "feeds": [...] }` in camelCase,
    always mapped (an empty list without a feed). Broker metrics, message counts and fetch-queue state stay in
    `KafkaCachesStatistics`, OpenTelemetry and the health checks. The dashboard binds to `PragueFeedsStatistics`.
    `Prague.Api` → Core + DI; `MapPragueEndpoints` no longer touches `KafkaStatisticsEnabled`.
    Original plan: Kafka appears in two places
    only: the `/prague` statistics endpoint (`EndpointMappingExtensions.cs:61-69`) and `CacheDashboard.razor`
    (`KafkaCachesStatistics`, `KafkaDataCacheStatistics`), plus `_Imports.razor:6`.
    - `Prague.DependencyInjection` gets a small statistics model (feeds → caches: counts, lag, state), which Kafka
      registers.
    - Api maps `/prague` only when that model is registered, and `EndpointsMapped` moves to Api's own options.
    - The dashboard binds to the generic model. Kafka-only columns become optional fields or leave the main table.
    - Result: `Prague.Api` → Core + DI. Kafka never references ASP.NET.
13. **Extract the apply half.** *Done 2026-12-17.* `IO/CacheFeedApplier.cs`: `CacheFeedApplier<TCache, TKey, TValue>`
    (sealed, no Kafka types) owns the load-phase compacting buffer (`LoadUpsert`/`LoadRemove`/`EndLoad`) and the live
    apply (`LiveUpsert`/`LiveDelete`/`LiveFiltered`) with the after-handlers; zero after-handlers skip the async method.
    `KafkaCacheHandler` keeps decode, filters, enrich and the live ring. A/B on full-real (net10, 2 alternating rounds,
    machine at load 7–16): ingest ~19k ent/s and query p50 97–98 µs on both sides, within noise.
    Original plan: inside Kafka, extract the apply half of `KafkaCacheHandler`
    (`KafkaCacheConsumer.cs:345-470`) into an internal `CacheFeedApplier<,,>`, with an A/B run of the production
    shapes. This keeps option B a mechanical step if a second feed ever appears.

Nothing on a query or ingest hot path moves except in step 12.

## 4. Rejected options

- **B — hosting/DI as a full layer, plus a feed seam.** Hosting, after-handlers, filters and the load/live applier move to
  a `Prague.Hosting` package; Kafka becomes one feed. It saves a Kafka user no dependencies (Hosting, HealthChecks and
  OTel.Api are light, and a Kafka service has them anyway). It means rewriting the 902-line consumer and the 961-line DI
  file, and re-measuring every production shape. Step 12 keeps the door open at a fraction of the cost.
- **C — transport + serializer split, with a generator per package.** Staying devirtualized means threading a `TSerde`
  type parameter through the handler, producer, public builder, generated `Add{X}Cache`, five header filters and the
  generated enricher. It also means two analyzer assemblies sharing symbol-parsing code. Nobody has asked for a second
  serializer or transport, and a second transport would still need its own load-phase "caught up" rule, its own
  `PersistenceInfo` meaning, a non-Kafka `IEnrichable`, and generator emission. No package layout makes those cheaper.
- **Separating Kafka from ASP.NET.** Already done, apart from the one flag that step 6 moves.
