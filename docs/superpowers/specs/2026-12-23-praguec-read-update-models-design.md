# praguec-generated caches with read and update models

Status: proposed 2026-12-23; the Prague library side and `[PragueCacheSource]` implemented 2026-12-24. Spans three repos: `praguedb/praguec` (generator),
`praguedb/prague.tools.net` (MSBuild package) and this one (runtime, Roslyn generator).

## Goal

1. A row read from a cache cannot be changed, at any depth. This is a property of its type.
2. A service that writes a table gets a separate mutable type to build the next version of a row.
3. `[DataCache]` keeps today's behaviour, unchanged. It is the compatibility layer. The new rules apply only to caches
   declared with the new attributes, so they can be strict from the first release.
4. praguec generates most of what `Prague.Codegen` generates today, once it can generate all of it.

## Today

- `[PragueReadOnly]` removes the cache's public write and produce methods. The rows stay mutable: `Query()`, `TryGet`
  and joins return the instance the cache holds.
- praguec writes the C# types (`{ get; set; }`, `List<T>`) with `[DataCache]` attributes. `Prague.Codegen` then writes the
  cache, `Clone`, `CacheEquals` and the Kafka enricher from them.
- praguec already marks a cache `[PragueReadOnly]` when a client consumes it and no client of the run produces it.
- praguec's language has no inheritance. Unions cover the polymorphic cases.

## Two families

| | `[DataCache]` | `[PragueCacheSource]` in C#, `[PragueCache]` from praguec |
|---|---|---|
| Rows | mutable, as today | immutable at any depth; a mutable row type is a compile error |
| Collections | `List<T>`, `T[]`, as today | `PragueList<T>`, `PragueArray<T>` |
| Editing a row | `Clone()`, `ExecuteCloned()`, `ExecutePooledCloned()` | `ToUpdate()`, then pass the update to `AddOrUpdate`; no `Clone`, no `Cloned` terminals |
| No writes | `[PragueReadOnly]` | `Producible = false` |
| Changes from here on | fixes only | all new work |

**A warning points `[DataCache]` users to the new family.** It ships in the release that brings `[PragueCacheSource]`, step 3 or 4 for
C#, not before: there has to be something to migrate to. One warning per type, on the attribute, naming the replacement
(`[PragueCacheSource]`, or a `.prague` file). `Prague.Codegen` reports it under its own ID, CACHE070, so a project that builds with
warnings as errors can silence this one and no other obsolete warning. Rows and queries of a `[DataCache]` type get no other new diagnostic.

```csharp
[PragueCacheSource(Producible = false)]
public sealed partial class Order {
    [PragueCacheKey] public long Id { get; init; }
    public PragueList<Line> Lines { get; init; }
}
```

`Producible` is true by default. False removes the cache's public write and produce methods, as `[PragueReadOnly]` does, and
the update types with them.

`orders.Query().WithId([1, 2])` does not compile for `[DataCache]`: the span and `List<T>` overloads are ambiguous (CS0121). The new
family gives the `List<T>` overload `[OverloadResolutionPriority(-1)]` and the `IReadOnlyCollection<T>` one -2.

Derived indexes are on by default for both new attributes: a cache gets the indexes its queries use. An explicit index
attribute still works, and its member gets no derived one. `[DataCache]` keeps `DeriveIndexes = false` as its default.

**Kept apart, so the old one can be deleted.** `[DataCache]` stays for a version or two, until everything has migrated. Until then:

- Its joins are not reworked. They get bug fixes only, and whatever speed the shared engine gains.
- The new family never calls code that exists only for `[DataCache]`. In joins the two share the engine, the first-join methods and
  the one-join `JoinResult`. The per-level join methods (`JoinQueryBuilders.tt`) and the longer `JoinResult` types belong to
  `[DataCache]`.
- In `Prague.Codegen` the new family gets its own files. An `if (newFamily)` inside an existing `[DataCache]` emitter is the sign that
  a new file is due; helpers that both need move to a shared one.
- Removing `[DataCache]` then means deleting files, templates and tests, not untangling them.

## The generated types

```protop
table Order {
  key int64 id = 1;
  decimal total = 2;
  list<Line> lines = 3;
}
record Line { string sku = 1; }
```

### Read model

