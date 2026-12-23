---
title: Upgrade from 0.14
description: The breaking changes since Prague 0.14 - target frameworks, AddPragueCaches, MessagePack 4, the split statistics flags, moved namespaces, generated shorthands and the GET /prague body - with the code to change.
---

# Upgrade from 0.14

This release breaks source compatibility with 0.14 in the places listed below. Nothing is marked `[Obsolete]` first: the old names are gone, so the compiler finds every call site for you.

Every C# block on this page compiles and runs in [`UpgradeFrom014.cs`](https://github.com/nanov/prague.net/blob/main/samples/Prague.Samples/GettingStarted/UpgradeFrom014.cs), except the MessagePack one, which comes from [`KafkaIntegration.cs`](https://github.com/nanov/prague.net/blob/main/samples/Prague.Samples/Advanced/KafkaIntegration.cs).

## Summary

| 0.14 | Now |
|---|---|
| `net9.0`, `net10.0`, `net11.0` | `net10.0`, `net11.0` |
| `AddKafkaCaches(...)` | `AddPragueCaches(c => c.AddKafka(...))` |
| `WithMessagePackResolver`, `CompositeResolver` | `WithMessagePackFormatterFactory`, `MessagePackFormatterFactory.Combine` |
| `KafkaCachesGlobalOptionsBuilder` | `PragueSerializationBuilder` |
| `StatisticsEnabled` | `KafkaStatisticsEnabled` and `CollectStatistics` |
| `EndpointsMapped` | removed |
| `ICacheAfterHandler<,>`, `UpdateType` in `Prague.Kafka` | in `Prague.Core` |
| Generator-facing types in `Prague.Kafka.Internal`, `Prague.Kafka`, `Prague.Kafka.SerDe` | in `Prague.Kafka.Generated`, hidden |
| `JoinResult<Customer, int>` from a count join | `JoinResult<Customer, JoinCount<Order>>` |
| typeless polymorphic members | `[UnionTag<T>(n)]` |
| `/prague`: `{ "Consumers": … }` | `{ "feeds": [ … ] }`, camelCase |

## Target frameworks

