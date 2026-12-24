namespace Prague.Core.Collections;

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

/// <summary>Stores into result arrays.</summary>
internal static class ArrayStore {
	/// <summary>
	///   <c>array[index] = item</c> without the covariance check. The runtime skips that check only when the item's class is
	///   exactly the array's, and a cache of <c>Order</c> rows holds <c>OrderUpdate</c> objects too. The array has to be one
	///   Prague made as a <c>T[]</c>, and the caller has to know <paramref name="index" /> is inside it.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static void Set<T>(T[] array, int index, T item) {
		Debug.Assert((uint)index < (uint)array.Length && array.GetType() == typeof(T[]));
		Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(array), index) = item;
	}
}
