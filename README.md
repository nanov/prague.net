# 🏰 Prague

**The High-Performance Event Cache from Kafka's City**

Prague is a compile-time-safe, in-memory event cache for .NET. It turns `[DataCache]` POCOs fed by
event-sourced Kafka topics into typed, indexed, queryable in-process views — with a Roslyn source
generator doing the wiring, zero reflection on the read path, and pooled, zero-allocation results.

[![NuGet](https://img.shields.io/nuget/v/Prague.svg)](https://www.nuget.org/packages/Prague/)
[![License](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-9.0%20%7C%2010.0-purple.svg)](https://dotnet.microsoft.com/)

> Working with an AI assistant? Point it at [`docs/llm-readme.txt`](docs/llm-readme.txt) — a dense,
> factual description of the API, its invariants and the mistakes it should not make.

```csharp
// Define your entities with relationships — every [DataCache] type is partial.
[DataCache]
public partial class Product {
    [DataCacheKey] public int Id { get; set; }

    [DataCacheIndex(DataCacheIndexType.Range)]
    public long ReleaseDate { get; set; }

    public string Brand { get; set; }
    public bool IsPublished { get; set; }
}

[DataCache]
public partial class ProductInfo {
    [DataCacheKey] public int Id { get; set; }

    [DataCacheForeignKey<Product>(DataCacheJoinType.OneToOne)]
    public int ProductId { get; set; }

    public string Warehouse { get; set; }
}

[DataCache]
public partial class Offer {
    [DataCacheKey] public int Id { get; set; }

    [DataCacheForeignKey<Product>(DataCacheJoinType.OneToMany)]
    public int ProductId { get; set; }

    public decimal Price { get; set; }
}

// Query with joins — compile-time safe, pooled, zero-allocation results.
using var results = productCache.Query()
    .WithReleaseDate(q => q.Gte(now))            // range index
    .Where(p => p.IsPublished)                   // residual filter
    .JoinWithProductInfo()                       // 1:1 join (generated from the FK)
    .JoinWithOffer()                             // 1:N join (generated from the FK)
    .ExecutePooled();                            // rents from ArrayPool; Dispose() returns it

foreach (var row in results) {
    var product = row.Product;                   // Product
    var info    = row.ProductInfo;               // ProductInfo? (1:1, null when missing)
    var offers  = row.Offers;                    // QueryResults<Offer> (1:N)
}
```

## 🗺️ At a glance

Kafka topic → consumer → typed `InMemoryDataCache` with secondary indices → pooled `QueryResults<T>`.
After-handlers fire on the live phase only; conditional updates (`UpdateType.Same`) suppress phantom churn.

> **Topic requirement — one partition per cache topic.** The initial-load handshake completes per cache
> on the first partition EOF, so a multi-partition cache topic goes live before the load has finished.
> Prague never creates its own topics (`AllowAutoCreateTopics = false`), so provision them with
> `--partitions 1` and `cleanup.policy=compact`. The full suggested topic configuration is in
> [`www/docs/articles/advanced/kafka-integration.md`](www/docs/articles/advanced/kafka-integration.md#creating-a-topic).

![Prague data flow](www/docs/images/data-flow.png)

Every `WithXxx` adds a candidate-narrowing lane. The runtime intersects them on a stackalloc bitmap and
short-circuits on the first empty set — no further index walks, no allocations.

![Query intersection](www/docs/images/query-intersection.png)

## ✨ Why Prague?

### **🚀 Extreme Performance**
- **11M+ reads/sec** with pooled queries (concurrent 3-level join, 10 readers + 2 writers; `HeavyJoinPooledBenchmarks`, see RESULTS.MD)
- **<100 ns** indexed lookups; **18 ns** for a frozen unique-key point lookup
- **0 B per execution** on pooled and frozen paths
- **3–36×** over the eager builder with `BuildFrozen()` on indexed shapes

> _Reads/sec is measured by the concurrent `HeavyJoinPooledBenchmarks` (10 reader threads + writers,
> pooled 3-level join): the count is the sum of result rows returned ÷ wall-clock seconds. All figures
> are from an Apple M4 Pro; absolute numbers vary by hardware. Every measured table lives in
> [`benchmarks/Prague.Benchmarks/RESULTS.MD`](benchmarks/Prague.Benchmarks/RESULTS.MD)._

### **🛡️ Compile-Time Safety**
- Fluent query API generated from your attributes — IntelliSense lists exactly the indices you declared
- Which verbs are reachable where (`Where`, `Sort`, `Join`, `Execute*`, inside an `Or` branch, inside a
  join filter, on a prepared builder) is enforced by the type system, not at runtime
- Type-state range builders, struct comparers, `static` lambdas — no reflection, no magic strings

### **🎯 Built for Event Sourcing**
- Conditional updates: generated deep structural equality decides `Add` / `Update` / `Same`
- Compile-time joins (1:1 and 1:N) driven by `[DataCacheForeignKey<T>]`
- Kafka consumer/producer on a raw, span-based zero-copy path; header/key/value filters; tombstones
- Global last-update index for incremental sync ("everything changed since T")

### **📊 Automatic Query Planning**
- `Unique`, `Many`, `Range` indices plus symmetric variants and predicate key-set indices
- Automatic intersection with short-circuit on the first empty lane
- Two query flavors: eager `Query()…Execute()` and prepared `Prepare()…Build()` / `BuildFrozen()`
  (plan once, bind one of three executors, execute at 0 B from any thread)

### **⚡ Modern .NET**
- Targets `net10.0` and `net11.0`; C# 14
- Source generators, `Span<T>`, `stackalloc`, `ArrayPool<T>`, static-abstract strategy structs,
  SIMD bitmap unions, lock-free readers

---

## 📦 Packages & installation

```bash
dotnet add package Prague          # facade: Core + Attributes + Codegen + Kafka
dotnet add package Prague.Api      # optional: HTTP inspection endpoints
dotnet add package Prague.Api.UI   # optional: Blazor UI over Prague.Api
```

| Package | What it is |
|---|---|
| `Prague` | Top-level facade. References `Prague.Core`, `Prague.Attributes`, `Prague.Codegen` and `Prague.Kafka`, and carries the [agent skills](https://nanov.github.io/prague.net/docs/articles/how-to/use-with-ai-agents.html). Add this one. |
| `Prague.Core` | Runtime: `InMemoryDataCache`, indices, query engine, prepared/frozen queries, joins. |
| `Prague.Attributes` | `[DataCache]`, `[DataCacheKey]`, `[DataCacheIndex]`, `[DataCacheForeignKey<T>]`, … |
| `Prague.Primitives` | `PragueList<T>`, `PragueArray<T>` and the contracts a cached type implements. Comes with `Prague.Core`. |
| `Prague.Codegen` | Roslyn source generator (`netstandard2.0`, referenced as an analyzer). |
| `Prague.Kafka` | Consumer/producer on the `Nanov.Kafka` fork, SerDe, filters, health checks, OTel. |
| `Prague.Api` / `Prague.Api.UI` | `MapPragueEndpoints()` HTTP surface over live caches, and a MudBlazor UI for it. |

Every package multi-targets `net10.0;net11.0`. Published versions are on the `0.6.0-pre.*` line.

---

## 🚀 Quick Start

### **1. Define your entity**

```csharp
using Prague.Core;

[DataCache]                                        // optional: [DataCache("OrdersCache")] to name the class
[DataCacheTopic("orders.events")]                  // optional: default template is "Cache.<ClassName>"
[DataCacheSort("ByPriority", "Priority:1", "CreatedAt:-1")]
public partial class Order {                       // must be partial
    [DataCacheKey]
    public string OrderId { get; set; }

    [DataCacheIndex(DataCacheIndexType.Many)]      // 1:N — many orders per customer
    public int CustomerId { get; set; }

    [DataCacheIndex(DataCacheIndexType.Range)]     // sorted — Gte / Lt / … queries
    public long CreatedAt { get; set; }

    [DataCacheIndex(DataCacheIndexType.Unique)]    // 1:1 — alternate key
    public string InvoiceNumber { get; set; }

    public decimal Total { get; set; }
    public int Priority { get; set; }
    public OrderStatus Status { get; set; }
}
```

**What the generator emits:** `OrderCache` (the wrapper: index fields, `Cache`, `Query()`, `Prepare()`,
`AddOrUpdate`, `TopicNameTemplate`, `ByPriorityComparer`), `Order.CacheEquals` / `CacheGetHashCode`
(deep structural equality), `Order.Clone()`, a query-string parser, and — when `Prague.Kafka` is
referenced — the enrichment and `AddOrUpdateAndProduce` / `RemoveAndProduce` helpers.

### **2. Create the cache**

```csharp
// Stand-alone (tests, in-process views)
var cache = new OrderCache();

// Or through the registry, which also wires joins and global indexes between caches
var registry = new DataCacheRegistryBuilder()
    .Register<OrderCache>()
    .Register<CustomerCache>()
    .Build();
var cache = registry.GetCache<OrderCache>();

// Or from Kafka through DI — see "Kafka integration"
services.AddPragueCaches(caches => caches.AddKafka(o => o.BootstrapServers = "kafka:9092",
    b => b.AddCache<OrderCache, string, Order>()));
```

### **3. Write**

```csharp
cache.AddOrUpdate(new Order { OrderId = "ORD-001", CustomerId = 42, /* … */ });   // timestamp = now
cache.AddOrUpdate(order, timestampMs);                                             // explicit timestamp

// Conditional update: false when the stored value is structurally equal
bool changed = cache.AddOrUpdate(sameOrder, out var previous);
```

### **4. Query**

```csharp
// One index
using var customerOrders = cache.Query()
    .WithCustomerId(42)
    .ExecutePooled();

// Several indices intersect; Where runs only on the survivors
using var recent = cache.Query()
    .WithCustomerId(42)
    .WithCreatedAt(q => q.Gte(yesterdayMs))
    .Where(o => o.Status == OrderStatus.Pending)
    .ExecutePooled();

// Sorted page — SortBounded for a page, Sort for the whole result (see "Sorted paging")
using var page = cache.Query()
    .WithCustomerId(42)
    .SortBounded(OrderCache.ByPriorityComparer)
    .ExecutePooled(skip: 0, take: 20);

Console.WriteLine($"Found {page.TotalCount} orders, showing {page.Count}");
```

`ExecutePooled()` rents from `ArrayPool` and **must be disposed** — `using var` is the idiom.
`Execute()` allocates and needs no disposal.

### **5. Direct index access**

```csharp
if (cache.InvoiceNumberIndex.TryGetValue("INV-001", out var orderId))   // Unique → TKey
    cache.Cache.TryGet(orderId, out var order);

var orderIds   = cache.CustomerIdIndex.GetValues(42);                      // Many → keys
var recentIds  = cache.CreatedAtIndex.GetValuesBetween(startMs, endMs);    // Range → keys
```

---

## 🎓 Learn more

The [docs site](https://nanov.github.io/prague.net/docs/) covers each topic with compiled, tested samples:

- [Index types: `Unique`, `Many`, `Range`, key-set and symmetric variants](www/docs/articles/core-concepts/index-types.md)
- [Query execution, plan selection, OR clauses, pooled results](www/docs/articles/core-concepts/query-engine.md)
- [Sorted paging: `Sort` vs `SortBounded`](www/docs/articles/core-concepts/sorted-paging.md)
- [Joins on foreign keys](www/docs/articles/core-concepts/joins.md)
- [Prepared and frozen queries: plan once, execute at 0 B](www/docs/articles/core-concepts/prepared-queries.md)
- [Conditional updates](www/docs/articles/core-concepts/conditional-updates.md)
- [Mapping, deep cloning, batch reads](www/docs/articles/how-to/map-clone-batch.md)
- [Global last update index (incremental sync)](www/docs/articles/advanced/global-last-update-index.md)
- [Kafka integration: topics, filters, after-handlers, producer](www/docs/articles/advanced/kafka-integration.md)
- [Health checks and OpenTelemetry metrics](www/docs/articles/how-to/health-and-metrics.md)
- [HTTP inspection (`Prague.Api`, `Prague.Api.UI`)](www/docs/articles/how-to/inspect-over-http.md)

---

## 🧵 Concurrency contract

Caches are written while queries read them — a live Kafka consumer on one side, request handlers on the
other. There is no query-time lock and no snapshot isolation, by design:

- **A query never fails because of a concurrent write.** No exception, no torn buffer.
- **A query makes no consistency promise.** A row written mid-query may be included or missed, and two
  legs of one join may disagree. Stale or short results are correct; the next query sees the write.
- Readers are lock-free (volatile-published generations with grace-period reclamation); the single
  writer per cache is the consumer thread. Value-side probes on the frozen path never return a row that
  contradicts the query.

---

## 🏗️ Architecture

**Data flow:** `[DataCache]` POCO → codegen emits `XxxCache` partial + index storage + fluent `Query()` /
`Prepare()` → at runtime `InMemoryDataCache` resolves the index plan, intersects on a stackalloc bitmap
and returns allocating or pooled results. `BuildFrozen()` plans once and binds one of three executors —
`PointLookup`, `Pipeline`, `Replay`.

```
src/
  Prague.Attributes/   Public attributes
  Prague.Primitives/   Read-only collections and the contracts of a cached type
  Prague.Codegen/      Roslyn source generator (netstandard2.0)
  Prague.Core/         Runtime: InMemoryDataCache, indexing, query execution, prepared/frozen
                       queries, joins, T4-generated combinatorial join builders
  Prague.DependencyInjection/  AddPragueCaches: registry + cache singletons, feed statistics
  Prague/              Top-level package facade
  Prague.Kafka/        Raw zero-copy consumer/producer, SerDe, filters, health, OTel, background worker
  Prague.Api/ Prague.Api.UI/   HTTP inspection surface + UI (no Kafka dependency)
tests/        NUnit per layer: Core (raw POCOs, no codegen), Generated (through codegen), Kafka
              (broker-free), Kafka.IntegrationTests (Testcontainers), DI, Tests.Models (fixtures)
samples/      Prague.Samples: every code block on the docs site, compiled and run as tests
benchmarks/   BenchmarkDotNet + RESULTS.MD (every measured table)
perf/         Regression tripwire — compare.py diffs runs against perf/baseline/<machine>.json
context/      Topic-first engineering notes (indexes, query, joins, kafka, …)
www/          Public docs site (DocFX) + landing page
docs/         Design specs and plans; llm-readme.txt
```

```bash
dotnet build Prague.sln                 # warnings are errors
dotnet test  Prague.Tests.slnf          # all tests; Kafka.IntegrationTests need Docker
dotnet run -c Release -f net10.0 --project benchmarks/Prague.Benchmarks -- --inProcess --anyCategories <cat>
perf/run.sh core|sort|sim|concurrent|all
```

---

## 🧪 Testing

A cache is a plain object: `new OrderCache()`, write, query, assert. No mocks, no broker for the data path.
See [Test without a broker](www/docs/articles/how-to/test-without-a-broker.md).

---

## 🆚 What Prague is — and is not

**Is:** a library, not a server. Caches live in your process; there is no network hop. Storage, indices,
joins and query builders are generated from attributes, so the plan is fixed by your call shape at
compile time and nothing is reflected over at runtime. Result sets are pooled.

**Is not:** a distributed cache (each process owns its caches; replication is the upstream log's job), a
relational database (fluent expressions over typed indices, not SQL), or an eviction cache (no TTL / LRU —
the topic's compaction is the retention policy).

What you will not find elsewhere in one package: compile-time-checked queries with automatic index
intersection, generated 1:1 / 1:N joins with pooled results, a prepared/frozen query form that executes
at 0 B and is planned once, change detection baked into every write, and a Kafka hydration path that is
zero-copy from the broker's buffer to your POCO.

---

## 📚 Documentation

- **Docs site** — [nanov.github.io/prague.net](https://nanov.github.io/prague.net/): guides at [`/docs/`](https://nanov.github.io/prague.net/docs/),
  generated [API reference](https://nanov.github.io/prague.net/docs/api/index.html), and [`/llms.txt`](https://nanov.github.io/prague.net/llms.txt) for assistants.
- **Docs site sources** — [`www/docs/`](www/docs/), organised by what you are trying to do:
  [Tutorial: Build an Order Service](www/docs/articles/tutorial/build-an-order-service.md)
  · Core concepts ([Index Types](www/docs/articles/core-concepts/index-types.md), [Query Engine](www/docs/articles/core-concepts/query-engine.md),
  [Sorted Paging](www/docs/articles/core-concepts/sorted-paging.md), [Prepared and Frozen Queries](www/docs/articles/core-concepts/prepared-queries.md),
  [Conditional Updates](www/docs/articles/core-concepts/conditional-updates.md), [Joins](www/docs/articles/core-concepts/joins.md))
  · [How-to guides](www/docs/articles/how-to/) (page an API, incremental sync, filters, after-handlers, DI hosting, HTTP inspection, testing, health and metrics)
  · [Kafka Integration](www/docs/articles/advanced/kafka-integration.md), [Global Last Update Index](www/docs/articles/advanced/global-last-update-index.md), [Performance Tuning](www/docs/articles/advanced/performance-tuning.md)
  · Explanation ([How Prague Works](www/docs/articles/explanation/architecture.md), [The Concurrency Contract](www/docs/articles/explanation/concurrency.md), [Ordering and Determinism](www/docs/articles/explanation/ordering-and-determinism.md))
  · Reference ([Attributes and Generated Code](www/docs/articles/reference/attributes.md), [Generator Diagnostics](www/docs/articles/reference/diagnostics.md), [Benchmarks](www/docs/articles/reference/benchmarks.md)).
- **Compiled samples** — [`samples/Prague.Samples/`](samples/Prague.Samples/): every code block on the docs site is a region of
  this NUnit project and runs in CI, so the docs cannot drift from the library.
- **For LLMs and coding assistants** — [`docs/llm-readme.txt`](docs/llm-readme.txt).
- **Engineering notes** (how it works inside) — [`context/`](context/): `core.md`, `indexes.md`,
  `query.md`, `joins.md`, `collections.md`, `generated.md`, `kafka.md`, `kafka-filters.md`,
  `kafka-serde.md`, `kafka-health.md`. [`CLAUDE.md`](CLAUDE.md) maps topics to files.
- **Design history** — [`docs/superpowers/specs/`](docs/superpowers/specs/) and
  [`docs/superpowers/plans/`](docs/superpowers/plans/).
- **Measurements** — [`benchmarks/Prague.Benchmarks/RESULTS.MD`](benchmarks/Prague.Benchmarks/RESULTS.MD);
  regression baseline in [`perf/README.md`](perf/README.md).

---

## 🤝 Contributing

Issues and pull requests on [github.com/nanov/prague.net](https://github.com/nanov/prague.net/issues).
Build with `dotnet build Prague.sln` (warnings are errors), test with `dotnet test Prague.Tests.slnf`.
Never hand-edit `*.generated.cs` — change the generator or the T4 template. Re-measure A/B after any
executor change; `RESULTS.MD` records the numbers.

## 📄 License

MIT — see [LICENSE](LICENSE).

## 🙏 Acknowledgments

Named after Prague, the birthplace of Franz Kafka, whose works inspired the Kafka streaming platform
that Prague integrates with. Kafka access is through the
[`Nanov.Kafka`](https://www.nuget.org/packages/Nanov.Kafka) fork for its raw,
span-based consume/produce APIs.

---

**Built for Kafka, Fast as Thought** 🏰