This is what praguec emits for every class and union, and what a user writes for a `[PragueCacheSource]` type.

```csharp
public sealed partial class Order {
    private string _name = "";
    public long Id { get; init; }
    public string Name { get => _name; init => _name = value ?? ""; }
    public PragueList<Line> Lines { get; init; }
}
```

- Properties are `init`. A member with a non-null default uses an explicit field, so a nil or missing wire slot still
  reads as that default. An auto-property initializer does not survive: MessagePack assigns null to an `init` member
  whose slot is missing (MsgPack017).
- A `[default(...)]` on a value-type member cannot be restored in the accessor, because a missing slot and a written zero
  look the same there. For a row with such a default praguec writes the MessagePack formatter, which knows which slots
  were present. Other rows keep MessagePack's own.
- Enrichment and metadata write to the private fields from generated code inside the type.
- `list<T>` is `PragueList<T>` and `bytes` is `PragueArray<byte>`. Neither lets a caller write an element.
- An `alias` setter becomes `init`. A union's `Kind` and arms become `init`.
- A `struct` keeps its setters: a getter returns a copy. Its lists are `PragueList<T>` too.
- The rule applies to every type, produced or not, so a record shared by a written table and a read-only view has one
  form.

There is no `Clone()`. A row that cannot change needs no copy to be read.

### Update model: producible caches

```csharp
public sealed class OrderUpdate : Order {
    private PragueListUpdate<LineUpdate>? _openLines;
    public new decimal Total { get; set; }          // Order's own field, no check
    public new PaymentUpdate? Payment { get; set; }   // PaymentUpdate : Payment
    public new PragueListUpdate<LineUpdate> Lines { get; set; }   // LineUpdate : Line; built on first access
}

var u = row.ToUpdate();           // one object: an OrderUpdate with the row's values
u.Total = 99;
u.Lines[0].Sku = "new";
orders.AddOrUpdateAndProduce(u);  // stores u itself; from here on it belongs to the cache
```

- Emitted for each producible cache and every type reachable from it, by Roslyn for a `[PragueCacheSource]` type and by praguec
  for its own. `Producible = false` has none.
- An edit of simple members allocates one object, the next version of the row, and the write allocates nothing. The cache
  stores the `OrderUpdate`; readers see it as an `Order`.
- Nothing is locked at run time: a check would cost every setter. After the write the caller must not touch `u`, because it is
  now the cached row. That is today's rule for an object passed to `AddOrUpdate`. To edit again, call `ToUpdate()` on
  the current row.
- Readers get an `Order` and have no setter. Only the code that wrote the row, or a cast to `OrderUpdate`, can break the rule.
  An analyzer can report both at compile time, for a local variable used after the write and for the cast, at no run-time
  cost. Proposed for step 4.
- Members are hidden with `new`, not virtual, so reading an `Order` stays a field read.
- Nested rows and lists are shared with the original until they are opened. Opening `u.Payment` copies that one object.
  Opening `u.Lines` builds a `PragueListUpdate<LineUpdate>` with a copy of each line.
- The rule is copy once, on `ToUpdate()` or on opening. `PragueListUpdate<T>` is an editable list in Prague.Primitives, and the
  write takes its array for the row, which a `List<T>` does not allow. The array is copied again only to trim spare slots,
  after an add or a remove.
- `PragueListUpdate<T>` implements `IList<T>` and supports collection expressions. It cannot be passed as a `List<T>`.
- Until the write, an open list is visible only through `OrderUpdate`: the same object read as an `Order` still shows the
  old list.
- A producible `Order` is not `sealed`. A read-only one is. A user cannot derive from a `[PragueCacheSource]` row by hand
  unless the subclass is a declared part of the model.
- A generated type writes its base's fields. For a hand-written `[PragueCacheSource]` type the setters call the base's `init`
  setters through `UnsafeAccessor`.

**On-write callbacks.** Services set a row's version in the `AddOrUpdate` callback, so the update model keeps it:

```csharp
orders.AddOrUpdate(u, static (next, current) => next.Version = (current?.Version ?? 0) + 1);
```

- `next` is the `OrderUpdate` being written. `current` is the stored row as an `Order`, or null on an add. The four overloads of
  today have a counterpart each, and `AddOrUpdateAndProduce` too.
