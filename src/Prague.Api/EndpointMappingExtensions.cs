namespace Prague.Api;

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Prague.DependencyInjection;
using Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

public class DataCachesEndpointsMapper: ICacheMapper<IEndpointRouteBuilder> {
	public static IEndpointRouteBuilder CacheMap<TCache, TKey, TValue>(IEndpointRouteBuilder endpoints)
		where TCache : class, IDataCache<TKey, TValue>
		where TKey : IEquatable<TKey>
		where TValue : ICacheEquatable<TValue> {
		// Map GET by ID endpoint if the key is parsable
		if (TCache.IsKeyParsable)
			endpoints.MapGet($"{typeof(TCache).Name}/" + "{id}",
				async (IDataCacheRegistry registry, HttpResponse response, [FromRoute] TKey id) => {
					var cache = registry.GetCache<TCache>();
					if (!cache.TryGet(id, out var item)) {
						response.StatusCode = StatusCodes.Status404NotFound;
						return;
					}
					// As the declared type: a stored update's own getters open its lists for editing. A row of an abstract
					// class is never an update.
					await response.WriteAsJsonAsync(item, typeof(TValue).IsAbstract ? item!.GetType() : typeof(TValue));
				});

		// Map GET collection endpoint with query string support
		endpoints.MapGet($"{typeof(TCache).Name}",
			async (IDataCacheRegistry registry, HttpRequest request, HttpResponse response) => {
				var cache = registry.GetCache<TCache>();
				var queryString = request.QueryString.Value;

				// If no query string, return first 100 items
				if (string.IsNullOrEmpty(queryString)) {
					var results = cache.QueryParser.StringQueryPooled("");
					try {
						await response.WriteAsJsonAsync(results);
					}
					finally {
						results.Dispose();
					}

					return;
				}

				// Use the generated QueryParser to parse and execute the query
				var queryResults = cache.QueryParser.StringQueryPooled(queryString);
				try {
					await response.WriteAsJsonAsync(queryResults);
				}
				finally {
					queryResults.Dispose();
				}
			});

		return endpoints;
	}
}

public static class DataCachesEndpointsExtensions {
	private static readonly ConditionalWeakTable<IServiceProvider, object> Mapped = new();
	private static readonly object Marker = new();

	public static IEndpointRouteBuilder MapPragueEndpoints(this IEndpointRouteBuilder endpoints) {
		// Once per service provider: a second call would map duplicate routes.
		if (!Mapped.TryAdd(endpoints.ServiceProvider, Marker))
			return endpoints;

		endpoints.MapGet("/prague", (PragueFeedsStatistics stats) =>
			Results.Json(new PragueStatisticsResponse(stats.Collect()), PragueApiJsonContext.Default.PragueStatisticsResponse));

		var registry = endpoints.ServiceProvider.GetRequiredService<IDataCacheRegistry>();
		var builder = endpoints.MapGroup("/prague");
		registry.MapAll<DataCachesEndpointsMapper, IEndpointRouteBuilder>(builder);
		return endpoints;
	}
}

/// <summary>The <c>GET /prague</c> body: the feeds that fill the caches.</summary>
public sealed record PragueStatisticsResponse(IReadOnlyList<PragueFeedStatistics> Feeds);

[JsonSerializable(typeof(PragueStatisticsResponse))]
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, IncludeFields = true)]
internal sealed partial class PragueApiJsonContext : JsonSerializerContext;
