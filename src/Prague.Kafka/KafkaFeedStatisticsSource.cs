namespace Prague.Kafka;

using Prague.DependencyInjection;

/// <summary>Reports each Kafka consumer as a feed, its caches keyed by topic.</summary>
internal sealed class KafkaFeedStatisticsSource(KafkaCachesStatistics statistics) : IPragueFeedStatisticsSource {
	public void Collect(ICollection<PragueFeedStatistics> feeds) {
		foreach (var (name, consumer) in statistics.Consumers) {
			var caches = new PragueFeedCacheStatistics[consumer.Caches.Count];
			var i = 0;
			foreach (var cache in consumer.Caches.Values)
				caches[i++] = new PragueFeedCacheStatistics(cache.TopicName, cache.Statistics);
			feeds.Add(new PragueFeedStatistics(name, "kafka", consumer.InitialLoadTime, caches));
		}
	}
}