- The contract does not change: under the store lock, at most once, after the equality check and only when the row is
  written. A changed key throws and nothing is written.
- The store needs no new method. The generated overload calls the store's state form with a static lambda that casts the row to
  `OrderUpdate`. The store passes back the object it was given, so the cast cannot fail, and nothing is allocated.
- Arrays of opened lists are taken twice: before the write, because the equality check reads them through `Order`, and
  again in that lambda after the callback, before indexes and readers see the row. The second time costs a check per list
  unless the callback changed one.
- Producing happens after the write returns, as today, so the message carries what the callback set.

To check while building it:

- Storing an `OrderUpdate` into an `Order[]` misses the runtime's exact-type fast path. In an earlier spike 100,000 stores took
  about 304 µs against 177 µs, and 100 µs unchecked. `QueryResults` needs the unchecked store.
- `CacheEquals` and MessagePack must treat an `OrderUpdate` as an `Order`: equal by value, and the same bytes.
- `cache.Cache` writes to the raw store. It must take the arrays of opened lists too.

### `PragueList<T>` and `PragueArray<T>` in Prague.Primitives

`Prague.Primitives` is a new package between the attributes and Core:

```
Prague.Attributes  <-  Prague.Primitives  <-  Prague.Core  <-  Prague.Kafka, ...
```

It has no dependency besides `Prague.Attributes`. Every cache project gets it through Core, and a project with only types
references it without the engine. It holds:

- the read collections, and later ones (a map, a set);
- the contracts a cached type implements, moved from Core: `ICacheEquatable<T>`, `IDataCacheItem<TKey, TValue>`,
  `IPragueMetadataSettable` and `PersistenceInfo`.

The namespace is `Prague.Core`, as in `Prague.Attributes`, so moving the contracts changes no source file. praguec refers to
these types and never emits its own copy: two assemblies must agree on one `PragueList<T>`.

Each read collection has one mutable counterpart, which the update model uses:

| Schema | Read model | Update model | `ToUpdate` | On write |
|---|---|---|---|---|
| `list<T>` | `PragueList<T>` | `PragueListUpdate<T>` | shared until opened, then one copy | takes the array; trims it if it has spare slots |
| `bytes` | `PragueArray<byte>` | `byte[]` | shared until opened, then one copy | takes the array |

When `T` is itself a generated type, the elements are converted too: `PragueList<Line>` becomes `PragueListUpdate<LineUpdate>`.

```csharp
public readonly struct PragueList<T>  : IReadOnlyList<T>   // one T[] field, 8 bytes
public readonly struct PragueArray<T> : IReadOnlyList<T>   // one T[] field, 8 bytes
```

Both hold an array. `PragueList<T>` could hold a `List<T>` and save the copy on write, but every read would go through
one more object, and whoever kept the list could still change the row.

`default` is empty. The struct's own indexer, `Count` and span enumerator are called directly; the interface is there for
LINQ and existing parameters, and using it boxes. Wrapping an array without a copy goes through `PragueCollectionsMarshal`,
not a public constructor.

The timings below are for `PragueList<T>`; `PragueArray<T>` has the same layout and was not measured separately.

Per 8-item list, best of 15 runs, net10, machine at load 26, so read the ratios and not the absolute values:

| | default | PGO off | allocated |
|---|---|---|---|
| `List<T>` `foreach` | 6.0 ns | 6.6 ns | not measured |
| `IReadOnlyList<T>` `foreach` | 37.1 ns | 106.7 ns | 40 B |
| `IReadOnlyList<T>` index loop | 7.1 ns | 27.9 ns | not measured |
| `PragueList<T>` `foreach` | 3.6 ns | 3.7 ns | 0 B |

With its own formatter it wrote the same bytes as `List<T>` and read nil and missing slots as empty, under MessagePack
3's standard and typeless/contractless resolvers. Prague's 4.0 preview is untested.

A matching map struct over `Dictionary<K, V>` was tried. It gains little over `IReadOnlyDictionary` for lookups
(3.3 against 3.4 ns), and praguec's `map<K, V>` is not implemented. Add it with `map`.

## Which repository does what

Work goes to the layer that has the information it needs:

