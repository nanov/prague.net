namespace Prague.Kafka.Tests.DependencyInjection;

using Baseline.Scenario;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Prague.Core;
using Prague.Kafka.Options;

/// <summary>
///   Calling <c>AddKafka</c> more than once must compose: one consumer per section, each cache registered
///   once, and the caches of every call consumed. Generated per-client registration methods
///   (<c>AddPrague{Client}Caches</c>) rely on this when an app calls several of them with overlapping caches.
/// </summary>
[TestFixture]
public class AddKafkaRepeatedCallTests {
	private const string Section = "kafkaCaches";
	private const string Other = "otherCluster";

	private static ServiceCollection NewServices() {
		var services = new ServiceCollection();
		services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
			.AddInMemoryCollection(new Dictionary<string, string?> {
				{ Section + ":BootstrapServers", "localhost:9092" },
				{ Other + ":BootstrapServers", "localhost:9093" }
			}).Build());
		services.AddLogging();
		return services;
	}

	private static string[] Topics(ServiceProvider sp, string section)
		=> sp.GetRequiredKeyedService<KafkaCacheHandlers>(section).Handlers.Keys.Order().ToArray();

	private sealed class CountingAfterHandler : ICacheAfterHandler<int, BaselineProduct> {
		public ValueTask Handle(UpdateType updateType, int key, BaselineProduct? newValue, BaselineProduct? oldValue)
			=> ValueTask.CompletedTask;
	}

	[Test]
	public void TwoCalls_SameSection_DifferentCaches_BothCachesGetAHandler() {
		var services = NewServices();
		services.AddPragueCaches(caches => caches.AddKafka(Section, b => b.AddCache<BaselineProductCache, int, BaselineProduct>()));
		services.AddPragueCaches(caches => caches.AddKafka(Section, b => b.AddCache<BaselineOfferCache, int, BaselineOffer>()));

		using var sp = services.BuildServiceProvider();

		Assert.Multiple(() => {
			Assert.That(Topics(sp, Section), Is.EqualTo(new[] { "baseline-offers", "baseline-products" }));
			Assert.That(sp.GetRequiredService<IDataCacheRegistry>().GetCache<BaselineProductCache>(), Is.Not.Null);
			Assert.That(sp.GetRequiredService<IDataCacheRegistry>().GetCache<BaselineOfferCache>(), Is.Not.Null);
		});
	}

	[Test]
	public void TwoCalls_SameSection_OverlappingCaches_EachCacheHandledOnce() {
		var services = NewServices();
		services.AddPragueCaches(caches => caches.AddKafka(Section, b => {
			b.AddCache<BaselineProductCache, int, BaselineProduct>();
			b.AddCache<BaselineOfferCache, int, BaselineOffer>();
		}));
		services.AddPragueCaches(caches => caches.AddKafka(Section, b => {
			b.AddCache<BaselineOfferCache, int, BaselineOffer>();
			b.AddCache<BaselineProductInfoCache, int, BaselineProductInfo>();
		}));

		using var sp = services.BuildServiceProvider();

		Assert.That(Topics(sp, Section),
			Is.EqualTo(new[] { "baseline-offers", "baseline-product-infos", "baseline-products" }));
	}

	[Test]
	public void TwoCalls_SameSection_OneConsumerCluster() {
		var services = NewServices();
		services.AddPragueCaches(caches => caches.AddKafka(Section, b => b.AddCache<BaselineProductCache, int, BaselineProduct>()));
		services.AddPragueCaches(caches => caches.AddKafka(Section, b => b.AddCache<BaselineOfferCache, int, BaselineOffer>()));

		using var sp = services.BuildServiceProvider();

		Assert.That(sp.GetRequiredService<IOptions<KafkaCachesGlobalOptions>>().Value.ClusterNames,
			Is.EquivalentTo(new[] { Section }));
	}

	[Test]
	public void TwoCalls_SameSection_OptionDelegatesStack_AndConfigIsBoundOnce() {
		var services = NewServices();
		services.AddPragueCaches(caches => caches.AddKafka(Section, (o, _) => o.BootstrapServers = "from-first-call",
			b => b.AddCache<BaselineProductCache, int, BaselineProduct>()));
		services.AddPragueCaches(caches => caches.AddKafka(Section, (o, _) => o.Vars["second"] = "yes",
			b => b.AddCache<BaselineOfferCache, int, BaselineOffer>()));

		using var sp = services.BuildServiceProvider();
		var opts = sp.GetRequiredService<IOptionsMonitor<KafkaCachesOptions>>().Get(Section);

		Assert.Multiple(() => {
			Assert.That(opts.BootstrapServers, Is.EqualTo("from-first-call"),
				"A second call must not re-bind IConfiguration over the first call's delegate.");
			Assert.That(opts.Vars.GetValueOrDefault("second"), Is.EqualTo("yes"));
		});
	}

	[Test]
	public void SameCacheTwice_InOneCall_IsIdempotent_AndReturnsTheSameBuilder() {
		var services = NewServices();
		KafkaCacheHandlerBuilder<BaselineProductCache, int, BaselineProduct>? first = null, second = null;
		services.AddPragueCaches(caches => caches.AddKafka(Section, b => {
			first = b.AddCache<BaselineProductCache, int, BaselineProduct>();
			second = b.AddCache<BaselineProductCache, int, BaselineProduct>();
		}));

		using var sp = services.BuildServiceProvider();

		Assert.Multiple(() => {
			Assert.That(second, Is.SameAs(first));
			Assert.That(Topics(sp, Section), Is.EqualTo(new[] { "baseline-products" }));
		});
	}

	[Test]
	public void SameCacheTwice_WithTopicsThatResolveEqual_IsIdempotent() {
		var services = NewServices();
		var prefix = "baseline-";
		services.AddPragueCaches(caches => caches.AddKafka(Section, b => {
			// Two capturing lambdas: equal topics, different delegate instances.
			b.AddCache<BaselineProductCache, int, BaselineProduct>(_ => prefix + "products");
			b.AddCache<BaselineProductCache, int, BaselineProduct>(_ => prefix + "products");
			// The template, and a literal equal to it.
			b.AddCache<BaselineOfferCache, int, BaselineOffer>();
			b.AddCache<BaselineOfferCache, int, BaselineOffer>("baseline-offers");
		}));

		using var sp = services.BuildServiceProvider();

		Assert.That(Topics(sp, Section), Is.EqualTo(new[] { "baseline-offers", "baseline-products" }));
	}

	[Test]
	public void SameCacheTwice_WithDifferentTopics_ThrowsAtStartupNamingBothTopics() {
		var services = NewServices();
		services.AddPragueCaches(caches => caches.AddKafka(Section, b => {
			b.AddCache<BaselineProductCache, int, BaselineProduct>();
			b.AddCache<BaselineProductCache, int, BaselineProduct>("elsewhere");
		}));

		using var sp = services.BuildServiceProvider();

		var ex = Assert.Throws<InvalidOperationException>(() => sp.GetRequiredService<IDataCacheRegistry>());
		Assert.That(ex!.Message, Does.Contain(nameof(BaselineProductCache))
			.And.Contain("baseline-products").And.Contain("elsewhere"));
	}

	[Test]
	public void SameCacheTwice_WithTypedAfterHandler_RegistersTheHandlerOnce() {
		var services = NewServices();
		services.AddPragueCaches(caches => caches.AddKafka(Section,
			b => b.AddCache<BaselineProductCache, int, BaselineProduct>().WithAfterHandler<CountingAfterHandler>()));
		services.AddPragueCaches(caches => caches.AddKafka(Section,
			b => b.AddCache<BaselineProductCache, int, BaselineProduct>().WithAfterHandler<CountingAfterHandler>()));

		using var sp = services.BuildServiceProvider();

		Assert.That(sp.GetServices<ICacheAfterHandler<int, BaselineProduct>>().Count(), Is.EqualTo(1));
	}

	[Test]
	public void SameCache_AsInternalAndConsumed_Throws() {
		var services = NewServices();
		services.AddPragueCaches(caches => caches.AddKafka(Section, b => b.AddInternalCache<BaselineProductCache, int, BaselineProduct>()));

		Assert.Throws<InvalidOperationException>(() =>
			services.AddPragueCaches(caches => caches.AddKafka(Section, b => b.AddCache<BaselineProductCache, int, BaselineProduct>())));
	}

	[Test]
	public void SameCache_InTwoSections_ThrowsAtRegistration() {
		var services = NewServices();
		services.AddPragueCaches(caches => caches.AddKafka(Section, b => b.AddCache<BaselineProductCache, int, BaselineProduct>()));

		var ex = Assert.Throws<InvalidOperationException>(() =>
			services.AddPragueCaches(caches => caches.AddKafka(Other, b => b.AddCache<BaselineProductCache, int, BaselineProduct>())));

		Assert.That(ex!.Message, Does.Contain(nameof(BaselineProductCache))
			.And.Contain(Section).And.Contain(Other));
	}

	[Test]
	public void TwoCaches_OneTopic_OneSection_ThrowsNamingBothCachesAndTheTopic() {
		var services = NewServices();
		services.AddPragueCaches(caches => caches.AddKafka(Section, b => {
			b.AddCache<BaselineProductCache, int, BaselineProduct>("shared-[v:env]");
			b.AddCache<BaselineOfferCache, int, BaselineOffer>("shared-[v:env]");
		}));
		services.Configure<KafkaCachesOptions>(Section, o => o.Vars["env"] = "prod");

		using var sp = services.BuildServiceProvider();

		var ex = Assert.Throws<InvalidOperationException>(() => Topics(sp, Section));
		Assert.That(ex!.Message, Does.Contain(nameof(BaselineProductCache))
			.And.Contain(nameof(BaselineOfferCache)).And.Contain("shared-prod"));
	}

	[TestCase(true)]
	[TestCase(false)]
	public void PlainAddCache_AndKafka_SameCache_KeepsTheKafkaTopic(bool plainFirst) {
		var services = NewServices();
		if (plainFirst)
			services.AddPragueCaches(caches => caches.AddCache<BaselineProductCache>());
		services.AddPragueCaches(caches => caches.AddKafka(Section, b =>
			b.AddCache<BaselineProductCache, int, BaselineProduct>("products-[v:env]")));
		if (!plainFirst)
			services.AddPragueCaches(caches => caches.AddCache<BaselineProductCache>());
		services.Configure<KafkaCachesOptions>(Section, o => o.Vars["env"] = "prod");

		using var sp = services.BuildServiceProvider();

		Assert.Multiple(() => {
			Assert.That(sp.GetRequiredService<BaselineProductCache>().Topic, Is.EqualTo("products-prod"));
			Assert.That(services.Count(d => d.ServiceType == typeof(BaselineProductCache)), Is.EqualTo(1));
		});
	}

	[Test]
	public void CacheStatistics_AndKafkaStatistics_AreSeparateSwitches() {
		var services = NewServices();
		services.AddPragueCaches(
			caches => caches.AddKafka(Section, b => b.AddCache<BaselineProductCache, int, BaselineProduct>()),
			o => o.CollectStatistics = false);

		using var sp = services.BuildServiceProvider();

		Assert.Multiple(() => {
			Assert.That(sp.GetRequiredService<IOptions<Prague.DependencyInjection.PragueCachesOptions>>().Value.CollectStatistics,
				Is.False);
			Assert.That(sp.GetRequiredService<IOptions<KafkaCachesGlobalOptions>>().Value.KafkaStatisticsEnabled, Is.True);
		});
	}
}
