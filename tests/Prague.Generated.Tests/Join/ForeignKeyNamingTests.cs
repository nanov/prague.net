namespace Prague.Generated.Tests.Join;

using Prague.Core;
using NUnit.Framework;

// ── Several FKs to one target, and an FK to its own type ─────────────────────
//   FknCurrency   (PK ushort Number)
//   FknPair       → Base, Quote : EfkCurrency, both ManyToOne to FknCurrency. Two FKs to one target
//                   name their joins by property: JoinWithFknCurrencyByBase / ByQuote, and on the
//                   currency JoinWithFknPairByBase / ByQuote.
//   FknCategory   → ParentId, ManyToOne to itself.

[DataCache]
public partial class FknCurrency {
	[DataCacheKey] public ushort Number { get; set; }
	public string Code { get; set; } = string.Empty;
}

[DataCache]
public partial class FknPair {
	[DataCacheKey] public int Id { get; set; }

	[DataCacheForeignKey<FknCurrency>(DataCacheJoinType.ManyToOne)]
	public EfkCurrency Base { get; set; }

	[DataCacheForeignKey<FknCurrency>(DataCacheJoinType.ManyToOne)]
	public EfkCurrency Quote { get; set; }
}

[DataCache]
public partial class FknCategory {
	[DataCacheKey] public int Id { get; set; }

	[DataCacheForeignKey<FknCategory>(DataCacheJoinType.ManyToOne)]
	public int ParentId { get; set; }

	public string Name { get; set; } = string.Empty;
}

[TestFixture]
public class ForeignKeyNamingTests {
	private DataCacheRegistry _registry = null!;
	private FknCurrencyCache _currencies = null!;
	private FknPairCache _pairs = null!;

	[SetUp]
	public void SetUp() {
		_registry = new DataCacheRegistryBuilder()
			.Register<FknCurrencyCache>()
			.Register<FknPairCache>()
			.Build();
		_currencies = _registry.GetCache<FknCurrencyCache>();
		_pairs = _registry.GetCache<FknPairCache>();

		_currencies.AddOrUpdate(new FknCurrency { Number = 840, Code = "USD" });
		_currencies.AddOrUpdate(new FknCurrency { Number = 978, Code = "EUR" });
		_currencies.AddOrUpdate(new FknCurrency { Number = 826, Code = "GBP" });
		_pairs.AddOrUpdate(new FknPair { Id = 1, Base = EfkCurrency.Eur, Quote = EfkCurrency.Usd });
		_pairs.AddOrUpdate(new FknPair { Id = 2, Base = EfkCurrency.Eur, Quote = EfkCurrency.Gbp });
		_pairs.AddOrUpdate(new FknPair { Id = 3, Base = EfkCurrency.Gbp, Quote = EfkCurrency.Usd });
	}

	[Test]
	public void TwoForeignKeysToOneTarget_JoinForwardByProperty() {
		using var rows = _pairs.Query().JoinWithFknCurrencyByBase().JoinWithFknCurrencyByQuote().ExecutePooled();
		Assert.That(rows.Count, Is.EqualTo(3));
		foreach (var row in rows) {
			Assert.That(row.Right!.Number, Is.EqualTo((ushort)row.Left.Base), "base");
			Assert.That(row.Right2!.Number, Is.EqualTo((ushort)row.Left.Quote), "quote");
		}
	}

	[Test]
	public void TwoForeignKeysToOneTarget_JoinReverseByProperty() {
		using var asBase = _currencies.Query().CountJoinWithFknPairByBase().ExecutePooled();
		using var asQuote = _currencies.Query().CountJoinWithFknPairByQuote().ExecutePooled();
		foreach (var row in asBase)
			Assert.That(row.Right, Is.EqualTo(row.Left.Code switch { "EUR" => 2, "GBP" => 1, _ => 0 }), "base " + row.Left.Code);
		foreach (var row in asQuote)
			Assert.That(row.Right, Is.EqualTo(row.Left.Code switch { "USD" => 2, "GBP" => 1, _ => 0 }), "quote " + row.Left.Code);

		using var usdQuoted = _currencies.Query().WithNumber(840).InnerJoinWithFknPairByQuote().ExecutePooled();
		Assert.That(usdQuoted.Count, Is.EqualTo(1));
		Assert.That(usdQuoted[0].Right.Count, Is.EqualTo(2));
	}

	[Test]
	public void SelfReferencingForeignKey_RegistersAndJoinsItsParent() {
		var registry = new DataCacheRegistryBuilder().Register<FknCategoryCache>().Build();
		var categories = registry.GetCache<FknCategoryCache>();
		categories.AddOrUpdate(new FknCategory { Id = 1, ParentId = 0, Name = "root" });
		categories.AddOrUpdate(new FknCategory { Id = 2, ParentId = 1, Name = "child" });
		categories.AddOrUpdate(new FknCategory { Id = 3, ParentId = 2, Name = "grandchild" });

		using var rows = categories.Query().JoinWithFknCategory().ExecutePooled();
		Assert.That(rows.Count, Is.EqualTo(3));
		foreach (var row in rows)
			Assert.That(row.Right?.Name, Is.EqualTo(row.Left.Id switch { 2 => "root", 3 => "child", _ => null }), row.Left.Name);
	}
}
