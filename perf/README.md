# Prague performance baseline

A regression tripwire, not a benchmark suite. Each run produces a small set of
stable metrics that `compare.py` diffs against a committed, machine-specific
baseline; any metric that moves outside its tolerance band fails the run
(exit 1). CI runs it per-PR; locally you run it before/after a hot-path change.

## Configs

Five configs, each measuring a progressively larger slice of the stack:

- **core-only** — BenchmarkDotNet (`perf/Prague.Baseline.Bdn`). Per-op latency and
  allocation of the cache primitives in isolation: ingest `AddOrUpdate` and each
  query shape. No Kafka, no threading. Deterministic.
- **core-sort** — the same BDN project, `*CoreSortBenchmarks*`, in its own process:
  the `query.sort*` shapes. Deterministic.
- **full-sim** — harness (`perf/Prague.Baseline.Harness`, `--config full-sim`).
  In-process replay of the **managed** Kafka ingest tail with **no broker and no
  librdkafka**: pre-encoded MessagePack value bytes pinned in native memory →
  `CacheSerde.DeserializeFromSpan` (zero-copy) → `Enricher.Enrich` →
  `AsyncValueSpWorker` ring (Nanov.HighPerformance.Threading.Workers) → worker-loop `cache.AddOrUpdate`. It does
  **not** exercise the `RawConsumer` topic/poll loop or any librdkafka path —
  that boundary is deliberate, so full-sim stays deterministic and Docker-free.
- **concurrent** — harness (`--config concurrent`). Read-under-write: N readers run the
  pooled `multiJoin` while one writer applies updates; emits `read.throughput` and the
  contended `multiJoin` percentiles. Included in `all`. Details under "Follow-ups".
- **full-real** — harness (`--config full-real`). Same harness against a real
  Kafka broker via Testcontainers. **Opt-in**: needs Docker, is excluded from
  `all` and from CI, and must be invoked explicitly.

## How to run

```bash
perf/run.sh core|sort|sim|real|concurrent|all [--bless] [--machine <class>]
```

- `core` — BDN core-only (`*CoreQueryBenchmarks*`, `*CoreIngestBenchmarks*`)
- `sort` — BDN core-sort (`*CoreSortBenchmarks*`), the `query.sort*` shapes. A separate process from
  `core` on purpose: BDN's in-process toolchain shares one `PragueArrayPool` across benchmark classes,
  and a class must not inherit the pool state or the JIT/GC history another left behind.
- `sim` — full-sim harness     `concurrent` — read-under-write harness
- `real` — full-real harness (Docker), **opt-in**
- `all` — `core` + `sort` + `sim` + `concurrent` (`real` is **not** included; run it explicitly)

The machine class is required; supply it via `--machine <class>` or the
`PRAGUE_PERF_MACHINE` env var (the flag wins). `PRAGUE_PERF_COMMIT` is set
automatically from `git rev-parse --short HEAD`. On a runner where the CPU name
is not auto-detected, set `PRAGUE_PERF_CPU` to label `env.cpu` in the output.

Examples:

```bash
perf/run.sh all --machine apple-m4pro-darwin        # core + sort + sim + concurrent, compare vs baseline
perf/run.sh core --machine apple-m4pro-darwin        # just the BDN core config
PRAGUE_PERF_MACHINE=linux-x64-ci perf/run.sh all     # machine class via env var
perf/run.sh real --machine apple-m4pro-darwin        # full-real (requires Docker)
```

Each config writes `perf/out/<config>.json`; `compare.py` then diffs those
against `perf/baseline/<machine-class>.json` and prints a per-metric table.

### Exit codes

| code | meaning |
|---|---|
| `0` | every metric inside its tolerance band |
| `1` | at least one metric regressed |
| `2` | **the comparison itself is not trustworthy** — see below |

`2` is deliberately distinct from `1`. A tripwire that cannot fail is worse than no
tripwire, because a green run reads as coverage. Three ways that used to happen
silently, all now hard errors:

- **No baseline for this machine class.** Every metric prints `NEW`, nothing is
  compared, and the old script returned `0`. Seed it with `--bless` — and be
  deliberate about it, since blessing writes whatever the current run measured.
- **A baselined metric missing from the run.** A renamed or dropped benchmark is
  simply not compared, so a whole scenario can silently stop being watched.
- **Another .NET major than the baseline's.** The runtime alone moves every number.
  Re-bless on the new one, from a commit whose performance is already accepted.

