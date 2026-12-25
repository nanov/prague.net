namespace Prague.Generated.Tests.Kafka;

using MessagePack;
using Nanov.Kafka;
using NUnit.Framework;
using Prague.Core;

public enum HeaderLevel { Low, High }

/// <summary>Compiling is half the test: a null check on a non-nullable enum is CS0472, an error in this repository.</summary>
[DataCache]
[DataCacheTopic("enum-header")]
[MessagePackObject]
public partial class EnumHeaderEntity {
	[Key(0)] [DataCacheKey] public int Id { get; set; }
	[Key(1)] [DataCacheHeader] public HeaderLevel Level { get; set; }
	[Key(2)] [DataCacheHeader] public HeaderLevel? OptionalLevel { get; set; }
}

[TestFixture]
public class EnumHeaderTests {
	[Test]
	public void Derich_WritesTheEnum_AndSkipsTheMissingOptionalOne() {
		var without = new Headers();
		EnumHeaderEntity.Derich(new() { Id = 1 }, without);
		var with = new Headers();
		EnumHeaderEntity.Derich(new() { Id = 1, Level = HeaderLevel.High, OptionalLevel = HeaderLevel.Low }, with);

		Assert.Multiple(() => {
			Assert.That(without.Select(h => h.Key), Is.EqualTo(new[] { "Level" }));
			Assert.That(with.Select(h => h.Key), Is.EqualTo(new[] { "Level", "OptionalLevel" }));
			Assert.That(with.Select(h => h.GetValueBytes()), Is.EqualTo(new[] { new byte[] { (byte)HeaderLevel.High }, new byte[] { (byte)HeaderLevel.Low } }));
		});
	}
}
