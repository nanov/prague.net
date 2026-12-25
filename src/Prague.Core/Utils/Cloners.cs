namespace Prague.Core.Utils;

using System.Runtime.CompilerServices;

/// <summary>
///   Copies one row for the <c>Cloned</c> terminals. The engine does not require rows to be clonable: a row type without
///   <see cref="ICacheClonable{T}" /> cannot be changed, so the copy shares it.
/// </summary>
internal static class RowCloner {
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static T Clone<T>(T value) => value is ICacheClonable<T> ? ((ICacheClonable<T>)value).Clone() : value;
}

internal static class Cloner<T> {
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static void Clone(ref T s) {
		// Reference-type ICacheClonable path: replace ref with a deep clone.
		// JIT-folds the typeof checks per closed generic.
		if (!typeof(T).IsValueType && typeof(T).IsAssignableTo(typeof(ICacheClonable<T>))) {
			if (s is null) return;
			UnsafeCacheClonableCloner<T>.CloneInPlace(ref s);
			return;
		}
		// QueryResults<X> value-type slots: dispatched via SlotCloner<T>.
		// Default action is a no-op; resolvers that produce QueryResults slots
		// (JoinManyRightListIndexResolver, JoinManyLeftSymResolver) register a
		// CloneElements action in their static ctor. Other slot types (plain
		// value POCOs, etc.) hit the no-op delegate.
		SlotCloner<T>.Clone(ref s);
	}
}

internal delegate void RefAction<T>(ref T value);

/// <summary>
/// Per-T slot-clone registry. Default <see cref="_action"/> is a no-op closure
/// over a static cached lambda — zero allocation, single delegate invoke.
/// Resolvers register via <see cref="Register"/> in their static ctor; the
/// resolver type is always referenced before any matching <c>JoinResult&lt;...&gt;</c>
/// is produced, so registration runs before <c>Cloner&lt;T&gt;.Clone</c>.
/// Multiple registrations of the same closed generic are idempotent.
/// </summary>
internal static class SlotCloner<T> {
	private static RefAction<T> _action = static (ref T _) => { };

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static void Register(RefAction<T> action) => _action = action;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static void Clone(ref T value) => _action(ref value);
}

internal struct UnsafeCacheClonableCloner<T> : ICloner<T> {
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Clone(ref T source) => source = Unsafe.As<T, ICacheClonable<T>>(ref source).Clone();
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static void CloneInPlace(ref T source) => source = Unsafe.As<T, ICacheClonable<T>>(ref source).Clone();
}
