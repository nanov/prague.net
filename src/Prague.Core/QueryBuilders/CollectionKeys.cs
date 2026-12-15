namespace Prague.Core;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Collections;

/// <summary>
///   Turns an <see cref="IReadOnlyCollection{T}" /> of index keys into the span the multi-value
///   narrowers walk. An array or a <see cref="List{T}" /> is read in place; anything else is copied into a
///   pooled buffer through <see cref="ICollection{T}.CopyTo" />, which the BCL collections implement
///   without allocating — enumerating through the interface would box the enumerator on every call.
/// </summary>
internal static class CollectionKeys {
	/// <summary>
	///   The elements of <paramref name="values" /> as a span. <paramref name="rented" /> is the pooled
	///   buffer behind it, to hand to <see cref="Return{T}" /> once the span is no longer read, or null when
	///   the span aliases the collection's own storage. The collection must not change until then.
	/// </summary>
	internal static ReadOnlySpan<T> Rent<T>(IReadOnlyCollection<T> values, out T[]? rented) {
		rented = null;
		if (values is T[] array)
			return array;
		if (values is List<T> list)
			return CollectionsMarshal.AsSpan(list);

		var count = values.Count;
		if (count == 0)
			return default;

		var buffer = PragueArrayPool<T>.Pool.Rent(count);
		rented = buffer;
		try {
			if (values is ICollection<T> collection) {
				collection.CopyTo(buffer, 0);
				return new ReadOnlySpan<T>(buffer, 0, count);
			}

			return Enumerate(values, ref rented);
		} catch {
			// The caller's finally never sees a buffer this method did not hand back.
			Return(rented);
			rented = null;
			throw;
		}
	}

	/// <summary>The elements of <paramref name="values" /> in an array of their own: a prepared query outlives the call, so it cannot alias the caller's collection.</summary>
	internal static T[] Snapshot<T>(IReadOnlyCollection<T> values) {
		var count = values.Count;
		if (count == 0)
			return [];

		if (values is ICollection<T> collection) {
			var copy = new T[count];
			collection.CopyTo(copy, 0);
			return copy;
		}

		T[]? rented = null;
		try {
			rented = PragueArrayPool<T>.Pool.Rent(count);
			return Enumerate(values, ref rented).ToArray();
		} finally {
			Return(rented);
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static void Return<T>(T[]? rented) {
		if (rented is not null)
			PragueArrayPool<T>.Pool.Return(rented, RuntimeHelpers.IsReferenceOrContainsReferences<T>());
	}

	// A collection that is read-only and nothing else: the one shape that has to be walked. Count is a
	// hint here, not a bound — the buffer grows if the walk yields more.
	private static ReadOnlySpan<T> Enumerate<T>(IReadOnlyCollection<T> values, scoped ref T[]? rented) {
		var buffer = rented!;
		var written = 0;
		foreach (var value in values) {
			if (written == buffer.Length) {
				var grown = PragueArrayPool<T>.Pool.Rent(buffer.Length * 2);
				buffer.AsSpan(0, written).CopyTo(grown);
				rented = grown;
				Return(buffer);
				buffer = grown;
			}

			buffer[written++] = value;
		}

		return new ReadOnlySpan<T>(buffer, 0, written);
	}
}