| Layer | Knows | Does |
|---|---|---|
| praguec | the schema | everything the schema alone decides: types, update types, caches, joins, client registration |
| Prague.Tools (`praguedb/prague.tools.net`) | the project being built | runs praguec, fetches schemas, checks package versions, sets build options |
| Prague libraries (this repository) | neither | the engine, and all code that is the same for every cache |
| `Prague.Codegen` (this repository) | the C# source | caches declared in C#, and what depends on C# call sites: derived index use, join result names, query checks |

- Code that does not differ between caches goes in a library and is not emitted. Both generators then write thin code over
  the same calls, and a fix ships in one package.
- praguec stays free of .NET project knowledge. It is told its target (`--lang`) and never looks at packages.
- Prague.Tools picks the target from the Prague version NuGet resolved, which it already reads for PRAGUETOOLS013 and 014:
  `cs-prague1` for Prague 1, `cs` below it. It also sets the `NoWarn` entries praguec's output needs. Its analyzer
  covers only clients against hand-written registration (PRAGUETOOLS101 and 102).
- The later schema export splits the same way: `Prague.Codegen` reads the C# types, Prague.Tools writes the file and
  runs the migration command, and praguec checks the result.
- Tests sit with the layer they cover. praguec compares its output with Roslyn's. Prague.Tools builds sample projects
  against the packages of all three, which is the end-to-end check.

## Who generates what

For caches declared in a `.prague` schema:

| Output | Now | After |
|---|---|---|
| Types, enums, unions, client registration | praguec | praguec |
| Update types, `ToUpdate`, writes from an update | none | praguec |
| `CacheEquals`, hash, metadata, enricher | Roslyn | praguec |
| `Clone` | Roslyn | nobody: these types have none |
| `XxxCache`, indexes, `WithX`, `Prepare`, joins, `AddXxxCache`, query-string parser, JSON | Roslyn | praguec |
| Named join slots | Roslyn | Roslyn |
| Derived index use (`PragueIndexUse`) and registration | Roslyn | Roslyn |
| CACHE058 (clock read in a prepared query) | Roslyn | Roslyn |
| Everything, for types written in C# (`[DataCache]`, `[PragueCacheSource]`) | Roslyn | Roslyn |

The three that stay read the consumer's own C# call sites, which praguec never sees. praguec's output is ordinary source
on disk, so these generators can see the caches it declares.

Named slots must work over both kinds of cache.

praguec writes a join only between caches that one `client` consumes. A foreign key between a C# cache and a praguec cache
is an error with a clear message: joins do not cross the two kinds.

## `Clone` stays with `[DataCache]`

Nothing in Core, Prague.Kafka or Prague.Api calls `Clone` except the code behind the `Cloned` terminals. Elsewhere
`ICacheClonable<T>` is only a constraint. So the engine can serve both families:

- The constraint moves from the cache, index and query types to the eager `Cloned` terminals, which are extension methods.
  A new-family row does not implement `ICacheClonable<T>`, so `Query()…ExecuteCloned()` does not compile for it.
- On prepared and frozen queries `ExecuteCloned` is a member of the query type and stays one: as an extension method it would
  stop generic code over `PreparedQuery<TArgs, TResult>` from compiling. For a new-family row it returns the shared rows,
  which is safe because they cannot change.
- In a join, a new-family right row is shared and a `[DataCache]` right row is copied.

The `clone` parameters inside the resolvers and executors stay while `[DataCache]` does, and go with it. A constraint does not
run, so queries should cost the same; the production shapes are measured before and after.

## The new family in C#

- **CACHE059, an error.** It reports each member through which a row could be changed: a public `set`, a public mutable field,
  or a mutable collection (`List<T>`, `T[]`, `Dictionary`, `HashSet`). It follows nested types, collection elements and known
  subclasses, and names the path:

  ```
  CACHE059: Order is a PragueCacheSource, but Order.Payment -> Card.Last4 has a public setter. Use init.
  ```

  A row type shared with a `[DataCache]` cache has to satisfy it too.
- **Collections.** `CacheEquals`, hashing, collection indexes and foreign keys work over `PragueList<T>` and `PragueArray<T>`.
- **`init` members with `[PragueCacheHeader]` or `[PragueCacheFromTimestamp]`.** The enricher assigns the property, which does
  not compile for `init`. It uses `UnsafeAccessor` for those.

## Rules between the two generators

