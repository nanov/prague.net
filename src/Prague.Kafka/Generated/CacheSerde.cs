namespace Prague.Kafka.Generated;

using System.Buffers;
using System.ComponentModel;
using MessagePack;
using Prague.Kafka.SerDe;

[EditorBrowsable(EditorBrowsableState.Never)]
public static class CacheSerde<T> {
	// v3 wrote a top-level integer at full width; keeping that keeps integer keys' bytes, which Kafka compacts and
	// partitions by. A static readonly bool, so the JIT drops the branch per T.
	private static readonly bool IsInteger = IsIntegerType(Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));

	private static MessagePackSerializerOptions Options => IsInteger ? PragueMessagePack.ForceSizeOptions : PragueMessagePack.Options;

	/// <summary>
	///   Zero-copy deserialize straight off a consume-path native span (see <see cref="SpanMessagePackDeserializer"/>).
	///   The span must stay alive for the duration of the call.
	/// </summary>
	internal static T DeserializeFromSpan(ReadOnlySpan<byte> data)
		=> SpanMessagePackDeserializer.Deserialize<T>(data);

	public static byte[] Serialize(T value)
		=> MessagePackSerializer.Serialize<T>(value, Options);

	/// <summary>
	///   Serialize into a reusable <see cref="IBufferWriter{T}"/> instead of allocating a fresh
	///   <c>byte[]</c> — the produce path rents a pooled writer and hands its span to RawProduce
	///   (which copies synchronously).
	/// </summary>
	internal static void SerializeInto(T value, IBufferWriter<byte> writer)
		=> MessagePackSerializer.Serialize(writer, value, Options);

	private static bool IsIntegerType(Type type)
		=> type == typeof(byte) || type == typeof(sbyte) || type == typeof(short) || type == typeof(ushort)
		   || type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong);
}
