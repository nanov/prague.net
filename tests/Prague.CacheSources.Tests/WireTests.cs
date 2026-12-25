namespace Prague.CacheSources.Tests;

using MessagePack;
using Model;
using NUnit.Framework;
using Prague.Core;
using Prague.Kafka;

/// <summary>The bytes are those of a plain class with List and array members, whichever class wrote them.</summary>
[TestFixture]
public class WireTests {
	private static readonly MessagePackSerializerOptions s_options = PragueMessagePack.Options;

	[Test]
	public void ARow_ReadsWhatAPlainClassWrote_AndWritesTheSameBytes() {
		var plain = new PlainLine { Sku = "a", Quantity = 4, Slots = [[1, 2], []] };
		var bytes = MessagePackSerializer.Serialize(plain, s_options);
		var row = MessagePackSerializer.Deserialize<Line>(bytes, s_options)!;

		Assert.That(row.Slots[0][1], Is.EqualTo(2));
		Assert.That(MessagePackSerializer.Serialize(row, s_options), Is.EqualTo(bytes));
		Line update = row.ToUpdate();
		Assert.That(MessagePackSerializer.Serialize(update, s_options), Is.EqualTo(bytes));
	}

	[Test]
	public void AnUpdate_WithNestedUpdates_IsWrittenAsTheRow() {
		var row = new Order {
			Id = 1, Total = 5, Lines = [new Line { Sku = "a" }], ShipTo = new Address { City = "Sofia" },
			Payment = new Card { Amount = 5, Last4 = "1234" }, Signature = [1], Tags = ["t"], Priority = 3
		};
		var expected = MessagePackSerializer.Serialize(row, s_options);
		var update = row.ToUpdate();
		_ = update.Lines[0].Slots;
		_ = update.ShipTo!.City;
		_ = update.Signature;
		update.Payment = ((Card)row.Payment!).ToUpdate();
		update.__TakeEdits();

		Assert.That(MessagePackSerializer.Serialize<Order>(update, s_options), Is.EqualTo(expected));
		Assert.That(MessagePackSerializer.Deserialize<Order>(expected, s_options)!.CacheEquals(row), Is.True);
	}

	[Test]
	public void AnUpdateOfADerivedRow_IsStoredAsThePlainRow_SoItsUnionTagIsWritten() {
		var cache = new ReceiptCache();
		var wire = new Wire { Id = 1, Notes = ["a"] };
		((IPragueMetadataSettable)wire).SetPragueMetadata(5, 6, 3);
		var update = wire.ToUpdate();
		update.Notes.Add("b");
		cache.AddOrUpdate(update);
		cache.TryGet(1, out var stored);

		Assert.That(stored, Is.TypeOf<Wire>());
		Assert.That(stored!.__PragueMetadata__.Partition, Is.EqualTo(3), "the partition the next write goes to");
		var read = (Wire)MessagePackSerializer.Deserialize<Receipt>(MessagePackSerializer.Serialize<Receipt>(stored, s_options), s_options)!;
		Assert.That(read.Notes.AsSpan().ToArray(), Is.EqualTo(new[] { "a", "b" }));
	}

	[Test]
	public void PrintingAStoredUpdate_LeavesItAsItIs() {
		var cache = new LabelCache();
		var update = new Label { Id = 1, Tags = ["a"] }.ToUpdate();
		cache.AddOrUpdate(update);
		cache.TryGet(1, out var stored);
		var tags = PragueCollectionsMarshal.AsArray(stored!.Tags);

		_ = stored.ToString();
		_ = stored.ToUpdate();
		Assert.That(PragueCollectionsMarshal.AsArray(stored.Tags), Is.SameAs(tags));
	}

	[Test]
	public void ARow_IsWrittenAsJson_ForTheInspectionApi() {
		var json = System.Text.Json.JsonSerializer.Serialize(new Order { Id = 1, Tags = ["a", "b"], Lines = [new Line { Sku = "x" }] });
		Assert.That(json, Does.Contain("\"Tags\":[\"a\",\"b\"]").And.Contain("\"Sku\":\"x\"").And.Not.Contain("PragueMetadata"));
	}

	[Test]
	public void AReadOnlyRow_WithRequiredMembers_RoundTrips() {
		var row = new Seat { Hall = 1, Number = 2, WatcherIds = [3], SoldAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
		var read = MessagePackSerializer.Deserialize<Seat>(MessagePackSerializer.Serialize(row, s_options), s_options)!;
		Assert.That(read.CacheEquals(row), Is.True);
	}
}

[MessagePackObject]
public class PlainLine {
	[Key(0)] public string Sku { get; set; } = "";
	[Key(1)] public int Quantity { get; set; }
	[Key(2)] public List<List<int>> Slots { get; set; } = [];

	/// <summary>Why a topic written by a class without numbers has to be written again: the upgrade guide says so.</summary>
	[Test]
	public void ARecordWithNames_IsNotReadByNumber() {
		var named = MessagePackSerializer.Serialize(new Dictionary<string, object> { ["Id"] = 1, ["TeamId"] = 2 }, PragueMessagePack.Options);

		Assert.That(() => MessagePackSerializer.Deserialize<Player>(named, PragueMessagePack.Options), Throws.InstanceOf<MessagePackSerializationException>());
	}
}