1. **No double generation.** praguec switches in one release, from writing `[DataCache]` types for Roslyn to writing the types
   and the whole cache. From then on its types carry `[PragueCache]` and not `[PragueCacheSource]`, so `Prague.Codegen` generates nothing
   from them and still reads them as caches, for named slots and as join targets. No part-by-part split exists.
2. **Version check.** Today praguec's output needs only attributes. Generated caches will call Core members that change
   between versions, and Prague.Tools ships praguec on its own version. Core exposes a marker type per generated-surface
   version, and every emitted cache names the one it was written for. A mismatch is then one compile error on that name.
3. **Indexes on hand-written members.** A computed member in a hand-written partial may carry `[PragueCacheIndex]`. praguec
   cannot see it. See open question 2.

## Steps

praguec's work (step 5) runs in parallel with steps 2 to 4, in its own repository, as a new target: `--lang cs-prague1`. The
existing `--lang cs` stays as it is and goes through Roslyn as `[DataCache]` types.

1. **Prague.Primitives:** the package, the moved contracts, `PragueList<T>`, `PragueArray<T>` and
   `PragueCollectionsMarshal`. **Prague.Kafka:** the formatters.
2. **Core:** move the `ICacheClonable<T>` constraint to the `Cloned` terminals.
3. **Attributes and Roslyn, read side:** the new attributes, CACHE059, the read collections, `Producible = false`. Read-only
   caches written in C# are complete here. Read-only `[DataCache]` types get the CACHE070 warning.
4. **Roslyn, update side:** `XxxUpdate`, `ToUpdate` and writes that take an update, for producible caches. All `[DataCache]` types get
   the warning.
5. **praguec, in one release:** read models, update models, equality, metadata, enricher, `XxxCache`, indexes, query surface,
   joins, Kafka registration and the version marker. It is built and tested piece by piece against Roslyn's output, and
   released when all of it matches.
6. **After praguec:** praguec becomes the main path in the docs; `[DataCache]` moves to
   a legacy section.

`skills/` and `docs/llm-readme.txt` change in the same PR as each step that changes public surface.

Steps 1 to 4 break no `[DataCache]` user. Step 5 breaks producers of praguec types: code that assigns to an `Order` moves to an object initializer
or `ToUpdate()`. Read-only praguec caches get immutable rows at step 5, not before.

## The attributes say what they do

The names are working names.

| Attribute | Who writes it | Meaning |
|---|---|---|
| `[PragueCacheSource]` | the user, on a C# type | Generate a new-family cache from this type. |
| `[PragueCache]` | praguec, on its output | This type is a new-family cache. Generates nothing; analyzers, joins from other caches and checks read it. |
| `[DataCache]` | the user | Generate a cache as today. |

- `[PragueCacheSource]` and `[PragueCache]` take `Producible`. `[PragueCache]` can also carry the generated-surface version,
  which gives the version check a place an analyzer can read.
- praguec puts `[PragueGeneratedJoin(typeof(OrderCache), "CustomerId", PragueRelation.ManyToOne)]` on each join method it writes, with
  `Reverse = true` when the query starts at the target. `Prague.Codegen` sees the queries but not the schema, so this is how it learns
  which key a join uses (derived indexes) and whether a slot holds one row or many (names). Users never write it.
- Parts that depend on C# call sites, such as named join slots and derived indexes, run for all three.
- `[PragueCache]` goes on the cache class. Built: the attribute, derived indexes and slot names for praguec's caches. A table
  joined twice is numbered in join order (`r.User`, `r.User2`), as for `[DataCache]`; a row type that
  carries the link (`Joined<TPrevious, TSlot, TLink>`) is named by it (`r.Buyer`, `r.Seller`). `[PragueCacheSource]`
  output does this; praguec's can adopt it.
- One row or many: a join returns one row when the field it looks up on the other side is unique (the key, or `[unique]`),
  else a list. `[index(many)]` in a view gives the list back. A `[unique]` value held by two rows gives the last one written,
  and the index counts it (`LiveOverwrites`, `prague.kafka.cache.index.overwrites`).
- The member attributes get new names for the new family: `[PragueCacheKey]`, `[PragueCacheIndex]`, and so on. A type uses one
  family's attributes; mixing them is an error.
