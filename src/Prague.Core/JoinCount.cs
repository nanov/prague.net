namespace Prague.Core;

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
///   The slot a <c>CountJoin</c> fills: the number of <typeparamref name="T" /> rows the matching <c>JoinMany</c> would
///   deliver. <typeparamref name="T" /> only tells count slots apart (<c>r.BookCount</c>, <c>r.AwardCount</c> on one
///   row type); the value is an <see cref="int" />, and the struct has an <see cref="int" />'s layout, so the count
///   resolvers write an <see cref="int" /> into the slot. It converts to <see cref="int" /> implicitly, so
///   <c>int n = r.BookCount</c>, arithmetic and comparisons read it as one. It serializes to JSON as the number.
/// </summary>
[JsonConverter(typeof(JoinCountJsonConverterFactory))]
public readonly struct JoinCount<T> : IEquatable<JoinCount<T>>, IEquatable<int>, IComparable<JoinCount<T>>, IComparable,
	ISpanFormattable, IUtf8SpanFormattable {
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

	/// <summary>
	///   Equal to a <see cref="JoinCount{T}" /> or a boxed <see cref="int" /> of the same value, so an assertion written
	///   against an <see cref="int" /> (<c>Is.EqualTo(3)</c>) keeps passing. One way only: <c>3.Equals((object)count)</c>
	///   is false, and two counts over different <typeparamref name="T" /> are not equal to each other. Compare
	///   <see cref="Value" /> when mixing them in one collection.
	/// </summary>
	public override bool Equals([NotNullWhen(true)] object? obj)
		=> obj switch {
			JoinCount<T> count => _value == count._value,
			int value => _value == value,
			_ => false
		};

	public override int GetHashCode() => _value;

	public int CompareTo(JoinCount<T> other) => _value.CompareTo(other._value);

	public int CompareTo(object? obj)
		=> obj switch {
			null => 1,
			JoinCount<T> count => _value.CompareTo(count._value),
			int value => _value.CompareTo(value), // as Equals: code that compared the slot when it was an int
			_ => throw new ArgumentException($"Object must be of type {nameof(JoinCount<T>)}.", nameof(obj))
		};

	public override string ToString() => _value.ToString(CultureInfo.CurrentCulture);

	public string ToString(string? format, IFormatProvider? formatProvider) => _value.ToString(format, formatProvider);

	public bool TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
		=> _value.TryFormat(destination, out charsWritten, format, provider);

	public bool TryFormat(Span<byte> utf8Destination, out int bytesWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
		=> _value.TryFormat(utf8Destination, out bytesWritten, format, provider);
}

/// <summary>Writes and reads a <see cref="JoinCount{T}" /> as the JSON number it holds.</summary>
internal sealed class JoinCountJsonConverter<T> : JsonConverter<JoinCount<T>> {
	public override JoinCount<T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => new(reader.GetInt32());

	public override void Write(Utf8JsonWriter writer, JoinCount<T> value, JsonSerializerOptions options) => writer.WriteNumberValue(value.Value);
}

/// <summary>
///   Closes <see cref="JoinCountJsonConverter{T}" /> over a count's <c>T</c>. System.Text.Json (net10) cannot create
///   an open converter named on the type (<c>ContainsGenericParameters</c>), so this does it with
///   <c>MakeGenericType</c>. Trimmed, the constructor is kept below. Under NativeAOT a reference-type <c>T</c> runs on
///   the shared instantiation; Prague builds a count only over a cache document, a class, but nothing constrains a
///   hand-written <c>JoinCount</c> over a struct.
/// </summary>
public sealed class JoinCountJsonConverterFactory : JsonConverterFactory {
	public override bool CanConvert(Type typeToConvert)
		=> typeToConvert.IsGenericType && typeToConvert.GetGenericTypeDefinition() == typeof(JoinCount<>);

	[DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, typeof(JoinCountJsonConverter<>))]
	[UnconditionalSuppressMessage("Trimming", "IL2055", Justification = "The open converter's constructor is kept by the DynamicDependency above.")]
	[UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "The open converter's constructor is kept by the DynamicDependency above.")]
	[UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Prague counts cache documents, classes: the shared instantiation exists.")]
	public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
		=> (JsonConverter)Activator.CreateInstance(typeof(JoinCountJsonConverter<>).MakeGenericType(typeToConvert.GetGenericArguments()[0]))!;
}
