namespace Prague.Generated.Tests.Join;

using Prague.Core;
using NUnit.Framework;

// ── Enum foreign keys ────────────────────────────────────────────────────────
//   EfkCurrencyInfo   (PK ushort Number)
//   EfkExchangeRate   → Quote : EfkCurrency (ManyToOne) — forward and reverse joins.
//   EfkCurrencyLimit  → Currency : EfkCurrency (OneToOne, non-PK) — forward one-to-one.
// An enum cannot be a cache key, so an FK property of an enum whose underlying type is the
// referenced key type is indexed by the key type (a cast at index-build time).

public enum EfkCurrency : ushort {
	Gbp = 826,
	Usd = 840,
	Eur = 978,
}

[DataCache]
public partial class EfkCurrencyInfo {
	[DataCacheKey] public ushort Number { get; set; }
	public string Code { get; set; } = string.Empty;
}

[DataCache]
public partial class EfkExchangeRate {
	[DataCacheKey] public int Id { get; set; }

	[DataCacheForeignKey<EfkCurrencyInfo>(DataCacheJoinType.ManyToOne)]
	public EfkCurrency Quote { get; set; }

	public decimal Rate { get; set; }
}

[DataCache]
public partial class EfkCurrencyLimit {
	[DataCacheKey] public int Id { get; set; }

	[DataCacheForeignKey<EfkCurrencyInfo>(DataCacheJoinType.OneToOne)]
	public EfkCurrency Currency { get; set; }

	public decimal Limit { get; set; }
}

[TestFixture]
public class EnumForeignKeyTests {
	private DataCacheRegistry _registry = null!;
	private EfkCurrencyInfoCache _currencies = null!;
	private EfkExchangeRateCache _rates = null!;
	private EfkCurrencyLimitCache _limits = null!;

	[SetUp]
	public void SetUp() {
		_registry = new DataCacheRegistryBuilder()
			.Register<EfkCurrencyInfoCache>()
			.Register<EfkExchangeRateCache>()
			.Register<EfkCurrencyLimitCache>()
			.Build();
		_currencies = _registry.GetCache<EfkCurrencyInfoCache>();
		_rates = _registry.GetCache<EfkExchangeRateCache>();
		_limits = _registry.GetCache<EfkCurrencyLimitCache>();

		_currencies.AddOrUpdate(new EfkCurrencyInfo { Number = 840, Code = "USD" });
		_currencies.AddOrUpdate(new EfkCurrencyInfo { Number = 978, Code = "EUR" });
		_currencies.AddOrUpdate(new EfkCurrencyInfo { Number = 826, Code = "GBP" });
		_rates.AddOrUpdate(new EfkExchangeRate { Id = 1, Quote = EfkCurrency.Usd, Rate = 1.08m });
		_rates.AddOrUpdate(new EfkExchangeRate { Id = 2, Quote = EfkCurrency.Usd, Rate = 1.09m });
		_rates.AddOrUpdate(new EfkExchangeRate { Id = 3, Quote = EfkCurrency.Eur, Rate = 1m });
		_limits.AddOrUpdate(new EfkCurrencyLimit { Id = 10, Currency = EfkCurrency.Usd, Limit = 1000m });
		_limits.AddOrUpdate(new EfkCurrencyLimit { Id = 11, Currency = EfkCurrency.Gbp, Limit = 500m });
	}

	[Test]
	public void EnumFk_IndexIsKeyedByTheReferencedKeyType() {
		Assert.That(_rates.QuoteIndex, Is.InstanceOf<CacheSymmetricKeyValueListIndex<int, EfkExchangeRate, ushort>>());
		Assert.That(_limits.CurrencyIndex, Is.InstanceOf<CacheSymmetricUniqueIndex<int, EfkCurrencyLimit, ushort>>());
	}

	[Test]
	public void WithFk_FiltersByTheKeyValue() {
		using var usd = _rates.Query().WithQuote((ushort)EfkCurrency.Usd).ExecutePooled();
		Assert.That(usd.Count, Is.EqualTo(2));
		using var gbp = _rates.Query().WithQuote((ushort)EfkCurrency.Gbp).ExecutePooled();
		Assert.That(gbp.Count, Is.Zero);
	}

	[Test]
	public void Forward_ManyToOne_ResolvesEveryRate() {
		using var rows = _rates.Query().JoinWithEfkCurrencyInfo().ExecutePooled();
		Assert.That(rows.Count, Is.EqualTo(3));
		foreach (var row in rows)
			Assert.That(row.Right!.Number, Is.EqualTo((ushort)row.Left.Quote));
	}