- `[DataCache]` gets the CACHE070 migration warning (see "Two families"), not `[Obsolete]`.
- Moving a cache from `[DataCache]` to `[PragueCacheSource]` is a rework of its row types, not a rename.

## Later: writing into the resident row

Not part of these steps. The write copies the update's values into the object the cache already holds, instead of replacing it.
The row keeps its identity, the update object can be reused for the next edit, and an edit of simple members allocates
nothing.

What it has to solve, because readers take no lock and hold the cache's own instances:

- **Mixed rows.** A reader on another thread can see some members from before the write and some from after. A `decimal`
  or a `Guid` is wider than one machine write, so even a single member can be half old and half new.
- **Rows that change after a query.** A result, sorted or filtered on the old values, shows the new ones.
- **The old row.** Index maintenance, `CacheEquals` and change handlers compare the old row with the new. They have to run
  before the copy, and a handler that keeps `oldValue` no longer has it.

It is safe as it stands where reads and writes never overlap, for example a cache read and written on one thread. So it is
an opt-in per cache unless a rule for readers is added.

`ToUpdate()` is generated as "get an object, then copy the row into it". The same copy, in the other direction, is what
this needs.

## One join method for every depth

Each join method was written 15 times because `JoinResult<A, B>` becomes `JoinResult<A, B, C>`, and C# cannot express "one more
slot" in one method. A linked row can. The first join gives `JoinResult<Order, Customer?>`, each later one wraps the row so far:
`Joined<JoinResult<Order, Customer?>, QueryResults<OrderLine>>`. `[DataCache]` keeps the flat row.

**Core side, built.** `Joined<TPrevious, TSlot>` and `PragueJoins.BeforeJoin` / `AfterJoin`. The resolver chain was generic in what
came before already; only the row type tied a join to a depth. So a generated join calls Core's existing first-join method:

```csharp
var before = builder.BeforeJoin();                 // the same query, typed as if it had not joined yet
return before.JoinOne(...).AfterJoin(builder);     // the real row type, plus the new slot
```

Each link gets two methods, one for the first join and one for every later join, and there is no limit of 15. Core needs no join
methods of its own for it. The 74,476 generated lines stay for `[DataCache]` and go with it.

**Cost.** The first prototype took 4 times as long at 8 joins: the engine asked the row for its slot on every row, and a linked row
answers by walking its links. The engine now asks once per execution and adds the byte offset to each row (`SlotOffset`), which
also replaced 15 generated accessors with one. Per execution over 1,000 orders, the engine before this change against the linked
row on the engine after it, two runs each on a busy machine:

| Joins | Instructions before | Linked | Best cycles before | Linked |
|---|---|---|---|---|
| 2, frozen | 964-985k | 929-945k | 275-285k | 260-264k |
| 8, frozen | 2,887-2,947k | 2,833-2,889k | 873-940k | 842-848k |
| 15, frozen | 4,968-5,055k | 4,920-5,012k | 1,557-1,648k | 1,473-1,571k |
| 8, `Query()` | 4,009-4,057k | 3,891-3,935k | 1,246-1,289k | 1,053-1,060k |

The flat row gains from the same change and stays 0-7% ahead of the linked one in instructions. Row sizes are equal and nothing is
allocated. The machine code of the foreign-key fill is the same, instruction for instruction.

**Names, to do** in `CacheGenerator.NamedSlots.cs`. Users read rows by name and should never need the type:

- A slot is named after its link: `BuyerId` and `SellerId`, both to `Customer`, give `r.Buyer` and `r.Seller`. `Joined` does not hold
  the link yet. Where two links go to one table it has to, or both rows are one type and `r.Seller` compiles on a row that holds the
  buyer.
- The same link joined twice is numbered, `r.Payments` and `r.Payments2`. Deconstruction gives a query its own names.

**Option for later.** The `JoinWithX` chain needs no declared types. For a result that is passed around, a `partial struct` with
`[PragueRow]` (working name) can name the slots, reached with `.As<OrderPage>()`.

## Later: a schema from C#

Not part of these steps. Each topic has one source, and which one differs per topic, also within one project:

| Situation | Source | `.prague` file |
|---|---|---|
| Only C# services use the topic | C# | none |
| A C# team owns it, other languages read it | C# | written by the build, when the type is marked for export |
| The schema is shared, or another language owns it | `.prague` | written by hand; praguec generates the C# |

