// MessagePack's analyzer (MsgPack101) cannot see formatters a factory registers. It reads these from referenced assemblies,
// so a [MessagePackObject] type may hold the collections in every project that references Prague.Kafka.
[assembly: MessagePack.MessagePackKnownType(typeof(Prague.Core.PragueList<>))]
[assembly: MessagePack.MessagePackKnownType(typeof(Prague.Core.PragueArray<>))]

namespace Prague.Kafka.SerDe;

using MessagePack;
using Prague.Core;
using SerializerFoundation;

/// <summary>
///   Reads and writes a <see cref="PragueList{T}" /> through the chain's own <c>T[]</c> formatter, so the bytes are an
///   array's: primitives, enums and host overrides included. Nil reads as the empty list, and the empty list is
///   written as an empty array. Bytes have their own formatter, <see cref="PragueByteListFormatter{TWriteBuffer, TReadBuffer}" />.
/// </summary>
internal sealed partial class PragueListFormatter<TWriteBuffer, TReadBuffer, T> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, PragueList<T>> {
	private IMessagePackFormatter<TWriteBuffer, TReadBuffer, T[]?> _array = null!;

	public void Initialize(MessagePackFormatterResolver resolver) => _array = resolver.GetFormatter<TWriteBuffer, TReadBuffer, T[]?>();

	public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, PragueList<T> value)
		=> _array.Serialize(ref buffer, ref state, PragueCollectionsMarshal.AsArray(value));

	public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref PragueList<T> value) {
		// Always a new array: the array formatter fills one it is given in place when the length matches, and the
		// array behind an existing list may belong to a row the cache holds.
		T[]? items = null;
		_array.Deserialize(ref buffer, ref state, ref items);
		value = PragueCollectionsMarshal.AsPragueList(items);
	}
}

/// <summary>
///   MessagePack writes a <c>List&lt;byte&gt;</c> as an array of integers and a <c>byte[]</c> as binary, and reads both forms
///   as either. This keeps the list's form.
/// </summary>
internal sealed partial class PragueByteListFormatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, PragueList<byte>> {
	private IMessagePackFormatter<TWriteBuffer, TReadBuffer, byte[]?> _array = null!;

	public void Initialize(MessagePackFormatterResolver resolver) => _array = resolver.GetFormatter<TWriteBuffer, TReadBuffer, byte[]?>();

	public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, PragueList<byte> value) {
		buffer.WriteArrayHeader(value.Count);
		foreach (var item in value.AsSpan())
			buffer.WriteByte(item);
	}

	public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref PragueList<byte> value) {
		// Always a new array, as in PragueListFormatter.
		byte[]? items = null;
		_array.Deserialize(ref buffer, ref state, ref items);
		value = PragueCollectionsMarshal.AsPragueList(items);
	}
}

/// <summary>The <see cref="PragueArray{T}" /> form of <see cref="PragueListFormatter{TWriteBuffer, TReadBuffer, T}" />.</summary>
internal sealed partial class PragueArrayFormatter<TWriteBuffer, TReadBuffer, T> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, PragueArray<T>> {
	private IMessagePackFormatter<TWriteBuffer, TReadBuffer, T[]?> _array = null!;

	public void Initialize(MessagePackFormatterResolver resolver) => _array = resolver.GetFormatter<TWriteBuffer, TReadBuffer, T[]?>();

	public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, PragueArray<T> value)
		=> _array.Serialize(ref buffer, ref state, PragueCollectionsMarshal.AsArray(value));

	public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref PragueArray<T> value) {
		// Always a new array, as in PragueListFormatter.
		T[]? items = null;
		_array.Deserialize(ref buffer, ref state, ref items);
		value = PragueCollectionsMarshal.AsPragueArray(items);
	}
}

/// <summary>
///   Serves the formatters above. It must come before the contractless tier, which would otherwise take the structs for
///   plain objects. Reflection runs once per closed type; the resolver caches the formatter.
/// </summary>
internal sealed partial class PragueCollectionFormatterFactory : MessagePackFormatterFactory {
	public static readonly PragueCollectionFormatterFactory Instance = new();

	private PragueCollectionFormatterFactory() { }

	public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type) {
		if (!type.IsGenericType)
			return null;
		if (type == typeof(PragueList<byte>))
			return new PragueByteListFormatter<TWriteBuffer, TReadBuffer>();

		var definition = type.GetGenericTypeDefinition();
		var formatter = definition == typeof(PragueList<>) ? typeof(PragueListFormatter<,,>)
			: definition == typeof(PragueArray<>) ? typeof(PragueArrayFormatter<,,>)
			: null;
		return formatter is null
			? null
			: Activator.CreateInstance(formatter.MakeGenericType(typeof(TWriteBuffer), typeof(TReadBuffer), type.GenericTypeArguments[0]));
	}
}
