namespace Microsoft.Extensions.DependencyInjection;

using Prague.Core;
using Prague.DependencyInjection;

public static class PragueServiceCollectionExtensions {
	/// <summary>
	///   Registers the <see cref="IDataCacheRegistry"/> singleton and the caches <paramref name="configure"/> adds.
	///   Repeated calls add to the same registry. Feeds plug into the builder, e.g. <c>c.AddKafka(...)</c> from Prague.Kafka.
	/// </summary>
	public static IServiceCollection AddPragueCaches(this IServiceCollection services,
		Action<PragueCachesBuilder>? configure = null, Action<PragueCachesOptions>? options = null) {
		var builder = new PragueCachesBuilder(services);
		if (options is not null)
			services.Configure(options);

		configure?.Invoke(builder);
		return services;
	}
}
