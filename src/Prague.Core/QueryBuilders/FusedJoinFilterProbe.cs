namespace Prague.Core;

using System.Runtime.CompilerServices;
using TypeSystem;

/// <summary>
///   Turns a join filter callback into a per-right check the frozen pipeline's fused fill can run
///   itself (design §7.1, the filtered shapes). A filter callback is a <c>Func&lt;TBuilder, TBuilder&gt;</c>
///   over the paired core, so what it configures is only knowable by running it — but it is known once, at
///   build. This runs it against a <b>probe</b> core that narrows nothing: it keeps the composed <c>Where</c>
///   predicate and turns each index narrowing into the per-right check the pipeline's own probe steps run
///   (<see cref="FusedRightFilter{TKey,TValue}" />), counting the ones no such check reproduces.
///   <para>
///   A pure value predicate is exactly the paired read's own filter: the paired core hands the same
///   delegate to <c>TryGet</c>, which applies it to each right it fetched. Evaluating it on the right the
///   fused lookup just fetched is the same test on the same value, so an outer join's rejected right leaves
///   the slot null and an inner join's drops the row — what the paired walk's "never Added" does.
///   </para>
///   <para>
///   An index narrowing intersects the pair set with the rights its index holds; for the one right a fused
///   lookup fetched that is the index's own test on it — unique and list equality, <c>In</c>, range, key
///   set, last-updated. What stays a set operation — an <c>Or</c>, a range whose key the step binding cannot
///   hold — is counted, and such a join keeps its paired read (the planner leaves it unfused or replays the
///   chain). A <c>JoinOne</c> fuses only a <c>Where</c>-only callback; one with index checks keeps its paired
///   read too, measured ahead (a <c>JoinMany</c> and a count join fuse the checks). The probe counts rather than flags so
///   the completeness test can name the call it saw; every narrowing entry point on the paired core is
///   guarded, and <c>FrozenFusedFilterProbeTests</c> walks the <see cref="ICandidatesFilterer{TKey,TValue}" />
///   interface by reflection to prove it, so an overload added later cannot quietly fuse.
///   </para>
///   The callback runs once more than it used to, at build rather than per execution; a throw out of it is
///   caught and read as "not fusable", which leaves the throw where it was — the first execution.
/// </summary>
internal static class FusedJoinFilterProbe {
	internal static bool TryCompile<TLeft, TRightCache, TRightKey, TRightValue, TFilter>(
		TRightCache cache, TFilter filter, out FusedRightFilter<TRightKey, TRightValue>? predicate)
		where TLeft : notnull
		where TRightKey : notnull, IEquatable<TRightKey>
		where TRightValue : ICacheEquatable<TRightValue>, ICacheClonable<TRightValue>
		where TRightCache : IDataCache<TRightCache, TRightKey, TRightValue>
		where TFilter : struct, IJoinFilter<
			CacheQueryBuilderCombined<NonExecutableQuery<TRightCache>, PairedCacheQueryBuilderCoreCombined<TLeft, TRightKey, TRightValue>, TRightKey, TRightValue, Resolvers<BaseResolver<TRightKey, TRightValue>>, TRightValue>> {
		predicate = null;
		if (TFilter.IsNoOp)
			return true;
		// A recorded prepared callback that reads the arguments cannot run ahead of them: it compiles its own
		// chain into steps bound per execution. One that reads none replays below with constants, as any callback.
		var prepared = filter.Target as IPreparedFusable<TRightKey, TRightValue>;
		if (prepared is { NeedsArgs: true })
			return prepared.TryCompileFused(out predicate);
		var probe = new PairedCacheQueryBuilderCoreCombined<TLeft, TRightKey, TRightValue>(cache.Cache, probe: true);
		var builder = new CacheQueryBuilderCombined<
			NonExecutableQuery<TRightCache>,
			PairedCacheQueryBuilderCoreCombined<TLeft, TRightKey, TRightValue>,
			TRightKey, TRightValue,
			Resolvers<BaseResolver<TRightKey, TRightValue>>,
			TRightValue>(
			new NonExecutableQuery<TRightCache>(cache),
			probe,
			new Resolvers<BaseResolver<TRightKey, TRightValue>>(new BaseResolver<TRightKey, TRightValue>()),
			0);
		PreparedJoinProbe.Enter();
		try {
			builder = filter.Apply(builder);
		} catch {
			// The callback throws at execution too; leave it there rather than at build. A recorded prepared
			// filter that reads the arguments throws here by design: it cannot be compiled ahead of them.
			return false;
		} finally {
			PreparedJoinProbe.Exit();
		}

		if (Unsafe.AsRef(in builder._leftQuery).TryGetProbedFilter(out predicate))
			return true;
		// A recorded prepared callback the probe cannot turn into checks (an Or) plans itself through the pipeline,
		// as one that reads the arguments does: it is still a recorded chain.
		return prepared is not null && prepared.TryCompileFused(out predicate);
	}
}
