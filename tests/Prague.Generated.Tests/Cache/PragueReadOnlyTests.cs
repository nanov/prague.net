namespace Prague.Generated.Tests.Cache;

using System.Reflection;
using NUnit.Framework;
using Prague.Core;

// ── [PragueReadOnly] models ─────────────────────────────────────────────────
//   RoRegion is read-only; RoStore is writable and joins to it, in both directions.
//   RoExternalCache is a read-only [DataCache<T>] cache class.

[DataCache]
[PragueReadOnly]
public partial class RoRegion {
	[DataCacheKey]
	[DataCacheForeignKey<RoStore>(DataCacheJoinType.OneToMany, nameof(RoStore.RegionId))]
	public int Id { get; set; }

	[DataCacheIndex(DataCacheIndexType.Many)]
	public string Country { get; set; } = string.Empty;
}

[DataCache]
public partial class RoStore {
	[DataCacheKey] public int Id { get; set; }
	public int RegionId { get; set; }
}

public partial class RoExternalItem {
	public int Code { get; set; }
	public string Label { get; set; } = string.Empty;
}

[DataCache<RoExternalItem>(nameof(RoExternalItem.Code))]
[DataCacheIndex(nameof(RoExternalItem.Label), DataCacheIndexType.Many)]
[PragueReadOnly]
public partial class RoExternalCache {
}

/// <summary>
///   <c>[PragueReadOnly]</c> removes every public write from the generated surface. The
///   <c>IDataCache&lt;TKey, TValue&gt;</c> writes stay, implemented explicitly, because the Kafka consumer fills the
///   cache through them; queries, indexes and joins are unchanged.
/// </summary>
[TestFixture]
public class PragueReadOnlyTests {
	private static readonly string[] MutationNames =
		["AddOrUpdate", "Remove", "AddOrUpdateAndProduce", "RemoveAndProduce", "ForceProduceAll"];

	private static string[] PublicMutations(Type cacheType)
		=> cacheType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
			.Where(m => MutationNames.Contains(m.Name))
			.Select(m => m.Name).Distinct().Order().ToArray();

	private static string[] ProducerExtensionsFor(Type cacheType)
		=> typeof(Prague.Kafka.CacheProducerExtensions).GetMethods(BindingFlags.Public | BindingFlags.Static)
			.Where(m => m.GetParameters() is [var first, ..] && first.ParameterType == cacheType)
			.Select(m => m.Name).Distinct().Order().ToArray();

	private static string[] MarshallMethodsFor(Type cacheType)
		=> cacheType.Assembly.GetType(cacheType.Namespace + ".CacheMarshall")!
			.GetMethods(BindingFlags.Public | BindingFlags.Static)
			.Where(m => m.GetParameters() is [var first, ..] && first.ParameterType == cacheType)
			.Select(m => m.Name).Distinct().Order().ToArray();

	[Test]
	public void ReadOnlyCache_HasNoPublicAddOrUpdateOrRemove() {
		Assert.Multiple(() => {
			Assert.That(PublicMutations(typeof(RoRegionCache)), Is.Empty);
			Assert.That(PublicMutations(typeof(RoExternalCache)), Is.Empty);
			Assert.That(PublicMutations(typeof(RoStoreCache)), Is.EqualTo(new[] { "AddOrUpdate", "Remove" }),
				"a writable cache keeps its writes");
		});
	}

	[Test]
	public void ReadOnlyCache_HasNoProduceExtensions_OrMarshallProduce() {
		Assert.Multiple(() => {
			Assert.That(ProducerExtensionsFor(typeof(RoRegionCache)), Is.Empty);
			Assert.That(MarshallMethodsFor(typeof(RoRegionCache)), Is.Empty);
			Assert.That(ProducerExtensionsFor(typeof(RoStoreCache)),
				Is.EqualTo(new[] { "AddOrUpdateAndProduce", "ForceProduceAll", "RemoveAndProduce" }));
			Assert.That(MarshallMethodsFor(typeof(RoStoreCache)), Is.EqualTo(new[] { "Delete", "Produce" }));
		});
	}

	[Test]
	public void ReadOnlyCache_StillImplementsIDataCacheWrites_ForTheConsumer() {
		var regions = new RoRegionCache();
		IDataCache<int, RoRegion> ingest = regions;

		ingest.AddOrUpdate(new RoRegion { Id = 1, Country = "CZ" }, 10);
		Assert.That(ingest.AddOrUpdate(new RoRegion { Id = 1, Country = "DE" }, 20, out var old), Is.True);
		Assert.That(old!.Country, Is.EqualTo("CZ"));
		ingest.AddOrUpdate(new RoRegion { Id = 2, Country = "DE" });

		Assert.Multiple(() => {
			Assert.That(regions.TryGet(1, out var r) && r.Country == "DE");
			Assert.That(regions.Query().WithCountry("DE").Execute().Count, Is.EqualTo(2));
		});

		Assert.That(ingest.Remove(1, 30, out var removed), Is.True);
		Assert.That(removed.Id, Is.EqualTo(1));
		ingest.Remove(2, 40);
		Assert.That(regions.Query().Execute().Count, Is.Zero);
	}

	[Test]
	public void ExternalReadOnlyCache_StillImplementsIDataCacheWrites() {
		var cache = new RoExternalCache();
		IDataCache<int, RoExternalItem> ingest = cache;
		ingest.AddOrUpdate(new RoExternalItem { Code = 7, Label = "x" }, 1);

		Assert.That(cache.Query().WithLabel("x").Execute().Count, Is.EqualTo(1));
	}

	[Test]
	public void ReadOnlyCache_JoinsBothWays() {
		var registry = new DataCacheRegistryBuilder().Register<RoRegionCache>().Register<RoStoreCache>().Build();
		var regions = registry.GetCache<RoRegionCache>();
		var stores = registry.GetCache<RoStoreCache>();
		((IDataCache<int, RoRegion>)regions).AddOrUpdate(new RoRegion { Id = 1, Country = "CZ" });
		stores.AddOrUpdate(new RoStore { Id = 10, RegionId = 1 });
		stores.AddOrUpdate(new RoStore { Id = 11, RegionId = 1 });

		using var forward = stores.Query().InnerJoinWithRoRegion().ExecutePooled();
		using var reverse = regions.Query().JoinWithRoStore().ExecutePooled();

		Assert.Multiple(() => {
			Assert.That(forward.Count, Is.EqualTo(2));
			Assert.That(reverse.Count, Is.EqualTo(1));
			Assert.That(reverse[0].Right!.Count, Is.EqualTo(2));
		});
	}
}
