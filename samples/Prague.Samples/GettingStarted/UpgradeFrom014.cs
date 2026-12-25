// docs: every code block of www/docs/articles/getting-started/upgrade-from-0.14.md — the registration, options,
// namespaces, generated shorthands, polymorphic members and feed statistics as they look after the upgrade.
// The MessagePack formatter block is Advanced/KafkaIntegration.cs#messagepack-resolver: the serializer options are
// process-wide and can be set only once per test run.
namespace Prague.Samples.GettingStarted;

#region upgrade-usings
using Microsoft.Extensions.DependencyInjection;   // AddPragueCaches, AddKafka
using Prague.Core;                                // ICacheAfterHandler<,> and UpdateType (were in Prague.Kafka)
using Prague.DependencyInjection;                 // PragueCachesOptions, PragueFeedsStatistics
#endregion
using MessagePack;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Prague.Kafka;
using Prague.Kafka.Options;
using Prague.Samples.Models;

#region upgrade-union-tag
[MessagePackObject]
[UnionTag<CardPayment>(0)]
[UnionTag<BankTransfer>(1)]
public interface IPaymentMethod { }

[MessagePackObject]
public sealed class CardPayment : IPaymentMethod {
	[Key(0)] public string Last4 { get; set; } = "";
}

[MessagePackObject]
public sealed class BankTransfer : IPaymentMethod {
	[Key(0)] public string Iban { get; set; } = "";
}

[MessagePackObject]
public sealed class PaymentRecord {
	[Key(0)] public string OrderId { get; set; } = "";
	[Key(1)] public IPaymentMethod? Method { get; set; }   // declared as an interface: needs the [UnionTag]s above
}
#endregion

[TestFixture]
public class UpgradeFrom014 {
	private static ServiceCollection NewServices(params (string Key, string Value)[] pairs) {
		var services = new ServiceCollection();
		services.AddLogging();
		services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
			.AddInMemoryCollection(pairs.Append(("kafkaCaches:BootstrapServers", "kafka:9092")).ToDictionary(p => p.Item1, p => (string?)p.Item2))
			.Build());
		return services;
	}

	[Test]
	public void Registration() {
		var services = NewServices();

		#region upgrade-registration
		services.AddPragueCaches(caches => caches.AddKafka("kafkaCaches",   // same arguments AddKafkaCaches took
			o => o.ClientSettings["client.id"] = "orders-view",
			b => b.AddCache<OrderCache, string, Order>()));
		#endregion

		using var provider = services.BuildServiceProvider();
		Assert.That(provider.GetRequiredService<OrderCache>(), Is.SameAs(provider.GetRequiredService<IDataCacheRegistry>().GetCache<OrderCache>()));
	}

	[Test]
	public void StatisticsOptions() {
		var services = NewServices();

		#region upgrade-statistics
		services.AddPragueCaches(
			caches => caches.AddKafka(b => b.AddCache<OrderCache, string, Order>()),
			options => options.CollectStatistics = true);                  // per-cache operation counters (default true)
		services.Configure<KafkaCachesGlobalOptions>(o =>
			o.KafkaStatisticsEnabled = true);                              // librdkafka statistics (default true)
		#endregion

		using var provider = services.BuildServiceProvider();
		Assert.That(provider.GetRequiredService<IOptions<PragueCachesOptions>>().Value.CollectStatistics, Is.True);
		Assert.That(provider.GetRequiredService<IOptions<KafkaCachesGlobalOptions>>().Value.KafkaStatisticsEnabled, Is.True);
	}

	[Test]
	public void GeneratedShorthands() {
		var services = NewServices(("kafkaCaches:Vars:env", "prod"), ("productsTopic", "products.v2"));

		#region upgrade-shorthands
		services.AddPragueCaches(caches => caches.AddKafka(b => {
			b.AddOrderCache();                                             // topic from [DataCacheTopic]
			b.AddCustomerCache("customers.[v:env]");                       // a topic template
			b.AddProductCache(sp => sp.GetRequiredService<IConfiguration>()["productsTopic"]!);   // resolved from DI
			b.AddInternalShipmentCache();                                  // in the registry, not consumed
		}));
		#endregion

		using var provider = services.BuildServiceProvider();
		Assert.Multiple(() => {
			Assert.That(provider.GetRequiredService<OrderCache>().Topic, Is.EqualTo("orders.prod"));
			Assert.That(provider.GetRequiredService<CustomerCache>().Topic, Is.EqualTo("customers.prod"));
			Assert.That(provider.GetRequiredService<ProductCache>().Topic, Is.EqualTo("products.v2"));
			Assert.That(provider.GetRequiredService<ShipmentCache>(), Is.Not.Null);
		});
	}

	[Test]
	public void PolymorphicMemberRoundTrips() {
		var sent = new PaymentRecord { OrderId = "ORD-001", Method = new BankTransfer { Iban = "GB33BUKB20201555555555" } };

		var bytes = MessagePackSerializer.Serialize(sent, PragueMessagePack.Options);
		var back = MessagePackSerializer.Deserialize<PaymentRecord>(bytes, PragueMessagePack.Options);

		Assert.That(back.Method, Is.TypeOf<BankTransfer>());
		Assert.That(((BankTransfer)back.Method!).Iban, Is.EqualTo("GB33BUKB20201555555555"));
	}

	[Test]
	public void CountSlots() {
		var registry = new DataCacheRegistryBuilder().Register<OrderCache>().Build();
		var customers = registry.GetCache<CustomerCache>();
		customers.AddOrUpdate(new Customer { Id = 42, Email = "ada@example.com", Country = "GB", Tier = CustomerTier.Gold, Name = "Ada" });

		#region upgrade-count-slot
		QueryResults<JoinResult<Customer, JoinCount<Order>>> rows =   // was QueryResults<JoinResult<Customer, int>>
			customers.Query().CountJoinWithOrder().Execute();

		foreach (var row in rows) {
			int orders = row.OrderCount;                              // or row.Right; converts to int as before
			Console.WriteLine($"{row.Customer.Name}: {orders}");
		}
		#endregion

		Assert.That(rows[0].OrderCount, Is.EqualTo(0));
	}

	[Test]
	public void FeedStatistics() {
		var services = NewServices();
		services.AddPragueCaches(caches => caches.AddKafka(b => b.AddCache<OrderCache, string, Order>()));
		using var provider = services.BuildServiceProvider();

		#region upgrade-feeds
		var feeds = provider.GetRequiredService<PragueFeedsStatistics>().Collect();   // was KafkaCachesStatistics.Consumers
		foreach (var feed in feeds)
			foreach (var cache in feed.Caches)
				Console.WriteLine($"{feed.Kind} {feed.Name} {cache.Source}: {cache.LiveSize} rows, loaded in {feed.InitialLoadTime}");
		#endregion

		Assert.That(feeds, Is.Empty, "a Kafka feed reports once its consumer exists, i.e. after the host starts");
	}
}
