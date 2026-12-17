namespace Prague.Kafka.Tests.DependencyInjection;

using Nanov.Kafka;
using Prague.Kafka;
using Prague.Kafka.IO;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

[TestFixture]
public class KafkaCacheProducerConfigTests {
	private const string CLUSTER_NAME = "KafkaConfig";

	[Test]
	public async Task NoCompressionInClientSettings_ProducerUsesGzip() {
		var config = await BuildProducerConfig();

		Assert.That(config["compression.type"], Is.EqualTo("gzip"));
	}

	[TestCase("compression.type")]
	[TestCase("compression.codec")]
	public async Task CompressionInClientSettings_OverridesGzip(string key) {
		var config = await BuildProducerConfig(new() { { $"{CLUSTER_NAME}:ClientSettings:{key}", "lz4" } });

		Assert.That(config[key], Is.EqualTo("lz4"));
		if (key != "compression.type")
			Assert.That(config.ContainsKey("compression.type"), Is.False, "gzip must not be added next to the alias");
	}

	private static async Task<Dictionary<string, string>> BuildProducerConfig(Dictionary<string, string?>? settings = null) {
		var values = new Dictionary<string, string?> { { $"{CLUSTER_NAME}:BootstrapServers", "127.0.0.1:1" } };
		foreach (var (k, v) in settings ?? [])
			values[k] = v;

		var services = new ServiceCollection();
		services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
		services.AddLogging();
		var provider = new CapturingBuilderProvider();
		services.AddSingleton<IKafkaCacheBuilderProvider>(provider);
		services.AddPragueCaches(caches => caches.AddKafka(CLUSTER_NAME, _ => { }, _ => { }));
		await using var sp = services.BuildServiceProvider();

		sp.GetRequiredKeyedService<KafkaCacheProducer>(CLUSTER_NAME);

		return provider.ProducerConfig!;
	}

	private sealed class CapturingBuilderProvider : IKafkaCacheBuilderProvider {
		public Dictionary<string, string>? ProducerConfig { get; private set; }

		public RawConsumerBuilder NewRawConsumerBuilder(IEnumerable<KeyValuePair<string, string>> config)
			=> new(config);

		public RawProducerBuilder NewRawProducerBuilder(IEnumerable<KeyValuePair<string, string>> config) {
			ProducerConfig = config.ToDictionary(kv => kv.Key, kv => kv.Value);
			return new RawProducerBuilder(config);
		}
	}
}
