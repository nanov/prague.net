namespace Prague.Kafka.Options;

using Nanov.Kafka;

public sealed record KafkaCachesOptions {
	public required string BootstrapServers { get; set; }
	public Dictionary<string, string> ClientSettings { get; set; } = new();
	public Dictionary<string, string> Vars { get; init; } = new();

	/// <summary>
	///   SASL/OAUTHBEARER token refresh handler attached to this cluster's cache consumer and cache producer.
	///   librdkafka invokes it with the client and the <c>sasl.oauthbearer.config</c> value; it must call
	///   <see cref="ClientExtensions.OAuthBearerSetToken" /> or <see cref="ClientExtensions.OAuthBearerSetTokenFailure" />.
	/// </summary>
	public Action<IClient, string>? OAuthBearerTokenRefreshHandler { get; set; }

	/// <summary>
	///   Sets <see cref="BootstrapServers" /> on a client config unless <see cref="ClientSettings" /> names the brokers
	///   itself (<c>bootstrap.servers</c>, or librdkafka's alias <c>metadata.broker.list</c>), which then wins.
	/// </summary>
	internal void ApplyBootstrapServers(ClientConfig config) {
		if (!ClientSettings.ContainsKey("bootstrap.servers") && !ClientSettings.ContainsKey("metadata.broker.list"))
			config.BootstrapServers = BootstrapServers;
	}
}

public sealed record KafkaCachesGlobalOptions {
	public uint StatisticsIntervalSeconds { get; set; } = 60;
	/// <summary>
	///   Kafka client statistics, emitted every <see cref="StatisticsIntervalSeconds"/>: broker state, lag and
	///   throughput. On by default; the broker-state readiness check needs it. Cache operation counters are separate:
	///   <see cref="Prague.DependencyInjection.PragueCachesOptions.CollectStatistics"/>.
	/// </summary>
	public bool KafkaStatisticsEnabled { get; set; } = true;
	internal HashSet<string> ClusterNames { get; } = new();
}
