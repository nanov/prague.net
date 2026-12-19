namespace Prague.DI.Tests;

using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Prague.Core;

[TestFixture]
public class AddPragueCachesTests {
	[Test]
	public void AddCache_RegistersRegistryAndCacheSingleton() {
		using var sp = new ServiceCollection()
			.AddPragueCaches(c => c.AddCache<DiOrderCache>())
			.BuildServiceProvider();

		var registry = sp.GetRequiredService<IDataCacheRegistry>();
		var cache = sp.GetRequiredService<DiOrderCache>();

		Assert.That(cache, Is.SameAs(registry.GetCache<DiOrderCache>()));
		Assert.That(sp.GetRequiredService<DiOrderCache>(), Is.SameAs(cache));
	}

	[Test]
	public void AddCache_PullsForeignKeyTargetsIntoRegistry() {
		using var sp = new ServiceCollection()
			.AddPragueCaches(c => c.AddCache<DiOrderCache>())
			.BuildServiceProvider();

		var registry = sp.GetRequiredService<IDataCacheRegistry>();

		Assert.That(registry.GetCache<DiCustomerCache>(), Is.Not.Null);
		Assert.That(sp.GetService<DiCustomerCache>(), Is.Null, "Only caches added explicitly are DI singletons.");
	}

	[Test]
	public void RepeatedCalls_AddToOneRegistry() {
		var services = new ServiceCollection()
			.AddPragueCaches(c => c.AddCache<DiCustomerCache>())
			.AddPragueCaches(c => c.AddCache<DiOrderCache>());
		using var sp = services.BuildServiceProvider();

		var registry = sp.GetRequiredService<IDataCacheRegistry>();

		Assert.That(services.Count(d => d.ServiceType == typeof(IDataCacheRegistry)), Is.EqualTo(1));
		Assert.That(sp.GetRequiredService<DiCustomerCache>(), Is.SameAs(registry.GetCache<DiCustomerCache>()));
		Assert.That(sp.GetRequiredService<DiOrderCache>(), Is.SameAs(registry.GetCache<DiOrderCache>()));
	}

	[Test]
	public void AddCache_Twice_RegistersOneSingleton() {
		var services = new ServiceCollection()
			.AddPragueCaches(c => c.AddCache<DiOrderCache>().AddCache<DiOrderCache>());

		Assert.That(services.Count(d => d.ServiceType == typeof(DiOrderCache)), Is.EqualTo(1));
	}

	[Test]
	public void EveryConfigure_RunsOnce_InOrder() {
		var calls = new List<string>();
		using var sp = new ServiceCollection()
			.AddPragueCaches(c => c
				.AddCache<DiOrderCache>()
				.AddCache<DiOrderCache>((_, _) => calls.Add("first")))
			.AddPragueCaches(c => c.AddCache<DiOrderCache>((_, _) => calls.Add("second")))
			.BuildServiceProvider();

		sp.GetRequiredService<DiOrderCache>();
		sp.GetRequiredService<IDataCacheRegistry>();

		Assert.That(calls, Is.EqualTo(new[] { "first", "second" }));
	}

	[Test]
	public void Configure_ReceivesTheRegisteredCacheAndProvider() {
		DiOrderCache? configured = null;
		IServiceProvider? provider = null;
		using var sp = new ServiceCollection()
			.AddPragueCaches(c => c.AddCache<DiOrderCache>((p, cache) => {
				provider = p;
				configured = cache;
			}))
			.BuildServiceProvider();

		var cache = sp.GetRequiredService<DiOrderCache>();

		Assert.That(configured, Is.SameAs(cache));
		Assert.That(provider, Is.Not.Null);
	}

	[TestCase(true)]
	[TestCase(false)]
	public void CollectStatistics_ReachesTheRegistry(bool collect) {
		using var sp = new ServiceCollection()
			.AddPragueCaches(c => c.AddCache<DiCustomerCache>(), o => o.CollectStatistics = collect)
			.BuildServiceProvider();

		var cache = sp.GetRequiredService<DiCustomerCache>();
		cache.AddOrUpdate(new DiCustomer { CustomerId = 1, Name = "a" });

		Assert.That(cache.Statistics.LiveSize, Is.EqualTo(collect ? 1UL : 0UL));
	}

	[Test]
	public void NoCaches_StillResolvesAnEmptyRegistry() {
		using var sp = new ServiceCollection().AddPragueCaches().BuildServiceProvider();

		Assert.That(sp.GetRequiredService<IDataCacheRegistry>().GetCaches(), Is.Empty);
	}
}
