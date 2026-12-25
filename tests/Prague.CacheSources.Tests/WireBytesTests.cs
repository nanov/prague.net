namespace Prague.CacheSources.Tests;

using MessagePack;
using Model;
using NUnit.Framework;
using Prague.Core;
using Prague.Kafka;

/// <summary>
///   The code Prague writes for a row against MessagePack's own for a class with <c>[Key]</c>, which is what praguec writes
///   for a schema: the same bytes, and each reads the other's.
/// </summary>
[TestFixture]
public class WireBytesTests {
	private static byte[] Write<T>(T value) => MessagePackSerializer.Serialize(value, PragueMessagePack.Options);
	private static T Read<T>(byte[] bytes) => MessagePackSerializer.Deserialize<T>(bytes, PragueMessagePack.Options)!;

	private static Everything Full(int sign = 1) => new() {
		Id = new Code("Sofia", 300), Bool = true, Byte = 200, SByte = -100, Short = (short)(-3000 * sign), UShort = 60000, Int = -70000 * sign, UInt = 4_000_000_000, Long = long.MinValue, ULong = ulong.MaxValue,
		Float = 1.5f, Double = -2.25, Char = 'ж', Decimal = 12.340m, Text = "ünï", Guid = Guid.Parse("6f9619ff-8b86-d011-b42d-00c04fc964ff"), Time = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
		Offset = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(2)), Span = TimeSpan.FromSeconds(90), Day = new DateOnly(2026, 2, 3), Size = Size.Large, Link = new Uri("https://a.b/c"), Pair = (4, "p"),
		MaybeInt = 5, MaybeDouble = 0.5, MaybeTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), MaybeSize = Size.Small, Amount = new Amount { Value = 1.5m, Currency = "EUR" }, MaybeAmount = new Amount { Value = 2 },
		Numbers = [1, -200, 70000], Amounts = [new Amount { Value = 3, Currency = "USD" }], MaybeList = [], @event = 9, Local = 6, Both = "b", Only = "o",
		Trees = [new Tree { Name = "root", Branches = [new Tree { Name = "leaf" }, new Fruit { Name = "apple", Weight = 3, Parent = new Tree { Name = "up" } }] }]
	};

	private static PlainEverything Plain(Everything row) => new() {
		Id = new PlainCode { Shop = row.Id.Shop, Number = row.Id.Number }, Bool = row.Bool, Byte = row.Byte, SByte = row.SByte, Short = row.Short, UShort = row.UShort, Int = row.Int, UInt = row.UInt, Long = row.Long, ULong = row.ULong,
		Float = row.Float, Double = row.Double, Char = row.Char, Decimal = row.Decimal, Text = row.Text, Guid = row.Guid, Time = row.Time, Offset = row.Offset, Span = row.Span, Day = row.Day, Size = row.Size, Link = row.Link, Pair = row.Pair,
		MaybeInt = row.MaybeInt, MaybeDouble = row.MaybeDouble, MaybeTime = row.MaybeTime, MaybeSize = row.MaybeSize, Amount = Of(row.Amount), MaybeAmount = row.MaybeAmount is { } amount ? Of(amount) : null,
		Numbers = [.. row.Numbers.AsSpan()], Amounts = [.. row.Amounts.AsSpan().ToArray().Select(Of)], Trees = [.. row.Trees.AsSpan().ToArray().Select(t => Of(t)!)], MaybeList = row.MaybeList is { } list ? [.. list.AsSpan()] : null,
		Event = row.@event, Sum = row.Sum, Both = row.Both
	};

	private static PlainAmount Of(Amount amount) => new() { Value = amount.Value, Currency = amount.Currency };

	private static PlainPlant? Of(Tree? tree) => tree switch {
		null => null,
		Fruit fruit => new PlainFruit { Name = fruit.Name, Parent = Of(fruit.Parent), Branches = [.. fruit.Branches.AsSpan().ToArray().Select(t => Of(t)!)], Weight = fruit.Weight },
		_ => new PlainTree { Name = tree.Name, Parent = Of(tree.Parent), Branches = [.. tree.Branches.AsSpan().ToArray().Select(t => Of(t)!)] }
	};

	private static IEnumerable<TestCaseData> Rows() {
		yield return new TestCaseData(Full()).SetName("AFullRow");
		yield return new TestCaseData(Full(-1)).SetName("AFullRow_OtherSigns");
		yield return new TestCaseData(new Everything { Id = new Code("", 0) }).SetName("AnEmptyRow");
	}

	[TestCaseSource(nameof(Rows))]
	public void ARow_HasTheBytesOfAKeyedClass(Everything row) {
		var bytes = Write(row);
		Assert.That(Convert.ToHexString(bytes), Is.EqualTo(Convert.ToHexString(Write(Plain(row)))));

		var read = Read<Everything>(bytes);
		Assert.That(Convert.ToHexString(Write(read)), Is.EqualTo(Convert.ToHexString(bytes)));
		Assert.That((read.Local, read.Only), Is.EqualTo((5, (string?)null)), "neither is in the message");
		Assert.That(read.Sum, Is.EqualTo(row.Sum));
		Assert.That(Convert.ToHexString(Write(Read<PlainEverything>(bytes))), Is.EqualTo(Convert.ToHexString(bytes)));
	}

	[Test]
	public void AMemberTheMessageLacks_KeepsItsDeclaredValue() {
		var old = Read<Everything>([0x92, 0x92, 0xA1, 0x61, 0x01, 0xC3]);
		Assert.That((old.Id, old.Bool, old.Text, old.Size, old.@event), Is.EqualTo((new Code("a", 1), true, "text", Size.Large, 7)));
		Assert.That(Read<Price>([0x91, 0x05]), Is.EqualTo(new Price(5)));
		Assert.That(Read<Price>([0x91, 0x05]).Currency, Is.EqualTo("EUR"));

		var reading = Read<Reading>([0x91, 0x05]);
		Assert.That((reading.Id, reading.Unit, reading.Value, reading.Note, reading.Rate, reading.Size), Is.EqualTo((5, "kWh", 0d, "none", 1.5m, Size.Large)));
	}

	[Test]
	public void WhatANewerProducerAdds_IsSkipped() {
		var player = Read<Player>([0x94, 0x01, 0x02, 0x93, 0x01, 0x02, 0x03, 0xA1, 0x61]);
		Assert.That((player.Id, player.TeamId), Is.EqualTo((1, 2)));
		Assert.That(Read<PragueList<Tree>>([0x92, 0x92, 0x09, 0x91, 0x01, 0x92, 0x03, 0x91, 0xA1, 0x61])[0], Is.Null, "a class added later");
	}

	[Test]
	public void ARecordWithARequiredMember_RoundTrips() {
		var row = new Reading(4, null) { Value = 2.5 };
		Assert.That(Read<Reading>(Write(row)), Is.EqualTo(row));
	}

	[Test]
	public void ADerivedClass_IsReadAsItself_AtEveryDepth() {
		var read = Read<Everything>(Write(Full())).Trees[0];
		Assert.That(read, Is.TypeOf<Tree>());
		Assert.That(read.Branches[1], Is.TypeOf<Fruit>());
		Assert.That((((Fruit)read.Branches[1]).Weight, read.Branches[1].Parent!.Name), Is.EqualTo((3, "up")));
		Assert.That(Read<Receipt>(Write<Receipt>(new Cash { Id = 1, Till = "a" })), Is.TypeOf<Cash>());
	}

	/// <summary>The base class's own members and one of its type parameter, through a message, an edit and a header.</summary>
	[Test]
	public void ARowOfAGenericBaseClass_IsReadAndEdited() {
		var row = Read<Shelf>(Write(new Shelf { Id = 7, Label = "a", Room = "b" }));
		Assert.That((row.Id, row.Label, row.Room), Is.EqualTo((7L, "a", "b")));
		var update = row.ToUpdate();
		update.Id = 8;
		update.Label = "c";
		Assert.That((update.Id, update.Label, row.Id), Is.EqualTo((8L, "c", 7L)));
	}

	/// <summary>What only a computed member or a key holds would otherwise be written by name, by reflection.</summary>
	[Test]
	public void ATypeNoStoredMemberHas_IsWrittenByNumber() {
		Assert.That(Write(new Shelf { Id = 1 }.Place), Is.EqualTo(new byte[] { 0x91, 0x91, 0x01 }));
	}

	[Test]
	public void ANilRow_IsNull() => Assert.That(Read<Order?>([0xC0]), Is.Null);
}