Every package targets `net10.0` and `net11.0`. Projects on `net9.0` stay on 0.14 or move to .NET 10. Change `TargetFramework(s)` in each project that references Prague; [Installation](installation.md#project-hygiene) has the settings the generated code needs.

## Registration: `AddPragueCaches`

Registration moved to the new package `Prague.DependencyInjection`, which `Prague.Kafka` (and so the `Prague` facade) references. `AddPragueCaches` registers the `IDataCacheRegistry`; Kafka plugs into its builder with `AddKafka`, which keeps every overload `AddKafkaCaches` had: section name, options delegate with or without the `IServiceProvider`, cache builder and the serialization delegate.

[!code-csharp[](../../../../samples/Prague.Samples/GettingStarted/UpgradeFrom014.cs#upgrade-registration)]

Both extension methods are in namespace `Microsoft.Extensions.DependencyInjection`. The cache builder, the filters, `WithAfterHandler<T>()`, the keyed `KafkaCacheProducer`, the hosted worker and `IConfiguration` binding behave as before. Calls add up the way repeated `AddKafkaCaches` calls did.

New: caches that no topic feeds can be registered without Kafka, `caches.AddCache<ViewCache>()`, next to `AddKafka` or on their own. See [Host with DI](../how-to/host-with-di.md#4-caches-without-a-topic).

## Namespaces

`ICacheAfterHandler<TKey, TValue>` and `UpdateType` moved from `Prague.Kafka` to `Prague.Core`, which every file that declares a cache already imports. They still ship in the `Prague.Kafka` assembly. A handler file that imported only `Prague.Kafka` for them needs `using Prague.Core;`.

[!code-csharp[](../../../../samples/Prague.Samples/GettingStarted/UpgradeFrom014.cs#upgrade-usings)]

The types that generated code compiles against moved to `Prague.Kafka.Generated`: `Enricher<T>` and `NoOpEnricher<T>` from `Prague.Kafka.Internal`, `PartitionRouting` from `Prague.Kafka`, and `CacheSerde<T>` from `Prague.Kafka.SerDe`. They are hidden from IntelliSense. If your code named them, change the namespace. `Prague.Kafka.Internal` has no public types left. `KafkaCacheProducer` stays in `Prague.Kafka.IO`.

## Statistics options

`KafkaCachesGlobalOptions.StatisticsEnabled` controlled two things. It is now two options:

- `KafkaCachesGlobalOptions.KafkaStatisticsEnabled`: librdkafka statistics (broker state, lag, throughput), every `StatisticsIntervalSeconds`. The `BrokersDown` readiness check needs it; set `MinBrokersUp = 0` if you turn it off.
- `PragueCachesOptions.CollectStatistics`: per-cache operation counters, set through the second argument of `AddPragueCaches`.

Both default to `true`.

[!code-csharp[](../../../../samples/Prague.Samples/GettingStarted/UpgradeFrom014.cs#upgrade-statistics)]

`EndpointsMapped` is gone. `MapPragueEndpoints` tracks per service provider whether it has mapped its routes, so a second call does nothing. It also no longer turns statistics on: in 0.14 it forced `StatisticsEnabled = true`, now it leaves both options as configured, so an app that sets `CollectStatistics = false` gets no per-cache counters, and `/prague` reports zero sizes.

## MessagePack 4

Prague now builds on MessagePack `4.0.0-preview.1`. Your own code that calls MessagePack directly follows MessagePack's v4 migration; on Prague's side these things change.

**Custom formatters.** `WithMessagePackResolver` and the resolver composite are replaced by formatter factories. The serialization delegate is the last argument of `AddKafka`, and its builder is `PragueSerializationBuilder` (was `KafkaCachesGlobalOptionsBuilder`). The lambda receives Prague's default chain; combine yours in front of it:

[!code-csharp[](../../../../samples/Prague.Samples/Advanced/KafkaIntegration.cs#messagepack-resolver)]

**Polymorphic members.** The default chain no longer includes the typeless resolver. A member declared as an interface, an abstract class or `object` is serialized only when the declared type lists its implementations with `[UnionTag<T>(n)]`:

[!code-csharp[](../../../../samples/Prague.Samples/GettingStarted/UpgradeFrom014.cs#upgrade-union-tag)]

**Integer keys keep their bytes.** Integer keys and integer `[DataCacheHeader]` values are still written at full width (`int` 7 is `d2 00 00 00 07`), as 0.14 wrote them; MessagePack 4 alone would write the one-byte form. Kafka compacts and partitions by key bytes, so a topic written by 0.14 and by this release keeps one record per key, and tombstones still hit the old records. No action is needed for a plain integer key.

**Composite keys can change bytes.** The full width covers a key that is an integer. An integer inside a tuple key, and a nullable integer (`int?`, `long?`) inside a record struct key, is now written in the short form: `(1, 2)` was `92 d2 00 00 00 01 d2 00 00 00 02` and is `92 01 02`. If a producing service has such a key, Kafka treats the old and new forms as different keys, so a tombstone no longer removes the old record. Have the upgraded producer write such a cache to a new topic. Non-nullable integers in a record struct key keep their bytes.

## Count joins: `JoinCount<T>`

The slot of a `CountJoinWith{T}` was an `int` and is now a `JoinCount<T>`. It converts to `int`, so arithmetic, comparisons and `int n = row.Right` still compile. Code that spells the row type out has to name the counted type: a result or `FrozenQuery` field, an `IComparer<JoinResult<…>>`, a method parameter.

[!code-csharp[](../../../../samples/Prague.Samples/GettingStarted/UpgradeFrom014.cs#upgrade-count-slot)]

`var n = row.Right` now holds a `JoinCount<T>`. System.Text.Json writes it as the number; MessagePack has no formatter for it, so copy the count into an `int` before serializing a row with MessagePack.

New, and optional: joined rows can be read by table name, `row.Customer` and `row.Orders` instead of `row.Left` and `row.Right`. The positions keep working. See [Joins](../core-concepts/joins.md#calling-joins).

## Generated `Add{Cache}` shorthands

The generator now emits four fixed shorthands per cache on the `AddKafka` builder, instead of deriving them from the builder's parameter names:

[!code-csharp[](../../../../samples/Prague.Samples/GettingStarted/UpgradeFrom014.cs#upgrade-shorthands)]

`AddInternal{Cache}()` used to register the cache under the topic `Prague..Internal`; it now uses the cache's own topic template, like `AddInternalCache<TCache, TKey, TValue>()`. The public `KafkaCacheHandlersBuilder.AddCache` overload that took a topic resolver no longer has an `isInternal` parameter: use `AddInternalCache` for an internal cache.

## `GET /prague` and `Prague.Api`

`Prague.Api` and `Prague.Api.UI` no longer reference `Prague.Kafka`; they need only what `AddPragueCaches` registers, so they work for caches without a broker. The statistics body changed shape:

- 0.14: `KafkaCachesStatistics` serialized in PascalCase, `Consumers` → per-cache size, load time, messages received and index sizes.
- Now: camelCase `{ "feeds": [ { "name", "kind", "initialLoadTime", "caches": [ { "source", "size", "liveSize", "indexes", "collectedAt", "periodLength" } ] } ] }`. A Kafka section is one feed of kind `kafka`; `source` is the topic. [Inspect over HTTP](../how-to/inspect-over-http.md#2-statistics) describes every field.

Message counts, broker metrics and fetch-queue state are no longer in the body. They stay in `KafkaCachesStatistics`, the [OpenTelemetry metrics](../advanced/kafka-integration.md#opentelemetry-metrics) and the [health checks](../how-to/health-and-metrics.md). Update any dashboard or script that parses `/prague`. To read the feeds in code, inject `PragueFeedsStatistics`:

[!code-csharp[](../../../../samples/Prague.Samples/GettingStarted/UpgradeFrom014.cs#upgrade-feeds)]

## Other removals

- `KafkaCachesBackgroundService` (obsolete in 0.14) is removed. Derive from `BackgroundService` and start `ExecuteAsync` with `await registry.LoadingCompletion.WaitAsync(stoppingToken);`, as in [Host with DI](../how-to/host-with-di.md).
- Unused public types are removed: `SharedMemoryStreamPool` (and with it the `Microsoft.IO.RecyclableMemoryStream` dependency), `AutoCloner<T>`, `SortedNoResolver<,,>`, `IDataCacheEntity`, `ICacheEqualityComparer<T>`, `IJoinQueryResultDisposer`, `EmptyDisposer`, `IFlippedResolvers`, and `CResult`/`ICResult` in `Prague.Core.TypeSystem`. Nothing in Prague used them.
- `[DataCacheJsonSerializables]` is removed; the generator never read it. Delete the attribute.
- `[DataCacheStringIntern]` on a non-string property is now reported as CACHE054; 0.14 reported it as CACHE052, which also named an unrelated error.
- New warning CACHE055: MessagePack's source generator ignores a `[DataCacheStringIntern(false)]` opt-out. See [Generator Diagnostics](../reference/diagnostics.md).
