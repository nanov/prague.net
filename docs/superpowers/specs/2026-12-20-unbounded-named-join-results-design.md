# Deeper, named join results

## Goal

Two changes that lift the join depth to the runtime's limit and make joined rows readable:

1. **Chains up to 15 joins**, the 16-slot row the runtime already supports (the chain used to stop at five), with a
   setting to generate less.
2. **Named slots.** A joined row is read by table name, not position: `r.Author`, `r.Books`, `r.AuthorProfile`, in
   any join order.

```csharp
foreach (var r in authors.Query().WithCountry("UK").JoinWithBook().JoinWithAuthorProfile().Execute())
    Console.WriteLine($"{r.Author.Name}: {r.Books.Count} books, {r.AuthorProfile?.Bio}");
```

## Today

| Source | Generated | Content | Limit |
|---|---|---|---|
| `JoinQueryBuilders.tt` | 21,855 lines, 2.8 MB | 776 `JoinOne` / `JoinMany` / `Inner…` / `Count…` overloads × filter flavors × level, per-level cloners and sorter chains | `MaxJoins = 5` |
| `JoinResults.tt` | 4,927 lines | `JoinResult<TLeft, T1…T15>`, `IJoinResult` interfaces, a `UnsafeRight{N}Accessor` and processor case per slot | `MaxJoinResults = 15` |
| `CacheGenerator` | per cache | `JoinWith{T}` at every level | `MaxJoinLevels = 5` |
| `JoinChainShape` | runtime | fused / inner positions as `int` bitmasks | `MaxPositions = 16` |

`Prague.Core.dll` is 1.4 MB, most of it the builder overloads. Level-0 joins are hand-written
(`CacheQueryBuilder.*Extensions*.cs`, 6,138 lines).

Why there are levels at all: a join's resolver does not depend on the level, only the result type does. Each
overload exists to turn `JoinResult<TValue, T1>` into `JoinResult<TValue, T1, TRight?>`. C# cannot write "this result
type with one more slot" generically, so T4 spells it out per arity.

Slots are positional end to end. A resolver reads and writes its slot with `TUnsafeGetValAt<T>(index)`, a `switch`
over the arity. The inner processors pick a `UnsafeRight{N}Accessor` with `switch (position)`. Users read `Left`,
`Right`, `Right2`…`Right15`.

## The result shape: flat, up to 16 slots

The row stays what it is: `JoinResult<TLeft, T1>` … `JoinResult<TLeft, T1…T15>`, flat, in Core, the same type in
every assembly. The runtime's limit stays too: 16 slots, the `int` position masks of `JoinChainShape`
(`MaxPositions = 16`). A 16th join does not compile: there is no overload past level 14.

The limit is kept because it is enough, not because widening it would cost per row: the masks are build-time state.
Keeping it means no nested `TRest` slot, no `Rest` branch in the slot accessors, and every row a user names in a
signature is one flat type. `Left` / `Right` / `Right{N}` keep working, and `JoinResults.tt` needs no change.

Rejected:

- Wrapping each join (`JoinResult<JoinResult<Author, Books>, Profile?>`). One overload per join family would cover
  every depth, but every row type nests from the second join on, which is unreadable wherever a user names the type.
- `ValueTuple`-style nesting past seven slots (`TRest`). Only needed past 16, which nothing asks for.

The overloads stay per arity, since appending a slot is a different type change at each length. The resolvers do not
change.

## Join depth: 15 levels, fixed

Done. `MaxJoins` in `T4Constants.ttinclude` is 15, so Core's chained `JoinOne` / `JoinMany` / count overloads reach a
15-join chain, and the generator emits the per-cache `JoinWith{T}` family at 15 levels. The MSBuild property
`PragueMaxJoinLevels` (1..15, default 15; declared in `Prague.Codegen.props`) lowers the generator's depth for a project
that wants less generated code; it cannot raise it past Core.

Measured: `Prague.Core.dll` 1.5 → 3.4 MB (generated source 21,855 → 74,400 lines); the generated source of
`Prague.Generated.Tests` 29 → 49 MB. The join family is nearly all of a cache's generated code: for `Order` in the
samples, 450 of 485 methods (15 per join per level), against 35 `With{Prop}`.

Rejected:

- **Moving the overloads out of Core** into the generator, emitted per project. The point was generating only what is
  used, which matters when there is no limit; with the 16-slot cap, T4 at 15 levels does the same with no new
  machinery. The move would also have needed a hidden public factory per resolver family, since the resolver
  constructors are internal and generated code lives in the consumer's assembly.
- **Per-cache `JoinWith` levels from usage** (emit the levels a project's chains reach, plus one for IntelliSense).
  The chain scan below already knows the depths, but it sees only the project that declares the `[DataCache]` types;
  a query project referencing a model library would lose its deeper levels. Derived indexes avoid this because their
  output is runtime registrations collected by the executable; join levels are compile-time methods.

## Named slots

C# 14 extension members add properties to `JoinResult`, Core's type, from the user's assembly. Verified on this
branch: an extension block on `JoinResult<Author, T2>` gave `r.Author`, and one on
`JoinResult<T1, QueryResults<Book>>` gave `r.Books`, against a real `JoinWithBook()` query.

Because the provider sees each row shape, each block is for one concrete type, with no generic slots. Two blocks
can never both match one row, so no name is ambiguous:

```csharp
// emitted for authors.Query().JoinWithBook().JoinWithAuthor(…) — an author, their books, a co-author
extension(JoinResult<Author, QueryResults<Book>, Author?> r) {
    public Author Author => r.Left;
    public QueryResults<Book> Books => r.Right;
    public Author? Author2 => r.Right2;
}
```

Naming rules:

1. **One-to-one or many.** A `JoinOne` slot (`T?`) takes the singular type name: `Book`. A `JoinMany` slot
   (`QueryResults<T>`) takes the plural: `Books`. The plural is English (`EnglishPlural`): spelling rules plus the short list of
   words they get wrong, applied to the last word of the name (`SalesPerson` → `SalesPeople`, `BillOfLading` →
   `BillsOfLading`). A name already plural or without a plural stays (`OrderDetails`, `News`, `Metadata`). No override, by
   decision. Rejected: a fixed suffix (`BookRows`), and a library, whose DLL would ship in the analyzer package and
   whose updates could rename properties.
2. **Clashes.** If a name is still taken, later slots get `2`, `3`, … in slot order: `Author`, `Author2`. The root row
   counts as the first.
3. **Count slots** are `JoinCount<T>`, where `T` is the counted table: `r.BookCount`. A plain `int` slot has no type
   to name it after, and two count joins (books, awards) would give one row type, `JoinResult<Author, int>`, that no
   single block can name both ways. `T` only names the slot; the value is always an `int`.

`JoinCount<T>` is a `readonly struct` with one `int` field, so it has the layout of an `int`:

- The count resolvers keep writing an `int`: the slot is reinterpreted (`Unsafe.As<int, JoinCount<T>>`), as slots
  are today, and the inner-count prune keeps reading one.
- An implicit conversion to `int` keeps `int n = r.Right`, arithmetic and comparisons compiling. `ToString` prints
  the number.
- `Equals(object)` accepts a boxed `int`, so `Assert.That(r.Right, Is.EqualTo(3))` keeps passing.
- Zero cost is to be shown, not assumed: the `Count…` benchmark categories before and after, and the JIT output of
  the count fill, which should match the `int` version.
- Measured (`Fk_OneToManyReverse_Count`, `7e93550` against `81ca3f8`, three interleaved rounds, load 7–19): eager
  22.47 / 22.45 / 22.41 µs before, 22.06 / 25.44 / 22.40 µs after; frozen 21.52 / 21.59 / 21.62 µs before,
  21.61 / 21.25 / 24.23 µs after. Medians equal (frozen 21.59 / 21.61, eager 22.45 / 22.40); the one slow round on
  each side came under load. 0 B either way.

Positional access stays. The named properties read the same fields, so keeping `Left` / `Right` / `Right{N}` costs
nothing, and named properties need no change at runtime.

Consumers need C# 14. The installation guide already sets `LangVersion` to `latest`.

## Breaking changes

- None to positional access, and none to row types without a count slot.
- Count slots change type from `int` to `JoinCount<T>` (done). Code that reads them as `int` still compiles, and NUnit's
  `Is.EqualTo(3)` and tuple comparisons still pass. Code that spells the row type breaks:
  `QueryResults<JoinResult<Author, int>>`, an `IComparer<JoinResult<Order, int>>`, a `FrozenQuery<int, JoinResult<…,
  int>>` field, a method group whose parameter is the old row. Write `JoinCount<Book>`, or make the helper generic over
  the counted type. `var n = r.Right` now holds a `JoinCount<T>`, and an expression-tree or reflection consumer sees
  the new type. System.Text.Json writes it as the number (a converter ships with it); MessagePack has no formatter, so
  a consumer that serializes join rows with it needs one. In this repo: 7 test and benchmark files, all mechanical.
- `skills/prague-queries/SKILL.md`, `docs/llm-readme.txt` and the docs site state the 15-join limit and the named
  slots.

## Performance gates

Nothing here may cost anything per row. Before and after, one category per run, load recorded:

- `FrozenFkJoinBenchmarks` and the `JoinMany` / `JoinOne` / `Inner…` / `Count…` categories, eager, prepared and
  frozen.
- `perf/run.sh` against `perf/baseline/apple-m4pro-darwin.json`, which includes `multiJoin`.
- 0 B per execution stays 0 B (`PreparedGeneratedAllocationTests`, the frozen allocation tests).
- `Prague.Core.dll` size, and the clean-build time and IDE latency of the generator.

## Spike results

`src/Prague.Codegen/CacheGenerator.NamedSlots.cs` (uncommitted spike): a syntax provider over `JoinWith{T}` calls
walks each chain to its root cache (reusing the derived-index tracing), rebuilds the row from the foreign keys, and
emits one `extension(in JoinResult<…> row)` block per row type into an internal class in the global namespace.

- **It works.** `Prague.Samples`: 12 row shapes, including `JoinResult<Order, Customer?, QueryResults<OrderLine>,
  Shipment?>`. A probe read `r.Order`, `r.Customer`, `r.Shipment`, `r.Orders` and `r.OrderCount` from real queries,
  including a chain split through a `var` local, and passed. `Prague.Generated.Tests`: 41 shapes from 451 join calls;
  a category joined to its parent gets `FknCategory` and `FknCategory2`.
- **Cost per edit.** Driver with step tracking over `Prague.Generated.Tests`' own sources, load 16: the chain scan is
  15 ms on a full run over 359 traced calls, and a median 15 ms (max 56) per edit in a file full of joins. Full
  compile with `ReportAnalyzer`: no difference beyond the noise (7.1–8.1 s with, 7.8–9.9 s without, same load).
- **Nested joins** are covered: the scan walks a callback that joins (`JoinWithBook(b => b.JoinWithBookReview())`),
  encodes its chain in brackets after the join, and builds and names the inner row too, so `r.Books[0].BookReviews`
  reads. `NamedJoinSlotsTests` pins chains, join order, counts, a `var` local, a frozen prepared query, nested joins at
  levels 0 and 1, and a self-join's numbering.
- **Not covered yet:** low-level `JoinOne` / `JoinMany`, a builder received as a parameter. `JoinCount<T>` has since
  landed, and so have reverse joins over caches from another project: the call binds, and its return type names the
  documents on both sides.
- **Bug found, since fixed:** narrowing inside a nested join's callback was dropped.
  `JoinWithBook(b => b.WithId(101).JoinWithBookReview())` returned every book: `JoinManyNestedResolver` seeded the
  inner plan with the union of the parents' children through `UnsafeSeedCandidates`, which overwrote the callback's
  candidate set instead of intersecting with it, and the overwritten set was never released. Now it intersects and
  returns the callback's set; a callback narrowed to nothing no longer crashes the scatter. The resolver now keeps the
  callback and runs it per execution, so on a prepared or frozen query the narrowing reads the cache as it is at
  execution, not at Build, and each execution owns the set it rents. `NestedFkSugarTests` cover it, eager, pooled,
  `Build()` and `BuildFrozen()`, with a set past inline storage executed repeatedly.
- **Found on the way:** the same harness spends about 4 s per edit in the existing generator on that project. Body
  edits should leave it cached; the likely cause is the `Location` carried by the derived-index and clock-read sites,
  which changes whenever text above them moves. Worth its own look.

## Copies in the join path

Found while here (read-only review, not measured yet); ranked by per-row cost. Sizes: a reference slot is 8 B, a
`QueryResults<T>` slot 88 B, so a 15-slot row with three `JoinMany`s is about 368 B, and every row move scales with it.

1. **Sort compares rows by value** (`StableSort.cs:246`, `Resolvers.cs:84,97`), and a sorter partway down a chain
   builds two prefix rows per compare for the user's `IComparer` (certain when it is a class). Fix: an internal
   `Compare(in T, in T)`. Done (`671eda6`): `Deep8_Sorted` 510 → 446 µs (−13%). The prefix row a join-prefix
   comparer takes by value stays: the user's `IComparer<JoinResult<…>>` signature asks for it.
2. **Every inner join after the first compacts the rows** (`ValueDictionary.Filter`, `ValueDictionary.cs:194`):
   moves the survivors and rehashes every key; k inner joins, k − 1 passes. Only the frozen pipeline filters this
   way (`Prune…Slots`); the eager chain prunes elsewhere. Measured, not worth it at 1k rows: returning early when a
   pass drops nothing left `Deep8_Inner` unchanged, eager 278–281 against 273–280 µs and frozen 163–176 µs on both
   sides (load 6–18). Dropped; revisit only with a benchmark where the passes show.
3. **Sort permute** moves each row twice through an n-row rented buffer (`StableSort.cs:305`). Fix: cycle-following
   permute in place. Done for the keyed (joined) sort: `WideRowSortBenchmarks` (~250 B rows, int key) 32.1 / 36.2 /
   30.5 → 29.9 / 30.3 / 24.2 µs at 1k rows and 641 / 796 / 663 → 611 / 725 / 461 µs at 10k, faster in every
   interleaved round; load 12–70, so the size is loose. Too small to separate from noise on `Deep8_Sorted` (median
   507 → 490 µs over seven rounds).
4. **Nested scatter** copies inner rows out and in (`JoinManyResolver.cs:843,858`). Fix: `ContainsKey`, `ref readonly`
   reads. Measured flat: `NestedJoinBenchmarks` 109–114 µs on both sides, execute and pooled, same bytes (load 8–30).
   Dropped; the inner rows there are small.
What the measurements say about the rest: items 5–7 copy a few KB per execution (about 45 KB at most, the eager
15-join build), next to 400–500 µs for a deep chain. A profile of `Deep15` should pick the next target, not this list.

5. **A filtered join's builder through `Func<TBuilder, TBuilder>`** carries an inline pair set of about 1–1.4 KB, copied
   in and out per execution. Fix: keep the pair set out of line.
6. **Building an eager chain copies the left query per level**: O(k²), about 30–45 KB at 15 joins.
7. **The frozen executor copies the resolver chain per execution** (`PipelineJoinedExecutor.cs:152`); needed while
   resolvers hold per-execution state.

Two more that matter once chains pass five joins: `QueryResultsDisposer.InlineCapacity = 2` (`QueryResults.cs:609`)
allocates on every execution of a pooled chain with more than two `JoinMany`s, and no benchmark goes past three joins.
An 8- and a 15-join category, eager, frozen and sorted, comes before any of these fixes.

## Plan

1. **Named slots, from the chain scan.** Done (`8f7b063`), nested joins included.
2. **15 levels and `PragueMaxJoinLevels`.** Done. `DeepJoinChainTests` run a 15-join chain (one-to-one, many and
   count, five times each) eager, pooled, `Build()` and `BuildFrozen()`; `MaxJoinLevelsSettingTests` pin the setting.
3. **Named slots, rest:** `JoinCount<T>` (done). Low-level `JoinOne` / `JoinMany` chains stay positional, by decision.
4. **Migration:** done. Samples and docs read named slots; the upgrade guide covers `JoinCount<T>`.
5. **Copies in the join path**, after an 8- and a 15-join benchmark category.

Each step lands with the differential tests (eager against prepared and frozen) and the benchmarks above.

## Open questions

1. **Visibility of the generated blocks.** `internal` avoids two assemblies emitting the same shape into a third, but
   an assembly that reads rows another assembly built sees no names. Probably `internal`, plus generating from member
   accesses on `JoinResult` as well as from join chains.
