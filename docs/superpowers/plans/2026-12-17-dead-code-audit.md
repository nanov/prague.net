# Dead-code and prose audit — task list (2026-12-17)

Source: chisle audit of `nextgen`. Each task: re-verify the claim, apply, build, test.
Perf: generator tasks must leave generated output byte-identical; runtime tasks delete only members with no
callers, so no caller's code changes (benchmark only where a live path is touched).

Status: `todo` · `ok` (verified + applied) · `keep` (claim wrong or not worth it, reason given)

## Code

| # | Task | Status | Notes |
|---|---|---|---|
| C1 | `CacheQueryBuilder.cs:3121–3732` commented-out JoinLevel1..4 extensions | ok | comment-only diff verified; 612 lines |
| C2 | `JoinQueryBuilders.cs:38–369` commented-out builders | ok | comment-only; 336 lines |
| C3 | `ResolverChain.cs:706–858` commented-out inner processors | ok | comment-only; 157 lines |
| C4 | `CacheQueryBuilder.Or.Extensions.cs:96`, `Statistics.cs:57` commented code | ok | comment-only; 11 lines |
| C5 | `[Obsolete] KafkaCachesBackgroundService` + `BackgroundServiceFailed` log + its test + doc mentions | ok | class, its log, 6 tests pinning it; docs + upgrade-page line |
| C6 | Codegen: 9 uncalled private generator methods | ok | 9 methods + 3 helpers they orphaned (`GeneratePredicateBuilder`, `GetSortFieldType`, pre-dead `GetConstructorArgumentValue`); 330 lines; 462 generated files byte-identical |
| C7 | Kafka dump feature (`DataCacheKafkaDumper`, `CreateDump`, managed `Derich` overload) | keep | owner wants the dump feature; revisit later (no tests, docs or restore side yet) |
| C8 | `InMemoryDataCache.TryGetMapWhere` / `EnumerateAllValuesInitMapWhere` + store helpers | ok | 4 internal members, 0 callers |
| C9 | `Internal/AliceInChains.cs` | ok | comment-only file, 0 refs |
| C10 | `Indexing.GetKeysForSources` + `TryGetValuesWithSource` | ok | 2 internal members, 0 callers |
| C11 | Unreferenced internal helpers (ValueSet, ValueDictionary, QueryResults, OrStep, ResolverChain) | ok | GetSingle, TrimCount, UnsafeGetRef, DisposeInPlace, OrStep.ActiveMask/IsFirst, FinalizeResults, IFlippedResolvers (dropped from 2 base lists); FlagFirst stays, still written/read |
| C12 | Dead markers in `IDataCacheEntity.cs` + `QueryDiscriminatorPOC.cs` | ok | 4 public types + QueryDiscriminatorPOC.cs; undocumented |
| C13 | Unused cloners in `Utils/Cloners.cs` | ok | 5 cloners |
| C14 | `QuickLookupCache.GetOrAddRef` / `Snapshot` | ok | `GetOrAddRef` + its test deleted; `Snapshot` KEPT: observation hook of 4 concurrency tests |
| C15 | `Internal/Extensions.TryGetFirstBytes` + NET9 `#if` | ok | class + NET9 #if + unused usings |
| C16 | `SharedMemoryStreamPool` + `RecyclableMemoryStream` package | ok | class + `Microsoft.IO.RecyclableMemoryStream` package |
| C17 | `SortedNoResolver` | ok |  |
| C18 | 3 uncalled `[LoggerMessage]` methods in `KafkaCacheConsumer.cs` | ok | 3 loggers with attributes |
| C19 | `HeadersSerDe.SerializeInt` / `SerializeLong` | keep | deliberate public API: producer side of the numeric header filters (`context/kafka-serde.md`: do not delete) |
| C20 | `IntoJoinKey` / `IntoJoinKeyTrait` | ok | field + trait struct |
| C21 | Stale TODOs in `KafkaCacheProducer.cs`, `KafkaCacheConsumer.cs` | ok | deleted (vague; producer error handler already set). Found: producer initializer forces `CompressionType = Gzip` after `ClientSettings`, overriding a user's `compression.type` — fixed: gzip only when ClientSettings sets no codec |

## Prose

| # | Task | Status | Notes |
|---|---|---|---|
| P1 | README Core Concepts…Concurrency duplicates www (~500 lines) | ok | Core Concepts…HTTP inspection (~540 lines) → one Learn-more list of docs links; Concurrency contract kept |
| P2 | README Architecture/commands/Testing duplicates CLAUDE.md, stale | ok | tree gains DI package + samples; Testing → one line + link |
| P3 | `llm-readme.txt` §13 duplicates skills anti-patterns | keep | llm-readme is the standalone file for assistants without the skills; duplication is its job |
| P4 | Removal-history notes in `context/`, `llm-readme.txt` | ok | 5 history notes trimmed; joins.md keeps the why |
| P5 | CLAUDE.md T4 invariant narrative | ok | + MessagePack invariant now names `OptionsFor<T>()` |
| P6 | CLAUDE.md "Frozen work in flight" row | ok | relabelled as design history |
