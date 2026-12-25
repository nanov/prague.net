namespace Prague.Kafka;

using MessagePack;
using SerDe;

/// <summary>
///   Carries the MessagePack serializer options used by every internal
///   Prague SerDe call site. Designed to be set once at startup (via
///   AddKafka) and read on every hot path. MessagePack v4 has no
///   process-wide mutable default, so host code cannot change Prague's wire format.
/// </summary>
public static class PragueMessagePack {
	private static readonly PragueStringInterningFormatterFactory _stringInterningFactory = new();

	/// <summary>
	///   Builds Prague's default factory chain. <see cref="PragueStringInterningFormatterFactory"/>
	///   weakly interns every deserialized string by its UTF-8 bytes;
	///   <see cref="PragueDateTimeFormatterFactory"/> intercepts DateTime;
	///   <see cref="PragueCollectionFormatterFactory"/> serves PragueList and PragueArray; the contractless default
	///   chain handles everything else. The type of a polymorphic member must carry <c>[UnionTag]</c>: the typeless
	///   mode (payload-supplied .NET type names) is deliberately not on the chain. An <c>object</c> member is written
	///   without its type and reads back as a primitive, an array or a dictionary.
	/// </summary>
	internal static MessagePackFormatterFactory CreateDefaultFactory() =>
		MessagePackFormatterFactory.Combine(
			_stringInterningFactory,
			PragueDateTimeFormatterFactory.Instance,
			PragueCollectionFormatterFactory.Instance,
			MessagePackFormatterFactory.Default.WithContractless(allowPrivate: true));

	/// <summary>
	///   A <c>required</c> member the payload lacks reads as its default, as v3 did. v4 throws by default, and the consumer
	///   skips a record it cannot read: a property added to a cached type would drop every older record on the topic. The same
	///   goes for a nil in a member declared non-nullable, which v4 refuses by default when it writes as well.
	/// </summary>
	internal static MessagePackSerializerOptions CreateOptions(MessagePackFormatterFactory factory) =>
		new(new MessagePackFormatterResolver(factory) { ValidateRequiredMembers = false, ValidateNullableAnnotations = false });

	private static readonly MessagePackSerializerOptions _defaultSentinel = CreateOptions(CreateDefaultFactory());

	/// <summary>
	///   Writes integers at full width (<c>int</c> 7 → <c>d2 00 00 00 07</c>), as v3's
	///   <c>TypelessContractlessStandardResolver</c> did for a top-level integer. Kafka compacts and partitions by
	///   key bytes, so keys and header values pick it through <see cref="OptionsFor{T}"/>. Not on the default
	///   chain: there it would also widen integer members inside objects, which v3 wrote compact.
	/// </summary>
	internal static readonly MessagePackSerializerOptions ForceSizeOptions = CreateOptions(
		MessagePackFormatterFactory.Combine(new ForceSizeFormatterFactory(), MessagePackFormatterFactory.Default));

	private static MessagePackSerializerOptions _options = _defaultSentinel;

	public static MessagePackSerializerOptions Options => _options;

	/// <summary>
	///   Options for a top-level <typeparamref name="T"/>: <see cref="ForceSizeOptions"/> for the eight integer types
	///   and their nullables, <see cref="Options"/> otherwise. The check is a static readonly bool per T, so the JIT
	///   drops the branch.
	/// </summary>
	internal static MessagePackSerializerOptions OptionsFor<T>() => TopLevel<T>.IsInteger ? ForceSizeOptions : _options;

	private static class TopLevel<T> {
		public static readonly bool IsInteger = IsIntegerType(Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));

		private static bool IsIntegerType(Type type)
			=> type == typeof(byte) || type == typeof(sbyte) || type == typeof(short) || type == typeof(ushort)
			   || type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong);
	}

	internal static void Configure(MessagePackSerializerOptions options) {
		ArgumentNullException.ThrowIfNull(options);
		if (ReferenceEquals(_options, options))
			return;
		if (!ReferenceEquals(_options, _defaultSentinel)) {
			throw new InvalidOperationException(
				"PragueMessagePack.Configure called twice with conflicting options. Configure once at startup.");
		}
		_options = options;
	}

	internal static MessagePackSerializerOptions DefaultOptions() => _defaultSentinel;

	/// <summary>Test-only: restore the default sentinel so each test runs from a clean baseline.</summary>
	internal static void ResetForTests() => _options = _defaultSentinel;
}
