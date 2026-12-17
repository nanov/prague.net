namespace Prague.DependencyInjection;

using Prague.Core;

/// <summary>
///   Implemented by a feed package (Prague.Kafka) to report its feeds to <see cref="PragueFeedsStatistics"/>.
///   Register it with <c>TryAddEnumerable</c>.
/// </summary>
public interface IPragueFeedStatisticsSource {
	/// <summary>Adds one entry per feed this source runs.</summary>
	void Collect(ICollection<PragueFeedStatistics> feeds);
}

/// <summary>
///   The feeds that fill the registered caches, from every <see cref="IPragueFeedStatisticsSource"/>. Inject it to read
///   feed and cache statistics without depending on a feed package.
/// </summary>
public sealed class PragueFeedsStatistics(IEnumerable<IPragueFeedStatisticsSource> sources) {
	private readonly IPragueFeedStatisticsSource[] _sources = sources.ToArray();

	/// <summary>
	///   A new list of the feeds. Cache sizes and index counts on the entries stay live; feed-level values are read
	///   at the call.
	/// </summary>
	public IReadOnlyList<PragueFeedStatistics> Collect() {
		var feeds = new List<PragueFeedStatistics>();
		foreach (var source in _sources)
			source.Collect(feeds);
		return feeds;
	}
}

/// <summary>One feed, e.g. one Kafka consumer, and the caches it fills.</summary>
/// <param name="Name">The feed's name, unique per <paramref name="Kind"/> (the Kafka config section).</param>
/// <param name="Kind">The feed type, e.g. <c>kafka</c>.</param>
/// <param name="InitialLoadTime">Time to the end of the initial load; zero while loading.</param>
/// <param name="Caches">The caches the feed fills.</param>
public sealed record PragueFeedStatistics(
	string Name,
	string Kind,
	TimeSpan InitialLoadTime,
	IReadOnlyList<PragueFeedCacheStatistics> Caches);

/// <summary>One cache a feed fills, over the cache's live <see cref="DataCacheStatistics"/>.</summary>
public sealed class PragueFeedCacheStatistics(string source, DataCacheStatistics statistics) {
	/// <summary>Where the feed reads the cache from, e.g. the Kafka topic.</summary>
	public string Source { get; } = source;

	/// <summary>Size at the last snapshot.</summary>
	public ulong Size => statistics.Size;

	/// <summary>Current size.</summary>
	public ulong LiveSize => statistics.LiveSize;

	public IReadOnlyDictionary<string, DataCacheIndexStatistics> Indexes => statistics.Indexes;

	public DateTimeOffset CollectedAt => statistics.CollectedAt;

	public TimeSpan PeriodLength => statistics.PeriodLength;
}
