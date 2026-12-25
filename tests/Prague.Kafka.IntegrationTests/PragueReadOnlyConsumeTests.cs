namespace Prague.Kafka.IntegrationTests;

using Core;
using MessagePack;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[DataCache]
[DataCacheTopic("ro-consumed")]
[PragueReadOnly]
[MessagePackObject]
public partial class RoConsumed : IDataCacheItem<int, RoConsumed> {
	[Key(0)] [DataCacheKey] public int Id { get; set; }
	[Key(1)] public string Name { get; set; } = "";
}

/// <summary>
///   A <c>[PragueReadOnly]</c> cache has no public writes, but the consumer still fills it: the initial load,
///   live updates and tombstones all reach it through the explicitly implemented <c>IDataCache</c> writes.
/// </summary>
[TestFixture]
public class PragueReadOnlyConsumeTests {
	private string _topic = "";
	private ServiceProvider? _sp;

	[SetUp]
	public async Task Setup() {
		_topic = "ro-consumed-" + Guid.NewGuid().ToString("N")[..8];
		await DualKafkaClusterFixture.CreateTopicAsync(DualKafkaClusterFixture.BootstrapServersA, _topic);
	}

	[TearDown]
	public async Task TearDown() {
		if (_sp is null)
			return;
		foreach (var h in _sp.GetServices<IHostedService>())
			try { await h.StopAsync(CancellationToken.None); } catch { }
		await _sp.DisposeAsync();
		_sp = null;
	}

	private void Produce(int id, string? name) {
		using var producer = DualKafkaClusterFixture.NewProducer(DualKafkaClusterFixture.BootstrapServersA);
		producer.Produce(_topic, new Nanov.Kafka.Message<byte[], byte[]> {
			Key = MessagePackSerializer.Serialize(id),
			Value = name is null ? null! : MessagePackSerializer.Serialize(new RoConsumed { Id = id, Name = name })
		});
		producer.Flush(TimeSpan.FromSeconds(5));
	}

	[Test]
	public async Task Consumer_FillsUpdatesAndDeletes_AReadOnlyCache() {
		Produce(1, "a");
		Produce(2, "b");

		var services = new ServiceCollection();
		services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
			.AddInMemoryCollection(new Dictionary<string, string?> {
				{ "kafkaCaches:BootstrapServers", DualKafkaClusterFixture.BootstrapServersA },
				{ "kafkaCaches:ClientSettings:group.id", Guid.NewGuid().ToString() }
			}).Build());
		services.AddLogging();
		services.AddPragueCaches(caches => caches.AddKafka(b => b.AddCache<RoConsumedCache, int, RoConsumed>(_topic)));
		_sp = services.BuildServiceProvider();

		using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
		foreach (var h in _sp.GetServices<IHostedService>())
			await h.StartAsync(cts.Token);
		await _sp.GetRequiredService<IDataCacheRegistry>().LoadingCompletion.WaitAsync(cts.Token);

		var cache = _sp.GetRequiredService<IDataCacheRegistry>().GetCache<RoConsumedCache>();
		Assert.That(cache.Cache.Count, Is.EqualTo(2), "initial load");

		Produce(1, "a2");
		Produce(2, null);
		await WaitUntil(() => cache.Cache.Count == 1 && cache.TryGet(1, out var v) && v.Name == "a2", cts.Token);

		Assert.That(cache.TryGet(2, out _), Is.False, "tombstone removed the key");
	}

	private static async Task WaitUntil(Func<bool> condition, CancellationToken ct) {
		while (!condition()) {
			ct.ThrowIfCancellationRequested();
			await Task.Delay(50, ct);
		}
	}
}
