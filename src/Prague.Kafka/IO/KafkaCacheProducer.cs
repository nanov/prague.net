namespace Prague.Kafka.IO;

using System.Runtime.CompilerServices;
using Nanov.Kafka;
using Core;
using Generated;
using Internal;
using Microsoft.Extensions.Logging;
using Options;
using SerDe;
using Utils;

public class KafkaCacheProducer : IDisposable {
	private readonly ILogger<KafkaCacheProducer> _logger;
	private const int MAX_RETRIES = 5;
	private const int MAX_RETRIES_MINUS_ONE = MAX_RETRIES - 1;
	private const int BACKOFF_MS = 50;

	private readonly CancellationTokenSource _cts = new();
	private readonly IRawProducer _producer;

	internal KafkaCacheProducer(IKafkaCacheBuilderProvider kafkaCacheBuilderProvider, KafkaCachesOptions configuration,
		ILogger<KafkaCacheProducer> logger) {
		_logger = logger;
		var config = new ProducerConfig(configuration.ClientSettings.ToDictionary(kv => kv.Key, kv => kv.Value)) {
			BootstrapServers = configuration.BootstrapServers,
			AllowAutoCreateTopics = false
		};
		// gzip by default; a codec in ClientSettings wins ("compression.codec" is librdkafka's alias)
		if (!configuration.ClientSettings.ContainsKey("compression.type") && !configuration.ClientSettings.ContainsKey("compression.codec"))
			config.CompressionType = CompressionType.Gzip;

		var builder = kafkaCacheBuilderProvider.NewRawProducerBuilder(config);
		builder.SetErrorHandler((_, e) => { _logger.LogError("Kafka caches producer error: {Error}", e.Reason); });
		if (configuration.OAuthBearerTokenRefreshHandler is not null)
			builder.SetOAuthBearerTokenRefreshHandler(configuration.OAuthBearerTokenRefreshHandler);

		_producer = builder.BuildRaw();
	}

	public void Dispose() {
		GC.SuppressFinalize(this);
		_cts.Cancel();
		_producer.Flush();
		_producer.Dispose();
	}

	public void Delete<TKey>(string topic, TKey key) => Delete(topic, PersistenceInfo.UnknownPartition, key);

	/// <summary>
	///   Produces a tombstone for <paramref name="key" /> to <paramref name="partition" />;
	///   <see cref="PersistenceInfo.UnknownPartition" /> lets the producer's partitioner choose.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveOptimization)]
	public void Delete<TKey>(string topic, int partition, TKey key) {
		if (_cts.IsCancellationRequested)
			return;

		var keyWriter = ScratchArrayWriterManager<TKey>.Rent();
		try {
			CacheSerde<TKey>.SerializeInto(key, keyWriter);
			var headers = new KafkaHeaders();
			headers.Add(KafkaCaches.ProducerInstanceIdHeaderName, KafkaCaches.InstanceIdBytes);
			// Null/empty value == tombstone (delete).
			RawProduceWithRetry(topic, partition, keyWriter.WrittenSpan, default, in headers);
		}
		finally {
			ScratchArrayWriterManager<TKey>.Return(keyWriter);
		}
	}

	public void Produce<TKey, TCacheValue>(string topic, TKey key, TCacheValue value)
		where TKey : notnull, IEquatable<TKey>
		where TCacheValue : IEnrichable<TCacheValue>
		=> Produce(topic, PersistenceInfo.UnknownPartition, key, value);

	/// <summary>
	///   Produces <paramref name="value" /> to <paramref name="partition" />;
	///   <see cref="PersistenceInfo.UnknownPartition" /> lets the producer's partitioner choose.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveOptimization)]
	public void Produce<TKey, TCacheValue>(string topic, int partition, TKey key, TCacheValue value)
		where TKey : notnull, IEquatable<TKey>
		where TCacheValue : IEnrichable<TCacheValue> {
		if (_cts.IsCancellationRequested)
			return;

		var keyWriter = ScratchArrayWriterManager<TKey>.Rent();
		var valueWriter = ScratchArrayWriterManager<TCacheValue>.Rent();
		try {
			CacheSerde<TKey>.SerializeInto(key, keyWriter);
			CacheSerde<TCacheValue>.SerializeInto(value, valueWriter);

			var headers = new KafkaHeaders();
			headers.Add(KafkaCaches.ProducerInstanceIdHeaderName, KafkaCaches.InstanceIdBytes);
			TCacheValue.Derich(value, ref headers);

			RawProduceWithRetry(topic, partition, keyWriter.WrittenSpan, valueWriter.WrittenSpan, in headers);
		}
		finally {
			ScratchArrayWriterManager<TKey>.Return(keyWriter);
			ScratchArrayWriterManager<TCacheValue>.Return(valueWriter);
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveOptimization)]
	private void RawProduceWithRetry(string topic, int partition, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value,
		in KafkaHeaders headers) {
		// UnknownPartition is -1, which is Partition.Any: the partitioner chooses, as an unpartitioned produce does.
		var target = new Partition(partition);
		for (var i = 0; i < MAX_RETRIES; i++)
			try {
				_producer.RawProduce(topic, target, key, value, in headers);
				break;
			}
			catch (KafkaException e) when (e.Error.Code == ErrorCode.Local_QueueFull) {
				if (i == MAX_RETRIES_MINUS_ONE)
					throw;

				// don't do heavy context change and spread async/await, but don't block the producing thread
				if (ValueSpinWait.SpinUntil(static cts => cts.IsCancellationRequested, BACKOFF_MS, _cts))
					break; // cancellation requested;
			}
	}
}
