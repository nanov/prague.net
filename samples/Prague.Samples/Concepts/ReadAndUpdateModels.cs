// docs: every code block of www/docs/articles/core-concepts/read-and-update-models.md
namespace Prague.Samples.Concepts.ReadAndUpdate;

using NUnit.Framework;
using Prague.Core;

#region models-declare
[PragueCacheSource(Topic = "shop.accounts")]
public partial class Account {
	[PragueCacheKey, PragueField(1)]          // the member's place on the topic: never reuse or change a number
	public long Id { get; init; }

	[PragueField(2)]
	public string Name { get; init; } = "";
}

[PragueCacheSource(Topic = "shop.purchases")]
public partial class Purchase {
	[PragueCacheKey, PragueField(1)]
	public long Id { get; init; }

	[PragueCacheForeignKey<Account>, PragueField(2)]
	public long BuyerId { get; init; }

	[PragueCacheForeignKey<Account>, PragueField(3)]
	public long SellerId { get; init; }

	[PragueField(4)]
	public decimal Total { get; init; }

	[PragueField(5)]
	public PragueList<PurchaseLine> Lines { get; init; }   // List<T> on the wire

	[PragueField(6)]
	public Destination? ShipTo { get; init; }

	[PragueCacheIgnoreEquality, PragueField(7)]
	public long Revision { get; init; }
}

// Classes a row holds are rows too: partial, init-only and numbered. They need no [PragueCacheSource].
public partial class PurchaseLine {
	[PragueField(1)]
	public string Sku { get; init; } = "";

	[PragueField(2)]
	public int Quantity { get; init; }
}

public partial class Destination {
	[PragueField(1)]
	public string City { get; init; } = "";
}
#endregion

#region models-read-only
// Another team's topic: this service reads it, so the cache has no public writes and the rows no ToUpdate().
[PragueCacheSource(Topic = "rates", Producible = false)]
public sealed partial class Rate {
	[PragueCacheKey, PragueField(1)]
	public required string Currency { get; init; }

	[PragueField(2)]
	public decimal PerEuro { get; init; }
}
#endregion

[TestFixture]
public class ReadAndUpdateModels {
	private AccountCache _accounts = null!;
	private PurchaseCache _purchases = null!;

	[SetUp]
	public void SetUp() {
		var registry = new DataCacheRegistryBuilder().Register<PurchaseCache>().Register<AccountCache>().Build();
		_purchases = registry.GetCache<PurchaseCache>();
		_accounts = registry.GetCache<AccountCache>();
		_accounts.AddOrUpdate(new Account { Id = 1, Name = "Ada" });
		_accounts.AddOrUpdate(new Account { Id = 2, Name = "Grace" });
		_purchases.AddOrUpdate(new Purchase {
			Id = 10, BuyerId = 1, SellerId = 2, Total = 40, Revision = 1,
			Lines = [new PurchaseLine { Sku = "PEN", Quantity = 2 }],
			ShipTo = new Destination { City = "London" }
		});
	}

	[Test]
	public void EditAndWrite() {
		#region models-update
		_purchases.TryGet(10, out var purchase);

		var update = purchase!.ToUpdate();                 // PurchaseUpdate, a copy with setters
		update.Total = 60;
		update.Lines[0].Quantity = 3;                      // nested rows and lists are copied when first read
		update.Lines.Add(new PurchaseLineUpdate { Sku = "INK", Quantity = 1 });
		update.ShipTo!.City = "Paris";
		_purchases.AddOrUpdate(update);                    // stores this object: do not change it afterwards

		Assert.That(purchase.Total, Is.EqualTo(40));       // the row you read stays as it was
		Assert.That(purchase.Lines[0].Quantity, Is.EqualTo(2));
		_purchases.TryGet(10, out var stored);
		Assert.That(stored!.Lines.Count, Is.EqualTo(2));
		#endregion
	}

	[Test]
	public void EditOnWrite() {
		#region models-on-write
		var next = new PurchaseUpdate { Id = 10, BuyerId = 1, SellerId = 2, Total = 75 };

		// Runs only when the row differs from the stored one, before it is stored. current is null for a new key.
		_purchases.AddOrUpdate(next, static (row, current) => row.Revision = (current?.Revision ?? 0) + 1);

		_purchases.TryGet(10, out var stored);
		Assert.That(stored!.Revision, Is.EqualTo(2));
		#endregion
	}

	[Test]
	public void Query() {
		#region models-query
		using var rows = _purchases.Query()
			.WithTotal(static total => total.Gte(20))      // no index attribute: the call itself asks for the index
			.JoinWithAccountByBuyerId()
			.JoinWithAccountBySellerId()
			.ExecutePooled();

		foreach (var row in rows)
			Assert.That($"{row.Purchase.Id}: {row.Buyer!.Name} from {row.Seller!.Name}", Is.EqualTo("10: Ada from Grace"));

		using var accounts = _accounts.Query().WithKey(1).JoinWithPurchaseByBuyerId().ExecutePooled();
		Assert.That(accounts[0].PurchasesByBuyer.Count, Is.EqualTo(1));
		#endregion
	}

	[Test]
	public void AReadOnlyCache_IsFilledThroughItsInterface() {
		#region models-read-only-test
		var rates = new RateCache();
		((IDataCache<string, Rate>)rates).AddOrUpdate(new Rate { Currency = "BGN", PerEuro = 1.95583m });   // what the consumer does

		Assert.That(rates.TryGet("BGN", out _), Is.True);
		#endregion
	}
}
