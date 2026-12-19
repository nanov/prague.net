namespace Prague.Kafka.Tests.DependencyInjection;

using Nanov.Kafka;
using Prague.Kafka;
using Prague.Kafka.IO;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

/// <summary>What the cache producer and consumer take from <c>ClientSettings</c> and what they default.</summary>
[TestFixture]
public class KafkaClientConfigTests {
	private const string CLUSTER_NAME = "KafkaConfig";
	private const string OPTION_SERVERS = "127.0.0.1:1";

	[Test]
	public async Task NoCompressionInClientSettings_ProducerUsesGzip() {
		var (producer, _) = await BuildConfigs();

		Assert.That(producer["compression.type"], Is.EqualTo("gzip"));
	}

	[TestCase("compression.type")]
	[TestCase("compression.codec")]
	public async Task CompressionInClientSettings_OverridesGzip(string key) {
		var (producer, _) = await BuildConfigs(new() { { key, "lz4" } });

		Assert.That(producer[key], Is.EqualTo("lz4"));
		if (key != "compression.type")
			Assert.That(producer.ContainsKey("compression.type"), Is.False, "gzip must not be added next to the alias");
	}

	[Test]
	public async Task NoServersInClientSettings_BothClientsUseTheBootstrapServersOption() {
		var (producer, consumer) = await BuildConfigs();

		Assert.That(producer["bootstrap.servers"], Is.EqualTo(OPTION_SERVERS));
		Assert.That(consumer["bootstrap.servers"], Is.EqualTo(OPTION_SERVERS));
	}

	[TestCase("bootstrap.servers")]
	[TestCase("metadata.broker.list")]
	public async Task ServersInClientSettings_OverrideTheBootstrapServersOption(string key) {
		const string settingServers = "127.0.0.1:2";
		var (producer, consumer) = await BuildConfigs(new() { { key, settingServers } });

		foreach (var config in new[] { producer, consumer }) {
			Assert.That(config[key], Is.EqualTo(settingServers));
			if (key != "bootstrap.servers")
				Assert.That(config.ContainsKey("bootstrap.servers"), Is.False, "the option must not be added next to the alias");
		}
	}

	private static async Task<(Dictionary<string, string> Producer, Dictionary<string, string> Consumer)> BuildConfigs(
		Dictionary<string, string>? clientSettings = null) {
		var values = new Dictionary<string, string?> { { $"{CLUSTER_NAME}:BootstrapServers", OPTION_SERVERS } };
		foreach (var (k, v) in clientSettings ?? [])
			values[$"{CLUSTER_NAME}:ClientSettings:{k}"] = v;

		var services = new ServiceCollection();
		services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
		services.AddLogging();
		var provider = new CapturingBuilderProvider();
		services.AddSingleton<IKafkaCacheBuilderProvider>(provider);
		services.AddPragueCaches(caches => caches.AddKafka(CLUSTER_NAME, _ => { }, _ => { }));
		await using var sp = services.BuildServiceProvider();

		sp.GetRequiredKeyedService<KafkaCacheProducer>(CLUSTER_NAME);
		var consumer = sp.GetRequiredKeyedService<KafkaCacheConsumer>(CLUSTER_NAME);
		await consumer.ExecuteAsync(new CancellationToken(true));
		await consumer.WaitForCompletionAsync();

		return (provider.ProducerConfig!, provider.ConsumerConfig!);
	}

	private sealed class CapturingBuilderProvider : IKafkaCacheBuilderProvider {
		public Dictionary<string, string>? ProducerConfig { get; private set; }
		public Dictionary<string, string>? ConsumerConfig { get; private set; }

		public RawConsumerBuilder NewRawConsumerBuilder(IEnumerable<KeyValuePair<string, string>> config) {
			ConsumerConfig = config.ToDictionary(kv => kv.Key, kv => kv.Value);
			return new RawConsumerBuilder(config);
		}

		public RawProducerBuilder NewRawProducerBuilder(IEnumerable<KeyValuePair<string, string>> config) {
			ProducerConfig = config.ToDictionary(kv => kv.Key, kv => kv.Value);
			return new RawProducerBuilder(config);
		}
	}
}
