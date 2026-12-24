namespace Prague.CacheSources.Tests;

using System.Reflection;
using System.Runtime.CompilerServices;
using Model;
using NUnit.Framework;
using Prague.Core;

/// <summary>A row cannot be changed; its update can, and leaves the row it came from as it was.</summary>
[TestFixture]
public class UpdateTests {
	private static Order Sample() => new() {
		Id = 1, BuyerId = 2, SellerId = 3, Total = 5, Note = "n", Version = 7, TraceId = Guid.NewGuid(),
		Lines = [new Line { Sku = "a", Quantity = 1, Slots = [[1, 2], [3]] }, new Line { Sku = "b", Quantity = 2 }],
		ShipTo = new Address { City = "Sofia", Street = "Vitosha" },
		Payment = new Transfer { Amount = 5, Iban = "BG", Bank = new Address { City = "Varna" } },
		Signature = [1, 2, 3], Tags = ["x", "y"]
	};

	[Test]
	public void NoRow_HasAPublicSetter() {
		foreach (var type in new[] { typeof(Order), typeof(Line), typeof(Address), typeof(Payment), typeof(Card), typeof(Transfer), typeof(User), typeof(Seat) })
			foreach (var property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
				if (property.SetMethod is { } setter)
					Assert.That(setter.ReturnParameter.GetRequiredCustomModifiers(), Does.Contain(typeof(IsExternalInit)), $"{type.Name}.{property.Name}");
	}

	[Test]
	public void AnEdit_AtAnyDepth_LeavesTheStoredRowAlone() {
		var cache = new OrderCache();
		cache.AddOrUpdate(Sample());
		cache.TryGet(1, out var stored);
		var before = Sample().ToUpdate();
		before.TraceId = stored!.TraceId;
		before.__TakeEdits();

		var update = stored.ToUpdate();
		update.Total = 9;
		update.Note = null!; // the row's own init accessor runs
		update.Lines[0].Quantity = 50;
		update.Lines[0].Slots[0] = [1, 20]; // a list in a list is replaced
		update.Lines.Add(new LineUpdate { Sku = "c" });
		update.ShipTo!.City = "Plovdiv";
		update.Signature[0] = 9;
		update.Tags.Remove("x");
		Assert.That(stored.CacheEquals(before), Is.True, "before the write");
		cache.AddOrUpdate(update);

		Assert.That(stored.CacheEquals(before), Is.True, "after the write");
		cache.TryGet(1, out var next);
		Assert.Multiple(() => {
			Assert.That(next, Is.SameAs(update));
			Assert.That(next!.Total, Is.EqualTo(9));
			Assert.That(next.Note, Is.EqualTo(""));
			Assert.That(next.Lines.Count, Is.EqualTo(3));
			Assert.That(next.Lines[0].Quantity, Is.EqualTo(50));
			Assert.That(next.Lines[0].Slots[0][1], Is.EqualTo(20));
			Assert.That(next.Lines[1].Sku, Is.EqualTo("b"));
			Assert.That(next.ShipTo!.City, Is.EqualTo("Plovdiv"));
			Assert.That(next.ShipTo.Street, Is.EqualTo("Vitosha"));
			Assert.That(next.Signature.AsSpan().ToArray(), Is.EqualTo(new byte[] { 9, 2, 3 }));
			Assert.That(next.Tags.AsSpan().ToArray(), Is.EqualTo(new[] { "y" }));
			Assert.That(next.Payment, Is.SameAs(stored.Payment), "what was not edited is shared");
		});
	}

	[Test]
	public void AMemberOfOneOfSeveralClasses_IsReplacedByAnUpdateOfItsClass() {
		var row = Sample();
		var update = row.ToUpdate();
		var transfer = ((Transfer)update.Payment!).ToUpdate();
		transfer.Bank!.City = "Burgas";
		update.Payment = transfer;
		new OrderCache().AddOrUpdate(update);

		Assert.That(((Transfer)((Order)update).Payment!).Bank!.City, Is.EqualTo("Burgas"));
		Assert.That(((Transfer)row.Payment!).Bank!.City, Is.EqualTo("Varna"));
	}

	[Test]
	public void AnUpdateOfAWrittenUpdate_IsAnotherRow() {
		var cache = new OrderCache();
		var first = new OrderUpdate { Id = 1, Tags = ["a"] };
		cache.AddOrUpdate(first);
		var second = ((Order)first).ToUpdate();
		second.Tags.Add("b");
		cache.AddOrUpdate(second);

		Assert.That(((Order)first).Tags.Count, Is.EqualTo(1));
		Assert.That(((Order)second).Tags.Count, Is.EqualTo(2));
	}

	[Test]
	public void AnUpdateOfAnUpdateStillOpen_TakesItsEdits() {
		var first = Sample().ToUpdate();
		first.Tags.Add("z");
		var second = first.ToUpdate();
		first.Tags.Add("later");

		Assert.That(second.Tags.Count, Is.EqualTo(3));
	}

	[Test]
	public void ToUpdate_AllocatesOneObject() {
		var row = Sample();
		_ = row.ToUpdate();
		_ = new OrderUpdate();
		var start = GC.GetAllocatedBytesForCurrentThread();
		var empty = new OrderUpdate();
		var one = GC.GetAllocatedBytesForCurrentThread() - start;
		start = GC.GetAllocatedBytesForCurrentThread();
		var update = row.ToUpdate();
		var copied = GC.GetAllocatedBytesForCurrentThread() - start;
		GC.KeepAlive(empty);
		GC.KeepAlive(update);

		Assert.That(copied, Is.EqualTo(one));
	}

	[Test]
	public void Equality_ReadsEveryDepth_AndTheClassOfARow() {
		var trace = Guid.NewGuid();
		Order Of(Action<OrderUpdate>? edit = null) {
			var update = Sample().ToUpdate();
			update.TraceId = trace;
			edit?.Invoke(update);
			update.__TakeEdits();
			return update;
		}

		Assert.Multiple(() => {
			Assert.That(Of().CacheEquals(Of()), Is.True);
			Assert.That(Of().CacheGetHashCode(), Is.EqualTo(Of().CacheGetHashCode()));
			Assert.That(Of(static u => u.Version = 99).CacheEquals(Of()), Is.True, "[PragueCacheIgnoreEquality]");
			Assert.That(Of(static u => u.Lines[0].Slots[1] = [0]).CacheEquals(Of()), Is.False);
			Assert.That(Of(static u => u.Payment = new Card { Amount = 5 }).CacheEquals(Of()), Is.False);
			Assert.That(Of(static u => u.Payment = null).CacheEquals(Of()), Is.False);
			Assert.That(Of(static u => u.ShipTo = null).CacheEquals(Of()), Is.False);
		});
	}

	[Test]
	public void OnWrite_SeesWhatItReplaces_AndEditsWhatIsStored() {
		var cache = new OrderCache();
		cache.AddOrUpdate(new Order { Id = 1, Version = 4, Total = 1 });
		var stored = cache.AddOrUpdate(new OrderUpdate { Id = 1, Total = 2 }, static (next, current) => {
			next.Version = current!.Version + 1;
			next.Tags.Add("edited");
		});

		cache.TryGet(1, out var row);
		Assert.That(stored, Is.True);
		Assert.That(row!.Version, Is.EqualTo(5));
		Assert.That(row.Tags.Count, Is.EqualTo(1));
	}

	[Test]
	public void OnWrite_IsNotCalledForAnEqualRow_AndMayNotChangeTheKey() {
		var cache = new OrderCache();
		cache.AddOrUpdate(new Order { Id = 1, Total = 1 });
		var calls = 0;
		Assert.That(cache.AddOrUpdate(new OrderUpdate { Id = 1, Total = 1 }, (_, _) => calls++), Is.False);
		Assert.That(calls, Is.Zero);
		Assert.Throws<InvalidOperationException>(() => cache.AddOrUpdate(new OrderUpdate { Id = 1, Total = 3 }, static (next, _) => next.Id = 2));
		cache.TryGet(1, out var row);
		Assert.That(row!.Total, Is.EqualTo(1));
	}

	[Test]
	public void ARowHoldingUpdates_IsStoredWithTheirEdits() {
		var line = new Line { Sku = "a", Slots = [[1]] }.ToUpdate();
		line.Slots.Add([2]);
		var transfer = new Transfer { Bank = new Address { City = "Varna" } }.ToUpdate();
		transfer.Bank!.City = "Ruse";
		var order = new Order { Id = 1, Lines = [line], Payment = transfer };
		new OrderCache().AddOrUpdate(order);

		Assert.That(order.Lines[0].Slots.Count, Is.EqualTo(2));
		Assert.That(order.Payment, Is.TypeOf<Transfer>(), "MessagePack picks the union's tag by the exact class");
		Assert.That(((Transfer)order.Payment!).Bank!.City, Is.EqualTo("Ruse"));
	}

	[Test]
	public void AListKeptFromBeforeTheWrite_CannotReachTheRow() {
		var cache = new OrderCache();
		var update = new OrderUpdate { Id = 1, Tags = ["a"] };
		var tags = update.Tags;
		cache.AddOrUpdate(update, (next, _) => {
			Assert.Throws<InvalidOperationException>(() => tags.Add("lost"));
			next.Tags.Add("b");
		});

		Assert.Throws<InvalidOperationException>(() => tags[0] = "changed");
		Assert.That(((Order)update).Tags.AsSpan().ToArray(), Is.EqualTo(new[] { "a", "b" }));
	}
}
