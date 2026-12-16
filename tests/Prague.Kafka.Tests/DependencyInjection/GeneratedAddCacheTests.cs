namespace Prague.Kafka.Tests.DependencyInjection;

using Baseline.Scenario;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>The generated <c>Add{Cache}</c> shorthands behave like the <c>AddCache</c> overloads they forward to.</summary>
[TestFixture]
public class GeneratedAddCacheTests {
	private static ServiceProvider Build(Action<KafkaCacheHandlersBuilder> configure) {
		var services = new ServiceCollection();
		services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
			.AddInMemoryCollection(new Dictionary<string, string?> { { "kafkaCaches:BootstrapServers", "localhost:9092" } })
			.Build());
		services.AddLogging();
		services.AddPragueCaches(caches => caches.AddKafka(configure));
		return services.BuildServiceProvider();
	}

	[Test]
	public void AddInternalCache_UsesTheCacheTopicTemplate() {
		using var sp = Build(b => b.AddInternalBaselineProductCache());

		Assert.That(sp.GetRequiredService<BaselineProductCache>().Topic, Is.EqualTo(BaselineProductCache.TopicNameTemplate));
	}

	[Test]
	public void AddCache_TopicName_UsesThatTopic() {
		using var sp = Build(b => b.AddBaselineProductCache("explicit-products"));

		Assert.That(sp.GetRequiredService<BaselineProductCache>().Topic, Is.EqualTo("explicit-products"));
	}

	[Test]
	public void AddCache_TopicResolver_UsesTheResolvedTopic() {
		using var sp = Build(b => b.AddBaselineProductCache(_ => "resolved-products"));

		Assert.That(sp.GetRequiredService<BaselineProductCache>().Topic, Is.EqualTo("resolved-products"));
	}
}
