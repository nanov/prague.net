# Prepared join callbacks: the right side is a nested prepared query

## Goal

In a prepared query, a join's filter callback behaves like the main chain. It receives the prepared builder of the
right-hand cache, with the parent's `TArgs`, so a value the right side is narrowed by can come from the arguments:

```csharp
var q = orders.Prepare<(int CustomerId, int MinQuantity)>()
    .WithCustomerId(static a => a.CustomerId)
    .JoinWithOrderLine(static l => l.Where(static (line, in a) => line.Quantity >= a.MinQuantity))
    .BuildFrozen();
```

Before this, a prepared query reached `JoinWith{T}` through the eager overloads, so its callback got the eager
builder, which has no `TArgs`. A time window in a join (`UpdatedAfter(now - 5m)`) could not slide. Joins were the
only callbacks with that gap: `Or` / `If` / `Match` branches already got a prepared builder, and `Where` already had
`(v, in a)`.

## What the callback can do

Everything a branch of the main chain can: `With{X}` / `UseIndex` / `UpdatedAfter` / range bounds as bound values or
`Func<TArgs, …>` selectors, `Where(v => …)` and `Where(static (v, in a) => …)`, `Or`, `If` / `IfElse`, `Match`. The
callback's builder is the right cache's `PreparedConditionalBranch` builder, the same type `If` arms get. Joins and
`Sort` are not allowed, as in an eager callback (`Func<TBuilder, TBuilder>` admits only type-preserving operations).

## Semantics

The callback runs **once, when the join is added**, and records a narrower chain, like a branch. Each execution
replays that chain into the join's paired core with that execution's arguments, like the main chain. Before this
change `Build()` re-ran a prepared join's callback on every execution, and a fused `BuildFrozen()` ran it once; both
now run it once. Anything the callback reads directly (a captured local, the clock) is fixed at build; CACHE058 warns
about a clock read there.

Prepared joins have no `(q, state) => …, state` form: the callback runs once, so a captured value is already a bound
one, and anything that varies goes in `TArgs`.

## How it works

The resolvers and the T4 join overloads do not change. The recorded chain hides behind the ordinary filter delegate.

- **`PreparedJoinFilter<TRightCache, TRightKey, TRightValue, TArgs, TFilterChain>`**
  (`src/Prague.Core/QueryBuilders/Prepared/PreparedJoinFilter.cs`) holds the recorded chain.
  `PreparedJoinFilters.Record` runs the callback on the right cache's empty prepared builder. `Apply<TLeft>(builder)`
  replays the chain into the paired core (`INarrowerChain.Replay`; the paired core implements what it needs).
- **The generated twin.** For every filtered `JoinWith{T}` / `InnerJoinWith{T}` / `CountJoinWith{T}` /
  `InnerCountJoinWith{T}`, the generator emits a twin on prepared receivers
  (`PreparedQueryDiscriminator<TCache>`, `PreparedNarrowers<…, TArgs, TChain>`). It records the callback and calls
  the same T4 overload the eager form calls, with `q => recorded.Apply(q)` as the filter. The twin is emitted by
  `EmitPreparedFkJoinWithOverload`, next to the eager forms.
- **No ambiguity.** The eager filtered `JoinWith{T}` forms constrain the discriminator on a new marker,
  `ILiveQuery`, implemented by the executable and non-executable discriminators only. A prepared receiver binds the
  twin and never both.
- **Arguments.** `PreparedJoinArgs<TArgs>` holds the current execution's arguments in a thread-static slot, the
  pattern `ArgPredicatePool` already uses. A joined prepared execution enters a scope and exits it in its
  `finally`: `PreparedReplay` and `FrozenReplay` `RunJoined` / `CountJoined`, and `PipelineJoinedExecutor`
  `Execute` / `Count`. Whether it does is decided at build: `PreparedJoinPlan.BindsArgs` walks the resolver chain
  once and looks for a filter delegate whose target is a `PreparedJoinFilter` that reads the arguments, or a
  resolver holding a fused filter bound through the pipeline (`IJoinResolver.HoldsFusedFrame`), whose pooled frame
  the scope hands back. A plan without either, a constant callback included, pays nothing.
  Scopes nest: an execution inside a predicate restores the outer arguments. Concurrent executions bind their own.
- **Argument `Where` on the right.** It rents from `ArgPredicatePool<TRightValue, TArgs>`; the filter registers a
  deferred release with the scope. The scope releases it before the left side's pool resets, last in, first out,
  because a cache joined to itself shares one pool for both sides.

## Frozen fusion

A chain that reads no argument goes through the frozen planner's build probe, with `PreparedJoinProbe` set so it
never sees an execution's arguments, even when `BuildFrozen()` runs inside one. It replays with `default`, its values
being constants, and fuses exactly as before.

A chain that reads the arguments cannot be probed: its values are not known at build. It compiles itself instead,
into the same steps the main chain's pipeline binds per execution:

- `FusedJoinFilterProbe` finds `IPreparedFusable` on the delegate target and asks the recorded filter to compile
  (`FusedArgChecks<TKey, TValue, TArgs>.TryCreate`), in one of two forms.
- `Where`s only: they compose, constant and argument ones in declaration order, into one `ArgFilter`, rented per
  execution as a predicate. This is the form a `JoinOne` fuses.
