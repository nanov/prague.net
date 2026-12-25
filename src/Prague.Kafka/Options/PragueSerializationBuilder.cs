namespace Prague.Kafka.Options;

using System;
using MessagePack;

/// <summary>
///   Configures how Prague serializes Kafka payloads and headers: the last argument of <c>AddKafka</c>.
///   The result is process-wide (<see cref="PragueMessagePack.Options"/>).
/// </summary>
public sealed class PragueSerializationBuilder {
	private Func<MessagePackFormatterFactory, MessagePackFormatterFactory>? _factoryCompose;

	/// <summary>
	///   Compose a custom formatter factory on top of Prague's default chain
	///   (<c>PragueStringInterningFormatterFactory</c> + <c>PragueDateTimeFormatterFactory</c> + contractless default chain).
	///   The lambda receives the Prague chain as <c>defaultFactory</c> and
	///   returns the final factory to use, typically
	///   <c>MessagePackFormatterFactory.Combine(myFactory, defaultFactory)</c>.
	/// </summary>
	/// <remarks>
	///   Calling this method more than once on the same builder replaces the
	///   previous compose delegate (last-wins). The lambda must not return null.
	/// </remarks>
	public PragueSerializationBuilder WithMessagePackFormatterFactory(
		Func<MessagePackFormatterFactory, MessagePackFormatterFactory> compose) {
		ArgumentNullException.ThrowIfNull(compose);
		_factoryCompose = compose;
		return this;
	}

	internal MessagePackSerializerOptions Build() {
		if (_factoryCompose is null)
			return PragueMessagePack.DefaultOptions();
		var composed = _factoryCompose(PragueMessagePack.CreateDefaultFactory());
		if (composed is null)
			throw new InvalidOperationException(
				"WithMessagePackFormatterFactory compose delegate returned null. Return a non-null MessagePackFormatterFactory.");
		return PragueMessagePack.CreateOptions(composed);
	}
}
