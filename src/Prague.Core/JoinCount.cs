namespace Prague.Core;

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;

/// <summary>
///   The slot a <c>CountJoin</c> fills: the number of <typeparamref name="T" /> rows the matching <c>JoinMany</c> would
///   deliver. <typeparamref name="T" /> only tells count slots apart (<c>r.BookCount</c>, <c>r.AwardCount</c> on one
///   row type); the value is an <see cref="int" />, and the struct has an <see cref="int" />'s layout, so the count
///   resolvers write an <see cref="int" /> into the slot. It converts to <see cref="int" /> implicitly, so
///   <c>int n = r.BookCount</c>, arithmetic and comparisons read it as one.
/// </summary>
public readonly struct JoinCount<T> : IEquatable<JoinCount<T>>, IEquatable<int>, IComparable<JoinCount<T>>, ISpanFormattable {
	private readonly int _value;

	public JoinCount(int value) => _value = value;

	public int Value {
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get => _value;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static implicit operator int(JoinCount<T> count) => count._value;

	public bool Equals(JoinCount<T> other) => _value == other._value;

	public bool Equals(int other) => _value == other;

	/// <summary>Equal to a <see cref="JoinCount{T}" /> or a boxed <see cref="int" /> of the same value.</summary>
	public override bool Equals([NotNullWhen(true)] object? obj)
		=> obj switch {
			JoinCount<T> count => _value == count._value,
			int value => _value == value,
			_ => false
		};

	public override int GetHashCode() => _value;

	public int CompareTo(JoinCount<T> other) => _value.CompareTo(other._value);

	public override string ToString() => _value.ToString(CultureInfo.CurrentCulture);

	public string ToString(string? format, IFormatProvider? formatProvider) => _value.ToString(format, formatProvider);

	public bool TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
		=> _value.TryFormat(destination, out charsWritten, format, provider);
}