- Anything else: the main chain's own pipeline. `PipelinePlanner.TryPlan` plans the callback's narrowers with
  `probeOnly` (nothing seeds, so a plan of branches holding only `Where`s is allowed), and its refusals are the main
  chain's: more than 16 steps, an `Or` past its limits, a marking step not first in an `Or` branch. Each execution,
  `PipelineCore.BindProbes` binds the steps, chooses the `If` / `Match` arms and binds the `Or`s, exactly as for the
  main chain, straight into a `FusedArgFrame<TArgs>` from a per-thread pool. That works because `PipelineFrame` keeps
  its bindings in a span-free `PipelineBinds` and only the seed buffer on the stack. The frame also holds the
  arguments, and it is registered with the scope before anything binds, so it is handed back when the execution
  ends, including after a selector throws or a step empties the plan; a step that rents when it binds is released
  then. Each right runs the pipeline's key probes, value probes, top-level `Where`s and the taken arms' `Where`s. An
  `Or` probes over the frame's bindings (`OrStep.ProbeValue(…, bindings)`) and never reads its own binding's pointer.
- A constant prepared callback the probe refuses (an `Or`) falls back to the same compile, so it fuses too; the
  resolver that adopts it reports `HoldsFusedFrame`, so the plan binds a scope to hand its frame back, but only
  where the shape fuses that position. A `JoinOne` never adopts it, an unfused position replays the callback, and a
  replay fallback runs the uncompiled chain, so none of them pays for a scope.
- Nothing is copied per execution, and the frame clears only the bindings the callback's plan uses, not the
  pipeline's full 16.
- Per execution the shared filter is only read, so concurrent executions do not interfere. An empty step (a unique
  `In` over nothing) rejects every right; an inactive one (an open range, an empty list `In`) narrows nothing, as the
  replay does.
- A `JoinOne` fuses a `Where`-only callback, as before (one that narrows by an index keeps its paired read, which
  measures faster), and tests one predicate per row with no binding to carry it. Each execution binds that predicate
  into the executor's own copy of the resolver chain (`IJoinResolver.BindFusedArgs`, through `FusedArgBinder`).

The steps are built with `FrozenOptions.Default`, not the query's options: under `IndexSideProbes` a join callback's
argument steps still probe the fetched value where the option would read the index. Only the staleness window
differs (index state against the fetched row); the answer for a consistent cache is the same.

Cost: a recorded filter allocates nothing extra per execution (72 B, as eager and as a constant callback). Timed
interleaved in one process, on a loaded machine (load 80–95, so indicative only), minimums per execution for one
author's books: fused with arguments 680 ns, fused constant 596 ns, unfused 3,537 ns.

## Breaking changes

- `Prepare()…JoinWith{T}((q, state) => …, state)` no longer compiles. Capture the value, since the callback runs
  once, or put it in `TArgs`.
- A prepared `JoinWith{T}` callback must use what the prepared builder offers. A call that only the eager builder has
  no longer binds.
- `Build()` runs a `JoinWith{T}` callback once, at build, instead of on every execution. A callback that read a
  mutable local per execution now reads it once; CACHE058 flags only the clock.

## Not covered

Low-level `JoinOne` / `JoinMany(…, filter)` called directly on a prepared builder keep the eager callback. Only the
generated `JoinWith{T}` family has the twin. Adding twins to the hand-written T4 overloads is possible the same way if
it is ever needed.

After `Sort` / `SortBounded` the generator emits only the outer, unfiltered `JoinWith{T}`, eager and prepared alike
(#92: a `SortedQuery` discriminator carries no `ICacheCarrier`). A sorted prepared query therefore reaches a filtered,
inner or count join only through the low-level overloads, with the eager callback. Left as a gap for now.

## Tests and measurements

- `Prague.Generated.Tests/Prepared/PreparedJoinCallbackArgsTests.cs` covers the following, each against the eager
  query written with the same values, through `Build()` and `BuildFrozen()`:
  - an argument `Where`, a key selector and an `If` inside the callback;
  - inner, count and inner-count joins, and `JoinOne` outer and inner;
  - the callback running once;
  - a constant callback still fusing;
  - concurrent executions;
  - an execution nested inside a predicate;
  - `Or` and `Match` inside the callback, and `Build()` count / inner-count with a key selector;
  - a cache joined to itself with an argument `Where` on both sides, which must leave the predicate pool where it
    found it;
  - `BuildFrozen()` inside a running execution, which must not keep that execution's arguments;
  - `PreparedJoinPlan.BindsArgs`: only a chain with a recorded filter binds;
  - the fused path, against every author and window: an argument `Where` (outer, inner, pooled, `Count`), count and
    inner-count joins, an argument key step with constant and argument `Where`s, `JoinOne` outer and inner,
    concurrent executions, and a fused self-join that must return the predicate pool;
  - composites fused: `If`, `Match` (outer, inner, `Count`) and `Or` (outer, count join) reading the arguments, six
    narrowings, a constant `Or`, an `Or` of empty branches, a `JoinOne` with a constant `Or`, and composites
    executed concurrently;
  - nothing rented is kept: a projected list `In` returns its keys when the execution ends, and a selector throwing
    after a step rented returns what bound. Both read the runtime's `ArrayPool` events on the test thread;
  - reflection guards: every resolver keeping a fused filter reports `HoldsFusedFrame`.
- `PreparedGeneratedAllocationTests.GeneratedJoinWith_ArgumentCallback_AllocatesNoMoreThanEager`: 72 B per
  execution, the same as eager, for `Build()` and `BuildFrozen()`.
- Sample: `samples/Prague.Samples/Concepts/PreparedQueries.cs#join-callback-args`, shown in the prepared-queries
  article.
