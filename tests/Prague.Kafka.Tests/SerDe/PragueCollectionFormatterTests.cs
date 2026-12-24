namespace Prague.Kafka.Tests.SerDe;

using MessagePack;
using Prague.Core;
using Prague.Kafka;

/// <summary>
///   <see cref="PragueList{T}" /> and <see cref="PragueArray{T}" /> are on the wire what <c>List&lt;T&gt;</c> and
///   <c>T[]</c> are, in both directions, so a type can move to them without touching its topic.
/// </summary>
[TestFixture]
public class PragueCollectionFormatterTests {
	private static byte[] Write<T>(T value) => MessagePackSerializer.Serialize(value, PragueMessagePack.Options);

	private static T Read<T>(byte[] bytes) => MessagePackSerializer.Deserialize<T>(bytes, PragueMessagePack.Options)!;

	private static MutableRow Sample() => new() {
		Id = 7,
		Lines = [new() { Sku = "a" }, new() { Sku = "b" }],
		Numbers = [1, -200, 70_000],
		States = [RowState.Open, RowState.Closed],
		Groups = [["x"], [], ["y", "z"]],
		Payload = [1, 2, 255],
	};

	[Test]
	public void ReadRow_ReadsAndWritesTheBytesOfItsMutableTwin() {
		var bytes = Write(Sample());
		var row = Read<ReadRow>(bytes);

		Assert.Multiple(() => {
			Assert.That(row.Lines[1].Sku, Is.EqualTo("b"));
			Assert.That(row.Numbers.ToArray(), Is.EqualTo(new[] { 1, -200, 70_000 }));
			Assert.That(row.States[1], Is.EqualTo(RowState.Closed));
			Assert.That(row.Groups[2][1], Is.EqualTo("z"));
			Assert.That(row.Payload.ToArray(), Is.EqualTo(new byte[] { 1, 2, 255 }));
			Assert.That(Write(row), Is.EqualTo(bytes));
			Assert.That(Write(Read<MutableRow>(Write(row))), Is.EqualTo(bytes));
		});
	}

	[Test]
	public void ContractlessRow_ReadsAndWritesTheBytesOfItsMutableTwin() {
		var bytes = Write(new MutableContractless { Id = 1, Tags = ["a", "b"] });
		var row = Read<ReadContractless>(bytes);

		Assert.Multiple(() => {
			Assert.That(row.Tags.ToArray(), Is.EqualTo(new[] { "a", "b" }));
			Assert.That(Write(row), Is.EqualTo(bytes));
		});
	}

	[Test]
	public void NilAndMissingSlots_ReadAsEmpty() {
		var nil = Read<ReadRow>(Write(new MutableRow { Id = 1, Lines = null, Numbers = null, States = null, Groups = null, Payload = null }));
		var missing = Read<ReadRow>([0x91, 0x07]);

		Assert.Multiple(() => {
			foreach (var row in new[] { nil, missing }) {
				Assert.That(row.Lines.IsEmpty, Is.True);
				Assert.That(row.Numbers.IsEmpty, Is.True);
				Assert.That(row.Payload.IsEmpty, Is.True);
			}
			Assert.That(missing.Id, Is.EqualTo(7));
		});
	}

	[Test]
	public void Default_IsWrittenAsAnEmptyCollection() {
		Assert.Multiple(() => {
			Assert.That(Write(default(PragueList<int>)), Is.EqualTo(Write(new List<int>())));
			Assert.That(Write(default(PragueList<byte>)), Is.EqualTo(Write(new List<byte>())));
			Assert.That(Write(default(PragueArray<byte>)), Is.EqualTo(Write(Array.Empty<byte>())));
		});
	}

