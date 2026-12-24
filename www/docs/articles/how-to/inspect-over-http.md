---
title: Inspect over HTTP
description: Mount Prague.Api to read feed and cache statistics and query any cache from a browser or curl, know the query-string syntax, and keep the endpoints off the public surface.
---

# Inspect over HTTP

**Goal:** look inside a running service's caches without attaching a debugger: sizes, load times, and ad-hoc queries by index.

**Prerequisite:** the `Prague.Api` package and an ASP.NET Core host that registers its caches with `AddPragueCaches`. Kafka is optional: `Prague.Api` depends on `Prague.Core` and `Prague.DependencyInjection` only. The code is in [`InspectOverHttp.cs`](https://github.com/nanov/prague.net/blob/main/samples/Prague.Samples/HowTo/InspectOverHttp.cs); the mounting blocks are compiled-only, the requests run in-process against the real endpoints, over caches registered with `AddPragueCaches` and filled by hand.

## 1. Mount

[!code-csharp[](../../../../samples/Prague.Samples/HowTo/InspectOverHttp.cs#inspect-mount)]

`MapPragueEndpoints` resolves `IDataCacheRegistry` and `PragueFeedsStatistics`, both registered by `AddPragueCaches`. It leaves statistics settings alone (`PragueCachesOptions.CollectStatistics` is on by default) and maps once per service provider: a second call is a no-op. For `Prague.Api.UI`, add `builder.AddPragueUI()` and `app.MapPragueUI()` next to it.

## 2. Statistics

[!code-csharp[](../../../../samples/Prague.Samples/HowTo/InspectOverHttp.cs#inspect-statistics)]

The body lists the feeds that fill the caches. `AddKafka` registers one feed per configuration section, that is, per consumer. Property names are camelCase:

```json
{
  "feeds": [
    {
      "name": "kafkaCaches",
      "kind": "kafka",
      "initialLoadTime": "00:00:02.4170000",
      "caches": [
        {
          "source": "orders.prod",
          "size": 120000,
          "liveSize": 120412,
          "indexes": {
            "CustomerIdIndex": {
              "liveKeysSize": 8010,
              "liveCapacitySlots": 262144,
              "liveOverwrites": 0,
              "liveValuesSize": 120412,
              "type": 0,
              "keysSize": 8000,
              "valuesSize": 120000,
              "capacitySlots": 262144,
              "overwrites": 0
            }
          },
          "collectedAt": "2026-12-17T10:15:00+00:00",
          "periodLength": "00:01:00"
        }
      ]
    }
  ]
}
```

| Field | Meaning |
|---|---|
| `name`, `kind` | The feed: for Kafka, the configuration section name and `kafka`. |
| `initialLoadTime` | Time to the end of the feed's initial load; zero while it is loading. |
| `source` | Where the feed reads the cache from: for Kafka, the resolved topic. |
| `size`, `collectedAt`, index `keysSize` / `valuesSize` / `capacitySlots` / `overwrites` | A snapshot. The Kafka feed takes it on each librdkafka statistics callback, every `StatisticsIntervalSeconds` while `KafkaStatisticsEnabled` is on; with it off they keep their initial values. |
| `liveSize`, index `liveKeysSize` / `liveValuesSize` / `liveCapacitySlots` / `liveOverwrites` | Read when the request is served. |

Indexes are keyed by the generated index field name; `type` is the numeric `DataCacheIndexType` (`0` Many, `1` Unique, `2` Range). A host with no feed, such as caches filled only by your own code, gets `{ "feeds": [] }`; the per-cache routes below work either way. Broker state, message counts and consumer lag are not in this body: read them from `KafkaCachesStatistics`, the [OpenTelemetry metrics](../advanced/kafka-integration.md#opentelemetry-metrics) or the [health checks](health-and-metrics.md). To read the same feed list in your own code, inject `PragueFeedsStatistics` and call `Collect()`.

## 3. Query a cache

`GET /prague/{CacheTypeName}` runs the generated query-string parser against the cache: indexed fields become lanes, the rest become `Where` filters, and the result is the first 100 rows unless you page.

[!code-csharp[](../../../../samples/Prague.Samples/HowTo/InspectOverHttp.cs#inspect-query-string)]

| Syntax | Meaning |
|---|---|
| `field=value` | equality (`field=1,2,3` or `field=[1,2,3]` is an IN) |
| `field>=10`, `field.gte=10` | also `>`, `<`, `<=` and `.gt`, `.lt`, `.lte` |
| `field=10..100`, `field=[10..100)` | range; `[` `]` inclusive, `(` `)` exclusive |
| `from=20&size=10` | offset and page size |

Field names are matched case-insensitively. An unknown field is ignored, not rejected. `sort=` is parsed but does not reorder the result.

## 4. By id

`GET /prague/{CacheTypeName}/{id}` is mapped only for caches whose generated `IsKeyParsable` is `true`. For the sample caches, `OrderCache` (string key) and `CustomerCache` (int key) both report `false`, so the route is a 404; query the key field instead: `/prague/OrderCache?orderId=ORD-001`.

## 5. Keep it internal

`MapPragueEndpoints` maps onto any `IEndpointRouteBuilder`, so a route group gives it a prefix, an authorization policy, or a host restriction.

[!code-csharp[](../../../../samples/Prague.Samples/HowTo/InspectOverHttp.cs#inspect-secure)]

## Pitfalls

- **Encoded operators.** `HttpClient` percent-encodes `>` and `[` in a URI string and the parser does not decode, so `total>=100` becomes an unknown field and is ignored. From code use the suffix form `total.gte=100` and the bare range `1000..2000`; typed into a browser both forms work.
- **Treating the collection endpoint as an API.** It allocates and serializes the cache's own instances; it is for inspection. Put real traffic behind your own endpoints ([Page an API](page-an-api.md)).
- **Mounting it on the public port.** It reads every cache. Use step 5, or bind it to a management port.
