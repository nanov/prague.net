namespace Microsoft.Extensions.DependencyInjection;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Prague.DependencyInjection;
using Prague.Kafka;
using Prague.Kafka.IO;
using Prague.Kafka.Options;

/// <summary>Feeds caches from Kafka: <c>services.AddPragueCaches(c =&gt; c.AddKafka("section", k =&gt; k.AddXCache()))</c>.</summary>
public static class PragueKafkaCachesBuilderExtensions {
	public const string DefaultConfigsSectionName = "kafkaCaches";

	public static PragueCachesBuilder AddKafka(this PragueCachesBuilder caches,
		Action<KafkaCacheHandlersBuilder> configure,
		Action<PragueSerializationBuilder>? serialization = null) {
		return AddKafka(caches, DefaultConfigsSectionName, (Action<KafkaCachesOptions, IServiceProvider>?)null,
			configure, serialization);
	}

	public static PragueCachesBuilder AddKafka(this PragueCachesBuilder caches,
		Action<KafkaCachesOptions> configsFactory, Action<KafkaCacheHandlersBuilder> configure,
		Action<PragueSerializationBuilder>? serialization = null) {
		return AddKafka(caches, DefaultConfigsSectionName, (c, _) => configsFactory(c), configure, serialization);
	}

	public static PragueCachesBuilder AddKafka(this PragueCachesBuilder caches, string configsSectionName,
		Action<KafkaCacheHandlersBuilder> configure,
		Action<PragueSerializationBuilder>? serialization = null) {
		return AddKafka(caches, configsSectionName, (Action<KafkaCachesOptions, IServiceProvider>?)null,
			configure, serialization);
	}

	public static PragueCachesBuilder AddKafka(this PragueCachesBuilder caches, string configsSectionName,
		Action<KafkaCachesOptions> configsFactory, Action<KafkaCacheHandlersBuilder> configure,
		Action<PragueSerializationBuilder>? serialization = null) {
		return AddKafka(caches, configsSectionName, (c, _) => configsFactory(c), configure, serialization);
	}

	public static PragueCachesBuilder AddKafka(this PragueCachesBuilder caches, string configsSectionName,
		Action<KafkaCachesOptions, IServiceProvider>? configsFactory, Action<KafkaCacheHandlersBuilder> configure,
		Action<PragueSerializationBuilder>? serialization = null) {
		ArgumentNullException.ThrowIfNull(caches);
		var services = caches.Services;
		// Repeated calls for one section are additive: they share the section's handler state, so every call's
		// caches are consumed by the section's single consumer.
		var section = KafkaCachesRegistrations.GetOrAdd(services).GetOrAddSection(configsSectionName, out var isNewSection);
		var optionsBuilder = services.AddOptions<KafkaCachesOptions>(configsSectionName);
		// Bind the IConfiguration section first — it acts as the base / defaults. Only once per section: a second
		// bind would run after earlier calls' delegates and overwrite what they set.
		if (isNewSection)
			optionsBuilder.Configure<IConfiguration>((opts, configuration) => {
				configuration.GetSection(configsSectionName).Bind(opts);
			});
		// Then layer the user delegate on top so code overrides/augments the bound config.
		if (configsFactory is not null)
			services.AddTransient<IConfigureOptions<KafkaCachesOptions>>(sp => new ConfigureNamedOptions<KafkaCachesOptions>(
				configsSectionName, o => { configsFactory(o, sp); }));

		if (serialization is not null) {
			var serializationBuilder = new PragueSerializationBuilder();
			serialization(serializationBuilder);
			PragueMessagePack.Configure(serializationBuilder.Build());
		}

		services.Configure<KafkaCachesGlobalOptions>(o => o.ClusterNames.Add(configsSectionName));

		services.TryAddSingleton<KafkaCachesStatistics>(sp => new KafkaCachesStatistics());
		services.TryAddEnumerable(ServiceDescriptor.Singleton<IPragueFeedStatisticsSource, KafkaFeedStatisticsSource>());

		var builder = new KafkaCacheHandlersBuilder(services, section);
		configure.Invoke(builder);
		services.TryAddSingleton<IKafkaCacheBuilderProvider, KafkaCacheBuilderProvider>();

		services.TryAddKeyedSingleton<KafkaCacheProducer>(configsSectionName, (sp, _) => new KafkaCacheProducer(
			sp.GetRequiredService<IKafkaCacheBuilderProvider>(),
			sp.GetRequiredService<IOptionsMonitor<KafkaCachesOptions>>().Get(configsSectionName),
			sp.GetRequiredService<ILogger<KafkaCacheProducer>>()
		));

		services.TryAddKeyedSingleton<KafkaCacheHandlers>(configsSectionName, (sp, _) => new KafkaCacheHandlers(sp,
			sp.GetRequiredService<IOptionsMonitor<KafkaCachesOptions>>().Get(configsSectionName), builder));
		services.TryAddSingleton<KafkaCacheHandlers>(sp =>
			sp.GetRequiredKeyedService<KafkaCacheHandlers>(configsSectionName));

		services.TryAddKeyedSingleton<KafkaCacheConsumer>(configsSectionName, (sp, _) => {
			var handlers = sp.GetRequiredKeyedService<KafkaCacheHandlers>(configsSectionName);
			var consumerStatistics = sp.GetRequiredService<KafkaCachesStatistics>().GetOrAddConsumer(configsSectionName);
			consumerStatistics.AddCaches(handlers);
			return new KafkaCacheConsumer(
				sp.GetRequiredService<IKafkaCacheBuilderProvider>(),
				sp.GetRequiredService<IOptions<KafkaCachesGlobalOptions>>().Value,
				sp.GetRequiredService<IOptionsMonitor<KafkaCachesOptions>>().Get(configsSectionName),
				handlers,
				consumerStatistics,
				sp.GetRequiredService<ILogger<KafkaCacheConsumer>>());
		});

		services.TryAddSingleton<KafkaCachesLoader>();
		services.AddHostedService<KafkaCachesBackgroundWorker>();
		return caches;
	}

}
