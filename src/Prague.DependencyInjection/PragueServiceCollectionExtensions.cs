namespace Microsoft.Extensions.DependencyInjection;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Prague.Core;
using Prague.DependencyInjection;

public static class PragueServiceCollectionExtensions {
	/// <summary>
	///   Registers the <see cref="IDataCacheRegistry"/> singleton and the caches <paramref name="configure"/> adds.
	///   Repeated calls add to the same registry, and any package that builds on it (Kafka) calls this too.
	/// </summary>
	public static IServiceCollection AddPragueCaches(this IServiceCollection services,
		Action<PragueCachesBuilder>? configure = null, Action<PragueCachesOptions>? options = null) {
		ArgumentNullException.ThrowIfNull(services);
		services.AddOptions();
		if (options is not null)
			services.Configure(options);

		services.TryAddSingleton<IDataCacheRegistry>(static sp => sp.GetRequiredService<IOptions<DataCacheRegistryBuilder>>()
			.Value.Build(sp.GetRequiredService<IOptions<PragueCachesOptions>>().Value.CollectStatistics, sp));

		configure?.Invoke(new PragueCachesBuilder(services));
		return services;
	}
}
