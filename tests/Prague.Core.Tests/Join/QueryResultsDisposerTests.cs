namespace Prague.Core.Tests.Join;

using Infrastructure;
using NUnit.Framework;
using Prague.Core.Collections;

/// <summary>
///   <see cref="QueryResultsDisposer" /> past its inline capacity leases its overflow entries from a pool. A result is a
///   struct, so copies share the lease: a stale copy disposed after the original must return nothing, not the buffers
///   of the execution that leased the entries next. A shallow chain (no overflow) has no lease to tell copies apart:
///   disposing a copy of one twice is a double return, as it always was — dispose a result exactly once.
/// </summary>
[TestFixture]
public class QueryResultsDisposerTests {
	// Only this fixture rents arrays of this type, so the pool shows exactly what was returned; the tracking pool
	// the suite installs also reports any double return.
	private sealed class Marker;

	private const int Deep = QueryResultsDisposer.InlineCapacity + 2;

	[Test]
	public void AStaleCopy_ReturnsNothing_AfterTheOriginalIsDisposed() {
		var baseline = LeakTracker.Snapshot();
		var first = Registered(out _);
		var stale = first;
		first.Dispose();

		var second = Registered(out var held);
		stale.Dispose();

		var rented = Rent();
		try {
			foreach (var buffer in rented)
				Assert.That(held, Has.None.SameAs(buffer), "a stale copy returned a live execution's buffer");
		} finally {
			Return(rented);
			second.Dispose();
		}
		AssertNoDoubleReturn(baseline);
	}

	[Test]
	public void Dispose_ReturnsEveryBuffer_Once() {
		var baseline = LeakTracker.Snapshot();
		var disposer = Registered(out var held);
		var copy = disposer;
		disposer.Dispose();
		disposer.Dispose();
		copy.Dispose();

		var outstanding = LeakTracker.Snapshot();
		Assert.That(held.Count(b => outstanding.Contains(b)), Is.Zero, "buffers never returned");

		// The tracking pool swallows a double return and records it: that record is what fails here.
		AssertNoDoubleReturn(baseline);
	}

	[Test]
	public void Absorb_TakesTheBuffers_AndRetiresTheSource() {
		var baseline = LeakTracker.Snapshot();
		var inner = Registered(out var held);
		var outer = new QueryResultsDisposer(Deep);
		outer.Absorb(in inner);
		inner.Dispose(); // misuse: the source's lease is already back

		var rented = Rent();
		try {
			foreach (var buffer in rented)
				Assert.That(held, Has.None.SameAs(buffer), "the absorbed source returned buffers the outer owns");
		} finally {
			Return(rented);
		}
		outer.Dispose();
		// Asked of the ledger: which arrays the shared pool hands out next is not specified.
		var live = LeakTracker.Snapshot();
		Assert.That(held.Count(b => live.Contains(b)), Is.Zero, "the outer returns every absorbed buffer");
		AssertNoDoubleReturn(baseline);
	}

	// Other fixtures may run alongside: only a violation on this fixture's type counts.
	private static void AssertNoDoubleReturn(in LeakSnapshot baseline)
		=> Assert.That(LeakTracker.ViolationsSince(baseline).Where(static v => v.Contains(nameof(Marker), StringComparison.Ordinal)), Is.Empty);

	private static QueryResultsDisposer Registered(out Marker[][] held) {
		var disposer = new QueryResultsDisposer(Deep);
		held = Rent();
		foreach (var buffer in held)
			disposer.AddPooledBuffer(buffer);
		return disposer;
	}

	private static Marker[][] Rent() {
		var rented = new Marker[Deep][];
		for (var i = 0; i < rented.Length; i++)
			rented[i] = PragueArrayPool<Marker>.Pool.Rent(16);
		return rented;
	}

	private static void Return(Marker[][] rented) {
		foreach (var buffer in rented)
			PragueArrayPool<Marker>.Pool.Return(buffer);
	}
}