#pragma warning disable MsgPack111 // the gaps are what is compared
[MessagePackObject]
public class PlainEverything {
#pragma warning restore MsgPack111
	[Key(0)] public PlainCode Id { get; set; }
	[Key(1)] public bool Bool { get; set; }
	[Key(2)] public byte Byte { get; set; }
	[Key(3)] public sbyte SByte { get; set; }
	[Key(4)] public short Short { get; set; }
	[Key(5)] public ushort UShort { get; set; }
	[Key(6)] public int Int { get; set; }
	[Key(7)] public uint UInt { get; set; }
	[Key(8)] public long Long { get; set; }
	[Key(9)] public ulong ULong { get; set; }
	[Key(10)] public float Float { get; set; }
	[Key(11)] public double Double { get; set; }
	[Key(12)] public char Char { get; set; }
	[Key(13)] public decimal Decimal { get; set; }
	[Key(14)] public string? Text { get; set; }
	[Key(15)] public Guid Guid { get; set; }
	[Key(16)] public DateTime Time { get; set; }
	[Key(17)] public DateTimeOffset Offset { get; set; }
	[Key(18)] public TimeSpan Span { get; set; }
	[Key(19)] public DateOnly Day { get; set; }
	[Key(20)] public Size Size { get; set; }
	[Key(21)] public Uri? Link { get; set; }
	[Key(22)] public (int, string) Pair { get; set; }
	[Key(24)] public int? MaybeInt { get; set; }
	[Key(25)] public double? MaybeDouble { get; set; }
	[Key(26)] public DateTime? MaybeTime { get; set; }
	[Key(27)] public Size? MaybeSize { get; set; }
	[Key(28)] public PlainAmount Amount { get; set; }
	[Key(29)] public PlainAmount? MaybeAmount { get; set; }
	[Key(30)] public int[] Numbers { get; set; } = [];
	[Key(31)] public List<PlainAmount> Amounts { get; set; } = [];
	[Key(32)] public List<PlainPlant> Trees { get; set; } = [];
	[Key(33)] public List<int>? MaybeList { get; set; }
	[Key(59)] public int Event { get; set; }
	[Key(60)] public int Sum { get; set; }
	[Key(61)] public string? Both { get; set; }
}

[MessagePackObject]
public struct PlainCode {
	[Key(0)] public string? Shop { get; set; }
	[Key(1)] public int Number { get; set; }
}

[MessagePackObject]
public struct PlainAmount {
	[Key(0)] public decimal Value { get; set; }
	[Key(1)] public string? Currency { get; set; }
}

[MessagePackObject, UnionTag(typeof(PlainTree), 3), UnionTag(typeof(PlainFruit), 4)]
public abstract class PlainPlant {
	[Key(0)] public string Name { get; set; } = "";
	[Key(1)] public PlainPlant? Parent { get; set; }
	[Key(2)] public List<PlainPlant> Branches { get; set; } = [];
}

[MessagePackObject]
public class PlainTree : PlainPlant;

[MessagePackObject]
public class PlainFruit : PlainPlant {
	[Key(3)] public int Weight { get; set; }
}