The second row is what this section adds:

1. The user writes a `[PragueCacheSource]` type. The Roslyn generator writes its cache, as in step 3.
2. For types marked for export, the build also writes a `.prague` file. A source generator cannot write files, so it puts the schema
   text into the assembly and a build step in the package saves it.
3. A Go or Rust service runs praguec on that file and gets its types and cache.

- **Portable or not.** A schema cannot say everything C# can: no inheritance (unions instead), no `map` yet, no computed members,
  no hand-written key types. A type that is exported and uses one of these gets a diagnostic on the member. Types that are
  not exported are not checked.
- **Same bytes.** The schema has to describe what the C# type really writes: field numbers from `[PragueField(n)]`, Prague's own
  `DateTime` encoding, full-width integer keys. A test writes with C# and reads with praguec's output, and the reverse.
- **Changes.** With the file in source control, a change that breaks other languages shows up in review, and a check can
  compare it with the previous version.

The same export run once gives a team that wants to move to `.prague` files its starting point.

## Testing

- **Update allocations.** A write from an update allocates nothing when no list was opened; `ToUpdate()` allocates one object
  whatever the row's depth.
- **CACHE059** fires once per offending member, with its path, never on an `init`-only graph and never on a `[DataCache]` type.
- **Compatibility.** The existing `[DataCache]` suites pass unchanged through step 5. A suite that needs an edit is a break.
- **Compile-fail tests** for each write: a property, a list element, a nested property, a union arm.
- **Differential tests.** The Roslyn generator is the oracle for step 5. Generate the same model both ways and run the
  `Prague.Generated.Tests` query, prepared, frozen and join suites on both.
- **Wire tests.** Bytes from the new types equal those from today's types, for every type in praguec's corpus, using
  `PragueMessagePack.Options`.
- **Old messages.** A payload with trailing slots missing reads as the schema's defaults.
- **Benchmarks** per `CLAUDE.md`, for steps 2 and 5: moving the constraint must cost nothing, and the emitted
  query surface must match Roslyn's cost.

## Limits

- An `extern` type is written by hand, so praguec cannot promise it is immutable, and `ToUpdate()` shares the instance
  instead of copying it.
- A hand-written partial can write private fields.
- `cache.Cache` still exposes the raw store and its `AddOrUpdate`.

## Open questions

1. **Formatters without Prague.Kafka.** Prague.Kafka registers the formatters in `PragueMessagePack.Options`, for C#
   and praguec types alike. A project that serializes praguec types with plain MessagePack has no such registration.
   MessagePack's analyzer also rejects the collections there (MsgPack101): the declaration that they are covered ships in
   Prague.Kafka.
   Proposed: praguec also emits an internal formatter and names it on each collection member.
2. **Indexed computed members.** Proposed: reject the attribute with a diagnostic, and add a schema form if real
   services need it.

## Rejected

| Option | Why |
|---|---|
| Generated interface (`IOrderView`) | Interface calls: 111 µs against 40 µs to read an int from 100,000 rows with PGO off. Rows can be cast back. |
| Generated base class with non-virtual getters | Takes the base-class slot and hides the user's members (CS0108). Rows can be cast back. |
| `List<T>` in the update model | It does not give up its array, so every opened list is copied a second time on write. |
| Locking an update after the write | A check in every setter. |
| `OrderUpdate` as a separate class | Two objects per edit, or two deep copies. |
| `OrderUpdate` as a struct around the row | One object, but a list opened on a copy of the struct is lost without an error. |
| `ImmutableArray<T>` | Throws under MessagePack 3's typeless/contractless resolver; `default` throws on use. |
| Renaming `Prague.Attributes` to hold the structs | Needs a forwarding package, or a project with the old package and the new Core sees every attribute twice. |
| The structs in `Prague.Core` | A project with only types would have to reference the engine. |
| The structs emitted by praguec | Each assembly would have its own `PragueList<T>`, and the types would not match. |
| `[DataCache]` as an alias for `[PragueCacheSource]` | Legacy types would fall under the new rules, with a warning on every settable row. |
| Removing `Clone` everywhere | Breaks every `[DataCache]` user who edits rows, for a cleanup only the engine sees. |
