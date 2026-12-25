namespace Prague.Kafka.IntegrationTests;

using Core;
using Entities;
using Nanov.Kafka;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

/// <summary>A <c>[PragueCacheSource]</c> cache through a broker: one service writes and edits, another reads what it produced.</summary>
[TestFixture]
public class CacheSourceTests {
	private readonly List<ServiceProvider> _providers = new();
	private string _topic = "";

	[SetUp]
	public async Task Setup() {
		_topic = $"it-cache-source-{Guid.NewGuid():N}";
		await DualKafkaClusterFixture.CreateTopicAsync(DualKafkaClusterFixture.BootstrapServersA, _topic);
	}

	[TearDown]
	public async Task TearDown() {
		foreach (var provider in _providers) {
			await provider.GetRequiredService<IHostedService>().StopAsync(CancellationToken.None);
			await provider.DisposeAsync();
		}
		_providers.Clear();
	}

	[Test]
	public async Task Rows_edits_and_deletes_reach_another_service() {
		var writer = await StartAsync();
		var before = DateTime.UtcNow.AddSeconds(-5);
		writer.AddOrUpdateAndProduce(new ReadingRow { Id = 1, Name = "first", Origin = "lab", Points = [new ReadingPoint { Value = 1 }] });
		writer.AddOrUpdateAndProduce(new ReadingRow { Id = 2, Name = "gone" });
		writer.TryGet(1, out var row);
		var update = row!.ToUpdate();
		update.Points[0].Value = 10;
		update.Points.Add(new ReadingPointUpdate { Value = 20 });
		writer.AddOrUpdateAndProduce(update, static (next, current) => next.Name = current!.Name + "+");
		writer.RemoveAndProduce(2);

		_topic = await CopiedAsync(_topic, records: 4);
		var reader = await StartAsync();
		ReadingRow? read = null;
		Assert.That(() => reader.TryGet(1, out read) && read.Name == "first+" && !reader.TryGet(2, out _), Is.True.After(15_000, 100));

		Assert.That(read, Is.TypeOf<ReadingRow>());
		Assert.That(read!.Points.Count, Is.EqualTo(2));
		Assert.That(read.Points[0].Value, Is.EqualTo(10));
		Assert.That(read.Points[1].Value, Is.EqualTo(20));
		Assert.That(read.Origin, Is.EqualTo("lab"));
		Assert.That(read.WrittenAt, Is.GreaterThan(before));
		Assert.That(read.__PragueMetadata__.Partition, Is.Zero);
	}

	/// <summary>A nil, which is also what a derived class of a newer producer reads as, neither stops the consumer nor the load.</summary>
	[Test]
	public async Task A_message_without_a_row_is_skipped_while_loading_and_live() {
		using var producer = DualKafkaClusterFixture.NewProducer(DualKafkaClusterFixture.BootstrapServersA);
		Task ProduceAsync(byte id, byte[] value) => producer.ProduceAsync(_topic, new Message<byte[], byte[]> { Key = [0xD2, 0, 0, 0, id], Value = value });
		await ProduceAsync(1, [0xC0]);
		await ProduceAsync(2, [0x91, 0x02]);
		var cache = await StartAsync();
		Assert.That((cache.TryGet(1, out _), cache.TryGet(2, out _)), Is.EqualTo((false, true)));

		await ProduceAsync(3, [0xC0]);
		await ProduceAsync(4, [0x91, 0x04]);
		Assert.That(() => cache.TryGet(4, out _), Is.True.After(15_000, 100));
		Assert.That(cache.TryGet(3, out _), Is.False);
	}

	/// <summary>The records in another topic, as another process wrote them: a consumer skips what its own process produced.</summary>
	private static async Task<string> CopiedAsync(string from, int records) {
		var to = from + "-copy";
		await DualKafkaClusterFixture.CreateTopicAsync(DualKafkaClusterFixture.BootstrapServersA, to);
		using var consumer = DualKafkaClusterFixture.NewConsumer(DualKafkaClusterFixture.BootstrapServersA);
		using var producer = DualKafkaClusterFixture.NewProducer(DualKafkaClusterFixture.BootstrapServersA);
		consumer.Assign(new TopicPartitionOffset(from, 0, Offset.Beginning));
		var deadline = DateTime.UtcNow.AddSeconds(20);
		for (var copied = 0; copied < records;) {
			Assert.That(DateTime.UtcNow, Is.LessThan(deadline), $"{copied} of {records} records were produced");
			var result = consumer.Consume(TimeSpan.FromMilliseconds(200));
			if (result is null || result.IsPartitionEOF)
				continue;
			var headers = new Headers();
			foreach (var header in result.Message.Headers)
				if (header.Key != "X-Producer-Id")
					headers.Add(header.Key, header.GetValueBytes());
			await producer.ProduceAsync(to, new Message<byte[], byte[]> { Key = result.Message.Key, Value = result.Message.Value, Headers = headers });
			copied++;
		}
		return to;
	}

	private async Task<ReadingRowCache> StartAsync() {
		var services = new ServiceCollection();
		services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
			["KafkaConfig:BootstrapServers"] = DualKafkaClusterFixture.BootstrapServersA,
			["KafkaConfig:ClientSettings:group.id"] = Guid.NewGuid().ToString()
		}).Build());
		services.AddLogging();
		services.AddPragueCaches(caches => caches.AddKafka("KafkaConfig", b => b.AddReadingRowCache(_topic)));
		var provider = services.BuildServiceProvider();
		_providers.Add(provider);
		using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
		await provider.GetRequiredService<IHostedService>().StartAsync(cts.Token);
		return provider.GetRequiredService<ReadingRowCache>();
	}
}