	/// <summary>MessagePack has a formatter of its own for a list and for an array of each of these, and byte's two differ.</summary>
	[Test]
	public void PrimitiveCollections_KeepTheirMutableTwinsEncoding() {
		AssertSameWire<byte>([1, 200]);
		AssertSameWire<sbyte>([1, -100]);
		AssertSameWire<short>([1, -300]);
		AssertSameWire<ushort>([1, 300]);
		AssertSameWire<int>([1, -70_000]);
		AssertSameWire<uint>([1, 70_000]);
		AssertSameWire<long>([1, long.MinValue]);
		AssertSameWire<ulong>([1, ulong.MaxValue]);
		AssertSameWire<float>([1, -1.5f]);
		AssertSameWire<double>([1, -1.5]);
		AssertSameWire<bool>([true, false]);
		AssertSameWire<char>(['a', 'я']);
		AssertSameWire<decimal>([1, -1.5m]);
		AssertSameWire<string?>(["a", null]);
		AssertSameWire<int?>([1, null]);
		AssertSameWire<DateTime>([new(2026, 12, 23, 1, 2, 3, DateTimeKind.Utc)]);
		AssertSameWire<Guid>([Guid.NewGuid()]);
		AssertSameWire<RowState>([RowState.Open, RowState.Closed]);
	}

	private static void AssertSameWire<T>(T[] items) {
		var listBytes = Write(items.ToList());
		var arrayBytes = Write(items);
		Assert.Multiple(() => {
			Assert.That(Write(PragueList.Create<T>(items)), Is.EqualTo(listBytes), $"PragueList<{typeof(T).Name}>");
			Assert.That(Write(PragueArray.Create<T>(items)), Is.EqualTo(arrayBytes), $"PragueArray<{typeof(T).Name}>");
			Assert.That(Read<PragueList<T>>(listBytes).ToArray(), Is.EqualTo(items));
			Assert.That(Read<PragueList<T>>(arrayBytes).ToArray(), Is.EqualTo(items));
			Assert.That(Read<PragueArray<T>>(arrayBytes).ToArray(), Is.EqualTo(items));
			Assert.That(Read<PragueArray<T>>(listBytes).ToArray(), Is.EqualTo(items));
		});
	}

	[Test]
	public void NullableList_KeepsNil() {
		Assert.Multiple(() => {
			Assert.That(Read<PragueList<int>?>(Write<PragueList<int>?>(null)), Is.Null);
			Assert.That(Read<PragueList<int>?>(Write<PragueList<int>?>([5]))!.Value[0], Is.EqualTo(5));
		});
	}

	/// <summary>MessagePack fills an existing array in place when the length matches; a resident row's must survive.</summary>
	[Test]
	public void DeserializingOverAnExistingList_LeavesItsArrayAlone() {
		PragueList<int> resident = [1, 2];
		var target = resident;
		MessagePackSerializer.Deserialize(Write(new List<int> { 8, 9 }), ref target, PragueMessagePack.Options);

		Assert.Multiple(() => {
			Assert.That(target.ToArray(), Is.EqualTo(new[] { 8, 9 }));
			Assert.That(resident.ToArray(), Is.EqualTo(new[] { 1, 2 }));
		});
	}

	public enum RowState { Open, Closed }

	[MessagePackObject]
	public sealed class Line {
		[Key(0)] public string Sku { get; init; } = "";
	}

	[MessagePackObject]
	public sealed class MutableRow {
		[Key(0)] public long Id { get; set; }
		[Key(1)] public List<Line>? Lines { get; set; }
		[Key(2)] public List<int>? Numbers { get; set; }
		[Key(3)] public List<RowState>? States { get; set; }
		[Key(4)] public List<List<string>>? Groups { get; set; }
		[Key(5)] public byte[]? Payload { get; set; }
	}

	[MessagePackObject]
	public sealed class ReadRow {
		[Key(0)] public long Id { get; init; }
		[Key(1)] public PragueList<Line> Lines { get; init; }
		[Key(2)] public PragueList<int> Numbers { get; init; }
		[Key(3)] public PragueList<RowState> States { get; init; }
		[Key(4)] public PragueList<PragueList<string>> Groups { get; init; }
		[Key(5)] public PragueArray<byte> Payload { get; init; }
	}

	public sealed class MutableContractless {
		public int Id { get; set; }
		public List<string> Tags { get; set; } = [];
	}

	public sealed class ReadContractless {
		public int Id { get; init; }
		public PragueList<string> Tags { get; init; }
	}
}
