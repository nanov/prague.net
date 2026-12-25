namespace Prague.CacheSources.Tests.Model;

using Prague.Core;

public enum Size : ushort { Small, Large = 40000 }

/// <summary>Every kind of member a row can have on a topic, gaps between the numbers, and the ways to stay off it.</summary>
[PragueCacheSource(Topic = "wire.everything")]
public partial class Everything {
	[PragueCacheKey, PragueField(1)] public Code Id { get; init; }
	[PragueField(2)] public bool Bool { get; init; }
	[PragueField(3)] public byte Byte { get; init; }
	[PragueField(4)] public sbyte SByte { get; init; }
	[PragueField(5)] public short Short { get; init; }
	[PragueField(6)] public ushort UShort { get; init; }
	[PragueField(7)] public int Int { get; init; }
	[PragueField(8)] public uint UInt { get; init; }
	[PragueField(9)] public long Long { get; init; }
	[PragueField(10)] public ulong ULong { get; init; }
	[PragueField(11)] public float Float { get; init; }
	[PragueField(12)] public double Double { get; init; }
	[PragueField(13)] public char Char { get; init; }
	[PragueField(14)] public decimal Decimal { get; init; }
	[PragueField(15)] public string Text { get; init; } = "text";
	[PragueField(16)] public Guid Guid { get; init; }
	[PragueField(17)] public DateTime Time { get; init; }
	[PragueField(18)] public DateTimeOffset Offset { get; init; }
	[PragueField(19)] public TimeSpan Span { get; init; }
	[PragueField(20)] public DateOnly Day { get; init; }
	[PragueField(21)] public Size Size { get; init; } = Size.Large;
	[PragueField(22)] public Uri? Link { get; init; }
	[PragueField(23)] public (int, string) Pair { get; init; }
	[PragueField(25)] public int? MaybeInt { get; init; }
	[PragueField(26)] public double? MaybeDouble { get; init; }
	[PragueField(27)] public DateTime? MaybeTime { get; init; }
	[PragueField(28)] public Size? MaybeSize { get; init; }
	[PragueField(29)] public Amount Amount { get; init; }
	[PragueField(30)] public Amount? MaybeAmount { get; init; }
	[PragueField(31)] public PragueArray<int> Numbers { get; init; }
	[PragueField(32)] public PragueList<Amount> Amounts { get; init; }
	[PragueField(33)] public PragueList<Tree> Trees { get; init; }
	[PragueField(34)] public PragueList<int>? MaybeList { get; init; }
	[PragueField(60)] public int @event { get; init; } = 7;
	[PragueField(61)] public int Sum => Int + @event;
	[PragueIgnore] public int Local { get; init; } = 5;
	[PragueCacheHeader("both"), PragueField(62)] public string? Both { get; init; }
	[PragueCacheHeader("only")] public string? Only { get; init; }
}

/// <summary>A key that is a struct of its own.</summary>
public readonly record struct Code([property: PragueField(1)] string Shop, [property: PragueField(2)] int Number);

public struct Amount : IEquatable<Amount> {
	[PragueField(1)] public decimal Value;
	[PragueField(2)] public string? Currency { get; set; }
	public readonly bool Equals(Amount other) => Value == other.Value && Currency == other.Currency;
	public override readonly bool Equals(object? other) => other is Amount amount && Equals(amount);
	public override readonly int GetHashCode() => HashCode.Combine(Value, Currency);
}

/// <summary>A class that holds its own kind, and is one of the classes its members can hold.</summary>
[PragueUnion<Tree>(3), PragueUnion<Fruit>(4)]
public partial class Tree {
	[PragueField(1)] public string Name { get; init; } = "";
	[PragueField(2)] public Tree? Parent { get; init; }
	[PragueField(3)] public PragueList<Tree> Branches { get; init; }
}

public partial class Fruit : Tree {
	[PragueField(4)] public int Weight { get; init; }
}

/// <summary>A record with a primary constructor, and one more <c>required</c> member, which only a service that reads it can have.</summary>
[PragueCacheSource(Producible = false)]
public sealed partial record Reading([property: PragueCacheKey, PragueField(1)] int Id, [property: PragueField(2)] string? Unit = "kWh", [property: PragueField(5)] decimal Rate = 1.5m, [property: PragueField(6)] Size Size = Size.Large) {
	[PragueField(3)] public required double Value { get; init; }
	[PragueField(4)] public string Note { get; private init; } = "none";
}

public abstract class Entity<TKey> where TKey : struct, IEquatable<TKey> {
	[PragueCacheKey, PragueField(1)] public TKey Id { get; init; }
	[PragueField(2)] public string Label { get; init; } = "";
}

/// <summary>A row whose key and label come from a generic class.</summary>
[PragueCacheSource]
public partial class Shelf : Entity<long> {
	[PragueField(3)] public string? Room { get; init; }
	[PragueField(4)] public Place Place => new(new Spot(Id));
}

public readonly record struct Place([property: PragueField(1)] Spot Spot);

public readonly record struct Spot([property: PragueField(1)] long Number);

/// <summary>A record whose primary constructor gives a member its default.</summary>
[PragueCacheSource(Producible = false)]
public sealed partial record Price([property: PragueCacheKey, PragueField(1)] int Id, [property: PragueField(2)] string Currency = "EUR");
