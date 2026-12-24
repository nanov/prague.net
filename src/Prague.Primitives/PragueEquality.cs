namespace Prague.Core;

/// <summary>
///   Cache equality and hashing over the elements of a list of cached types. Generated code calls it, for
///   <see cref="PragueList{T}" /> and <see cref="PragueArray{T}" /> through <c>AsSpan()</c>.
/// </summary>
public static class PragueEquality {
	/// <summary>
	///   True when both hold cache-equal elements in the same order. A null element equals only null.
	///   <paramref name="forceDeep" /> skips the shortcut for spans over the same memory, and is passed on to the elements.
	/// </summary>
	public static bool CacheEquals<T>(ReadOnlySpan<T> left, ReadOnlySpan<T> right, bool forceDeep) where T : class, ICacheEquatable<T> {
		if (left.Length != right.Length)
			return false;
		if (!forceDeep && left == right)
			return true;

		for (var i = 0; i < left.Length; i++) {
			var item = left[i];
			var other = right[i];
			if (item is null || other is null) {
				if (!ReferenceEquals(item, other))
					return false;
			} else if (!item.CacheEquals(other, forceDeep))
				return false;
		}

		return true;
	}

	/// <summary>
	///   Adds each element's <see cref="ICacheEquatable{T}.CacheGetHashCode" />, 0 for null, so lists that
	///   <see cref="CacheEquals{T}" /> calls equal hash the same.
	/// </summary>
	public static void AddCacheHash<T>(ref HashCode hash, ReadOnlySpan<T> items) where T : class, ICacheEquatable<T> {
		foreach (var item in items)
			hash.Add(item?.CacheGetHashCode() ?? 0);
	}
}
