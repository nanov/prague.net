namespace Prague.DependencyInjection;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Prague.Core;
using Prague.Core.Utils;

/// <summary>Adds caches to the registry that <c>AddPragueCaches</c> registers.</summary>
public sealed class PragueCachesBuilder {
	/// <summary>
	///   Wraps <paramref name="services"/> and registers the <see cref="IDataCacheRegistry"/> singleton if it is not
	///   registered yet, so packages that build on this one (Kafka) need no separate setup call.
	/// </summary>
	public PragueCachesBuilder(IServiceCollection services) {
		ArgumentNullException.ThrowIfNull(services);
		Services = services;
		services.AddOptions();
		services.TryAddSingleton<IDataCacheRegistry>(sp => {
			var registry = sp.GetRequiredService<IOptions<DataCacheRegistryBuilder>>()
				.Value.Build(sp.GetRequiredService<IOptions<PragueCachesOptions>>().Value.CollectStatistics, sp);
			// A feed (Kafka) completes the load. Without one there is nothing to load, and nobody else would complete it.
			if (services.All(static d => d.ServiceType != typeof(IPragueFeedStatisticsSource)))
				DataCacheRegistryMarshall.SetLoaded(registry, null);
			return registry;
		});
		services.TryAddSingleton<PragueFeedsStatistics>();
	}

	public IServiceCollection Services { get; }

	/// <summary>
	///   Registers <typeparamref name="TCache"/>, and the caches its foreign keys point at, in the registry, and
	///   <typeparamref name="TCache"/> itself as a singleton. Adding a cache twice is a no-op.
	/// </summary>
	public PragueCachesBuilder AddCache<TCache>() where TCache : class, ICacheRegisterable<TCache> {
		Services.Configure<DataCacheRegistryBuilder>(static b => b.Register<TCache>());
		Services.TryAddSingleton(static sp => sp.GetRequiredService<IDataCacheRegistry>().GetCache<TCache>());
		return this;
	}

	/// <summary>
	///   Like <see cref="AddCache{TCache}()"/>, and runs <paramref name="configure"/> on the cache when the registry is
	///   built. Every configure added for one cache runs, in the order added.
	/// </summary>
	public PragueCachesBuilder AddCache<TCache>(Action<IServiceProvider, TCache> configure)
		where TCache : class, ICacheRegisterable<TCache> {
		ArgumentNullException.ThrowIfNull(configure);
		Services.Configure<DataCacheRegistryBuilder>(b => b.Register(configure));
		Services.TryAddSingleton(static sp => sp.GetRequiredService<IDataCacheRegistry>().GetCache<TCache>());
		return this;
	}
}
