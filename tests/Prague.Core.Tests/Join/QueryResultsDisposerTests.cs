namespace Prague.Core.Tests.Join;

using Prague.Core.Collections;
using NUnit.Framework;

/// <summary>
///   <see cref="QueryResultsDisposer" /> past its inline capacity leases its overflow entries from a pool. A result is a
///   struct, so copies share the lease: a stale copy disposed after the original must return nothing, not the buffers
///   of the execution that leased the entries next.
/// </summary>
[TestFixture]
public class QueryResultsDisposerTests {
	// Only this fixture rents arrays of this type, so the pool shows exactly what was returned; the tracking pool
	// the suite installs also reports any double return.
	private sealed class Marker;

	private const int Deep = QueryResultsDisposer.InlineCapacity + 2;

	[Test]
	public void AStaleCopy_ReturnsNothing_AfterTheOriginalIsDisposed() {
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
	}

	[Test]
	public void Dispose_ReturnsEveryBuffer_Once() {
		var disposer = Registered(out var held);
		var copy = disposer;
		disposer.Dispose();
		disposer.Dispose();
		copy.Dispose();

		var rented = Rent();
		try {
			Assert.That(rented.Distinct().Count(), Is.EqualTo(rented.Length), "a buffer came back twice");
		} finally {
			Return(rented);
		}
		Assert.That(held, Has.Length.EqualTo(Deep));
	}

	[Test]
	public void Absorb_TakesTheBuffers_AndRetiresTheSource() {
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
		var after = Rent();
		Assert.That(after.Count(b => held.Contains(b)), Is.EqualTo(Deep), "the outer returns every absorbed buffer");
		Return(after);
	}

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
