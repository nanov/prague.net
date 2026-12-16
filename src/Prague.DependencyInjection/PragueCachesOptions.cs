namespace Prague.DependencyInjection;

/// <summary>Options for the <see cref="Prague.Core.IDataCacheRegistry"/> that <c>AddPragueCaches</c> registers.</summary>
public sealed class PragueCachesOptions {
	/// <summary>Count operations per cache (<see cref="Prague.Core.IDataCache.Statistics"/>). On by default.</summary>
	public bool CollectStatistics { get; set; } = true;
}