	[Test]
	public void Forward_ManyToOne_Inner_DropsAQuoteWithNoCurrency() {
		_rates.AddOrUpdate(new EfkExchangeRate { Id = 4, Quote = (EfkCurrency)1, Rate = 2m });
		using var outer = _rates.Query().JoinWithEfkCurrencyInfo().ExecutePooled();
		Assert.That(outer.Count, Is.EqualTo(4));
		using var inner = _rates.Query().InnerJoinWithEfkCurrencyInfo().ExecutePooled();
		Assert.That(inner.Count, Is.EqualTo(3));
	}

	[Test]
	public void Reverse_CurrencyJoinsItsRates() {
		using var rows = _currencies.Query().JoinWithEfkExchangeRate().ExecutePooled();
		Assert.That(rows.Count, Is.EqualTo(3));
		foreach (var row in rows) {
			var expected = row.Left.Number switch { 840 => 2, 978 => 1, _ => 0 };
			Assert.That(row.Right.Count, Is.EqualTo(expected), row.Left.Code);
		}
	}

	[Test]
	public void Reverse_Inner_KeepsOnlyCurrenciesWithRates() {
		using var rows = _currencies.Query().InnerJoinWithEfkExchangeRate().ExecutePooled();
		Assert.That(rows.Count, Is.EqualTo(2));
	}

	[Test]
	public void Update_MovesTheRateBetweenCurrencies() {
		_rates.AddOrUpdate(new EfkExchangeRate { Id = 3, Quote = EfkCurrency.Gbp, Rate = 0.85m });
		using var eur = _rates.Query().WithQuote((ushort)EfkCurrency.Eur).ExecutePooled();
		Assert.That(eur.Count, Is.Zero);
		using var gbp = _rates.Query().WithQuote((ushort)EfkCurrency.Gbp).JoinWithEfkCurrencyInfo().ExecutePooled();
		Assert.That(gbp.Count, Is.EqualTo(1));
		Assert.That(gbp[0].Right!.Code, Is.EqualTo("GBP"));
	}

	[Test]
	public void Forward_OneToOne_OnANonKeyEnum() {
		using var rows = _limits.Query().JoinWithEfkCurrencyInfo().ExecutePooled();
		Assert.That(rows.Count, Is.EqualTo(2));
		foreach (var row in rows)
			Assert.That(row.Right!.Number, Is.EqualTo((ushort)row.Left.Currency));
	}

	private readonly struct RateByIdDesc : IComparer<EfkExchangeRate> {
		public int Compare(EfkExchangeRate? x, EfkExchangeRate? y) => (y?.Id ?? 0).CompareTo(x?.Id ?? 0);
	}

	[Test]
	public void SortBounded_ThenForwardJoin() {
		using var page = _rates.Query().SortBounded(new RateByIdDesc()).JoinWithEfkCurrencyInfo().Execute(0, 2);
		Assert.That(page.Count, Is.EqualTo(2));
		Assert.That(page[0].Left.Id, Is.EqualTo(3));
		Assert.That(page[0].Right!.Code, Is.EqualTo("EUR"));
	}

	[Test]
	public void Frozen_MatchesEager_BothDirections() {
		var forward = _rates.Prepare<ushort>().WithQuote(static q => q).JoinWithEfkCurrencyInfo().BuildFrozen();
		var reverse = _currencies.Prepare().JoinWithEfkExchangeRate().BuildFrozen();
		foreach (var quote in new ushort[] { 840, 978, 826, 1 }) {
			using var eager = _rates.Query().WithQuote(quote).JoinWithEfkCurrencyInfo().Execute();
			using var frozen = forward.Execute(quote);
			Assert.That(Rows(frozen, r => r.Left.Id + ":" + r.Right?.Code), Is.EqualTo(Rows(eager, r => r.Left.Id + ":" + r.Right?.Code)), "forward " + quote);
		}

		using var eagerReverse = _currencies.Query().JoinWithEfkExchangeRate().Execute();
		using var frozenReverse = reverse.Execute();
		Assert.That(Rows(frozenReverse, r => r.Left.Code + ":" + r.Right.Count),
			Is.EqualTo(Rows(eagerReverse, r => r.Left.Code + ":" + r.Right.Count)));
	}

	// A multiset comparison: an unsorted frozen result has no row-order guarantee.
	private static string[] Rows<T>(QueryResults<T> results, Func<T, string> row) {
		var rows = new string[results.Count];
		for (var i = 0; i < rows.Length; i++) rows[i] = row(results[i]);
		Array.Sort(rows, StringComparer.Ordinal);
		return rows;
	}
}
