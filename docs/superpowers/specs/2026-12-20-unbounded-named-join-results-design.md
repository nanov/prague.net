# Unbounded, named join results

## Goal

Two changes that lift the join depth to the runtime's limit and make joined rows readable:

1. **Chains up to 15 joins.** The per-level join overloads stop being T4 output in `Prague.Core`; the generator emits
   the ones a project uses, up to the 16-slot row the runtime already supports (today the chain stops at five).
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
(`MaxPositions = 16`). A 17th slot is a compile-time diagnostic.

The limit is kept because it is enough, not because widening it would cost per row: the masks are build-time state.
Keeping it means no nested `TRest` slot, no `Rest` branch in the slot accessors, and every row a user names in a
signature is one flat type. `Left` / `Right` / `Right{N}` keep working, and `JoinResults.tt` needs no change.

Rejected:

- Wrapping each join (`JoinResult<JoinResult<Author, Books>, Profile?>`). One overload per join family would cover
  every depth, but every row type nests from the second join on, which is unreadable wherever a user names the type.
- `ValueTuple`-style nesting past seven slots (`TRest`). Only needed past 16, which nothing asks for.

The overloads stay per arity, since appending a slot is a different type change at each length. They move from T4 into
the generator (next section). The resolvers do not change.

## Generating from usage

An incremental provider finds the join chains in the project and emits only what they use:

- **The syntax filter** is cheap: invocations whose name is a join (`JoinWith…`, `InnerJoinWith…`,
  `CountJoinWith…`, `JoinOne`, `JoinMany`, …). Only those nodes reach the semantic model, which gives the receiver's
  result type and the chain that produced it.
- **Overloads.** Per left cache, the generator emits the join overloads up to the deepest arity found. Core keeps
  levels 0–1, so plain `InMemoryDataCache` joins with no `[DataCache]` type (79 files across Core tests, samples,
  docs and skills) work without the generator.
- **Named slots.** Per distinct row shape found, the generator emits one non-generic extension block (next section).
- **Diagnostics.** A chain the provider could not see (built in another assembly, through a helper) still compiles
  up to Core's levels; past them the user gets a diagnostic naming the missing arity, not an overload-resolution
  error.

The provider has to stay cheap in the IDE: it runs on every edit. Gate: no measurable typing latency on
`Prague.Samples` and a clean-build time within a few percent of today.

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
   (`QueryResults<T>`) takes the plural: `Books`. The plural is a simple rule (`y` → `ies`, `s`/`x`/`ch`/`sh` →
   `es`, else `s`) with an override for irregular words: `[DataCache(PluralName = "People")]`.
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

Positional access stays. The named properties read the same fields, so keeping `Left` / `Right` / `Right{N}` costs
nothing, and named properties need no change at runtime.

Consumers need C# 14. The installation guide already sets `LangVersion` to `latest`.

## Breaking changes

- None to the row types or positional access.
- Count slots change type from `int` to `JoinCount<T>`. Code that reads them as `int` still compiles; `var n = r.Right`
  now holds a `JoinCount<T>`, and an expression-tree or reflection consumer sees the new type.
- `skills/*/SKILL.md` and `docs/llm-readme.txt` are rewritten around named slots in the same PR.

## Performance gates

Nothing here may cost anything per row. Before and after, one category per run, load recorded:

- `FrozenFkJoinBenchmarks` and the `JoinMany` / `JoinOne` / `Inner…` / `Count…` categories, eager, prepared and
  frozen.
- `perf/run.sh` against `perf/baseline/apple-m4pro-darwin.json`, which includes `multiJoin`.
- 0 B per execution stays 0 B (`PreparedGeneratedAllocationTests`, the frozen allocation tests).
- `Prague.Core.dll` size, and the clean-build time and IDE latency of the generator.

## Plan

1. **Spike the provider.** Find join chains, resolve their row shapes, emit named-slot blocks for `Prague.Samples`.
   Measure IDE latency and build time. This is the part that could fail.
2. **Overloads from the generator.** Core keeps levels 0–1; `JoinQueryBuilders.tt` goes. The generator emits deeper
   levels from usage.
3. **Chains past five joins:** tests at 6–15 joins, eager against prepared and frozen, and the 17th-slot
   diagnostic.
4. **Named slots:** names, plurals, the override attribute, numbering, `JoinCount<T>`.
5. **Migration:** samples and docs move to named slots; skills, `llm-readme.txt`, the upgrade guide.

Each step lands with the differential tests (eager against prepared and frozen) and the benchmarks above.

## Open questions

1. **Visibility of the generated blocks.** `internal` avoids two assemblies emitting the same shape into a third, but
   an assembly that reads rows another assembly built sees no names. Probably `internal`, plus generating from member
   accesses on `JoinResult` as well as from join chains.
