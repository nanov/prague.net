namespace Prague.Kafka.Tests.DependencyInjection;

using Baseline.Scenario;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Prague.DependencyInjection;

/// <summary><c>AddKafka</c> reports each consumer to <see cref="PragueFeedsStatistics"/>, which Prague.Api serves.</summary>
[TestFixture]
public class KafkaFeedStatisticsTests {
	private const string Section = "kafkaCaches";
	private const string Other = "otherCluster";

	[Test]
	public void EachConsumer_IsAFeed_WithItsCachesByTopic() {
		var services = new ServiceCollection();
		services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
			.AddInMemoryCollection(new Dictionary<string, string?> {
				{ Section + ":BootstrapServers", "localhost:9092" },
				{ Other + ":BootstrapServers", "localhost:9093" }
			}).Build());
		services.AddLogging();
		services.AddPragueCaches(caches => caches
			.AddKafka(Section, b => b.AddCache<BaselineProductCache, int, BaselineProduct>())
			.AddKafka(Other, b => b.AddCache<BaselineOfferCache, int, BaselineOffer>()));
		using var sp = services.BuildServiceProvider();

		// What resolving each section's consumer does, without starting it.
		var kafka = sp.GetRequiredService<KafkaCachesStatistics>();
		foreach (var section in new[] { Section, Other })
			kafka.GetOrAddConsumer(section).AddCaches(sp.GetRequiredKeyedService<KafkaCacheHandlers>(section));
		sp.GetRequiredService<BaselineProductCache>().AddOrUpdate(new BaselineProduct { Id = 1 });

		var feeds = sp.GetRequiredService<PragueFeedsStatistics>().Collect().OrderBy(f => f.Name).ToArray();

		Assert.Multiple(() => {
			Assert.That(feeds.Select(f => f.Name), Is.EqualTo(new[] { Section, Other }.Order()));
			Assert.That(feeds.Select(f => f.Kind), Is.All.EqualTo("kafka"));
			var products = feeds.Single(f => f.Name == Section).Caches.Single();
			Assert.That(products.Source, Is.EqualTo("baseline-products"));
			Assert.That(products.LiveSize, Is.EqualTo(1));
			Assert.That(feeds.Single(f => f.Name == Other).Caches.Single().Source, Is.EqualTo("baseline-offers"));
		});
	}

	[Test]
	public void AddKafkaTwice_RegistersTheSourceOnce() {
		var services = new ServiceCollection();
		services.AddPragueCaches(caches => caches.AddKafka(Section, _ => { }).AddKafka(Other, _ => { }));

		Assert.That(services.Count(d => d.ServiceType == typeof(IPragueFeedStatisticsSource)), Is.EqualTo(1));
	}
}
