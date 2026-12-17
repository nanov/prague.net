namespace Prague.Kafka;

using Prague.DependencyInjection;

/// <summary>Reports each Kafka consumer as a feed, its caches keyed by topic.</summary>
internal sealed class KafkaFeedStatisticsSource(KafkaCachesStatistics statistics) : IPragueFeedStatisticsSource {
	public void Collect(ICollection<PragueFeedStatistics> feeds) {
		foreach (var (name, consumer) in statistics.Consumers) {
			// One read: AddCaches swaps the dictionary while a consumer is being built.
			var source = consumer.Caches;
			var caches = new PragueFeedCacheStatistics[source.Count];
			var i = 0;
			foreach (var cache in source.Values)
				caches[i++] = new PragueFeedCacheStatistics(cache.TopicName, cache.Statistics);
			feeds.Add(new PragueFeedStatistics(name, "kafka", consumer.InitialLoadTime, caches));
		}
	}
}
