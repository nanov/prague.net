namespace Prague.Kafka;

using Nanov.Kafka;

public interface IKafkaCacheBuilderProvider {
	internal RawConsumerBuilder NewRawConsumerBuilder(
		IEnumerable<KeyValuePair<string, string>> config);

	internal RawProducerBuilder NewRawProducerBuilder(
		IEnumerable<KeyValuePair<string, string>> config);
}

internal sealed class KafkaCacheBuilderProvider : IKafkaCacheBuilderProvider {
	public RawConsumerBuilder NewRawConsumerBuilder(
		IEnumerable<KeyValuePair<string, string>> config) {
		return new RawConsumerBuilder(config);
	}

	public RawProducerBuilder NewRawProducerBuilder(
		IEnumerable<KeyValuePair<string, string>> config) {
		return new RawProducerBuilder(config);
	}
}