A note on the `*.alloc` metrics: the BDN process runs with
`System.GC.HighMemoryPercent=99` (set in `Prague.Baseline.Bdn.csproj`).
`ArrayPool<T>.Shared` trims on gen2, and when the runtime reports High memory
load it clears every thread-local pool slot; BDN forces a gen2 right before its
allocation-measurement iteration, so on a busy laptop the pooled shapes re-rented
every buffer they touch inside that iteration. That re-warm read as ~204 B/op on
`joinMany`/`multiJoin`, appearing and disappearing with the host's memory load
(the 65 B ↔ 268 B flip; issue #74). With the threshold raised the pool stays warm
and every pooled query shape reads a flat 0 B, which `compare.py` gates strictly:
against a zero baseline any byte is a regression.

**Read the magnitude before you go hunting.** The smallest object on the .NET heap
is 24 B, so a pooled shape reading **1–2 B/op cannot be a per-query allocation** —
it is BDN dividing a handful of one-off bytes by the ops in the measurement
iteration, and on the slowest shapes (~90–190 µs/op, so few ops per iteration) a
couple of KB of pool re-warm lands as exactly that `1 B`. It is not deterministic:
measured on `apple-m4pro-darwin` at `d781863` (i.e. on `main`, with no branch
applied), `query.sortTiedJoined.alloc` and `query.sortTiedJoinedBoundedPage.alloc`
read `0/0`, then `0/1`, `1/1`, `1/1` across four consecutive `run.sh sort` runs,
and the same commit reads differently again when the process runs only those two
benchmarks instead of all eight — the reading depends on what else shared the
process and on host memory pressure, not on the code under test. `core`'s
`joinMany` / `joinManyAll` / `multiJoin` behave the same way.

So: a sub-24-B reading is this artefact — leave the baseline alone and do **not**
bless it, because blessing writes 1 B into a ±2% gate whose whole value is that
the baseline is 0. A reading of **24 B or more**, stable across runs, is a real
per-query allocation — a `this`- or local-capturing lambda at the call site is the
usual cause (use the `TArgs` overloads with a `static` lambda).

## Metrics

Metric ids are stable and config-scoped:

| id | unit | meaning |
|---|---|---|
| `ingest.throughput` | ent/s | entities applied per second (higher is better) |
| `ingest.alloc` | bytes | bytes allocated per ingested entity |
| `query.<type>.p50` / `.p99` / `.p999` | ns | query latency percentiles |
| `query.<type>.alloc` | bytes | bytes allocated per query |

Query `<type>` is one of `uniqueLookup`, `rangeScan`, `joinOne`, `joinMany`,
`joinManyAll` (every left through the JoinMany recording loop, no range and no
sort), `multiJoin`, plus the `sort*` shapes of the `core-sort` config.

Which config emits which:

- **core-only** — `ingest.throughput`, `ingest.alloc`, and for every query type
  its `.p50` and `.alloc`.
- **full-sim / full-real** — `ingest.throughput` plus `query.multiJoin.p50`,
  `.p99`, `.p999` (the tail of the heaviest query shape under a live ingest ring).

Note on `query.<type>.p50` across configs (same id, different statistic): for
**core-only** (BDN) the `.p50` value carries **BenchmarkDotNet's Mean** as a stable
per-op proxy — BDN does not emit a true percentile. The harness
`query.multiJoin.p50` / `.p99` / `.p999` are **true HdrHistogram percentiles**.

## Follow-ups

- **Concurrent read-under-write Phase B + `read.throughput` — implemented** (config
  `concurrent`). `ScenarioSpec.ReaderThreads` readers run the pooled `multiJoin` in a loop
  while 1 writer applies `ProductInfo`/`Offer` updates at `ScenarioSpec.WriterUpdatesPerSecond`
  over `ScenarioSpec.SteadyStateSeconds`, emitting `read.throughput` (result-rows/s) plus
  contended `query.multiJoin.p50/.p99/.p999` (per-reader histograms merged after join). Runs
  via `run.sh concurrent`; included in `run.sh all`. The single-threaded `QueryMixLatencyTest`
  is retained as the isolated (uncontended) latency signal.

## Tolerance bands

From `perf/thresholds.json`. A metric regresses when it moves against its
"better" direction by more than its band. Longest-prefix wins, but a matching
suffix (`.p999`, `.alloc`) takes precedence over any prefix.

| match | band |
|---|---|
| `ingest.throughput`, `read.throughput` (prefix) | ±10% |
| `query.` (prefix) | ±8% |
| `.p999` (suffix) | ±15% |
| `.alloc` (suffix, and `ingest.alloc`) | ±2% |
| everything else (`default`) | ±8% |

The wider `.p999` band absorbs tail jitter; the tight `.alloc` band catches new
allocations on paths that should stay allocation-stable.

## Baselines and re-blessing

Blessed baselines live in `perf/baseline/<machine-class>.json` (e.g.
`perf/baseline/apple-m4pro-darwin.json`). `perf/BASELINE.md` is a generated,
human-readable rollup of every committed baseline — never hand-edit it.

**After a bless, inspect the `.alloc` rows of the pooled query shapes.** A reading below 24 B (one
object) is the pool re-warm artefact described above, not an allocation; set it back to `0` in the JSON
and regenerate the rollup (`python3 -c "import sys; sys.path.insert(0,'perf'); import compare; compare.write_rollup('perf/baseline')"`)
before committing — otherwise the ±2% gate is armed on noise and the next clean run trips it.

Run with `--bless` to record the current run as the new baseline: it rewrites
`perf/baseline/<machine-class>.json` and regenerates `perf/BASELINE.md`, then
exits 0 without comparing. Bless **intentionally** — only when a metric change
is expected and reviewed (an accepted perf trade-off, a new machine class, or a
deliberate improvement you want to lock in). Never bless to silence a
regression you have not explained.

```bash
perf/run.sh all --machine apple-m4pro-darwin --bless   # re-record all four configs
```

## Machine-class convention

Baselines are per machine class because absolute numbers are not portable across
hardware. The class is the baseline filename stem. When not set explicitly the
harness derives `<cpu-slug>-<os>-<arch>` (e.g. `apple-m4pro-darwin`), but CI and
shared runners pin an explicit, stable class via `PRAGUE_PERF_MACHINE` so the
committed baseline is matched deterministically (CI uses `linux-x64-ci`).

## CI

`.github/workflows/perf-baseline.yml` runs `core + sim` on `linux-x64-ci` per
PR and fails on any regression; it never blesses. The `linux-x64-ci` baseline
must be seeded once by a maintainer running the tripwire on that runner class
with `--bless` and committing `perf/baseline/linux-x64-ci.json`. Until then
`compare.py` reports every metric as `NEW` and the job passes.
