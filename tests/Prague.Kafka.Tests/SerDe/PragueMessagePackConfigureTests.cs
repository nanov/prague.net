namespace Prague.Kafka.Tests.SerDe;

using MessagePack;
using NUnit.Framework;
using Prague.Kafka.SerDe;

[TestFixture]
public class PragueMessagePackConfigureTests {
	[SetUp]
	public void ResetBeforeTest() => PragueMessagePack.ResetForTests();

	[TearDown]
	public void ResetAfterTest() => PragueMessagePack.ResetForTests();

	[Test]
	public void DefaultOptions_UsesPragueDateTimeFactoryAndTypeless() {
		var opts = PragueMessagePack.Options;

		Assert.That(opts, Is.Not.Null);
		Assert.That(opts.Resolver, Is.Not.Null);
		// Sanity: DateTime via default options must round-trip through the native int64 path.
		var dt = new DateTime(2026, 5, 17, 0, 0, 0, DateTimeKind.Utc);
		var bytes = MessagePackSerializer.Serialize(dt, opts);
		Assert.That(bytes[0], Is.EqualTo(0xd3), "DateTime must be int64-encoded (0xd3 prefix)");
	}

	/// <summary>
	///   A record written before a <c>required</c> member existed still loads, the member at its default, as with v3.
	///   MessagePack 4's default throws, and the consumer would skip the record.
	/// </summary>
	[Test]
	public void AMissingRequiredMember_ReadsAsItsDefault() {
		var old = MessagePackSerializer.Serialize(new ParcelV1 { Id = 5 }, PragueMessagePack.Options);

		var parcel = MessagePackSerializer.Deserialize<ParcelV2>(old, PragueMessagePack.Options);
		var positional = MessagePackSerializer.Deserialize<ParcelRecord>(old, PragueMessagePack.Options);

		Assert.Multiple(() => {
			Assert.That((parcel.Id, parcel.Carrier, parcel.Weight), Is.EqualTo((5, (string?)null, 0)));
			Assert.That((positional.Id, positional.Carrier), Is.EqualTo((5, (string?)null)));
		});
	}

	public class ParcelV1 {
		public int Id { get; set; }
	}

	public class ParcelV2 {
		public required int Id { get; init; }
		public required string Carrier { get; init; }
		public required int Weight { get; init; }
	}

	public record ParcelRecord(int Id, string Carrier);

	[Test]
	public void ANullHeaderValue_IsNoMessagePackValue()
		=> Assert.That(HeadersSerDe.TryDeserializeMessagePackExact<int>((byte[])null!, out _), Is.False);

	[Test]
	public void Configure_FirstCall_SetsOptions() {
		var custom = MessagePackSerializerOptions.Default;
		PragueMessagePack.Configure(custom);

		Assert.That(PragueMessagePack.Options, Is.SameAs(custom));
	}

	[Test]
	public void Configure_SameReferenceTwice_IsNoOp() {
		var custom = MessagePackSerializerOptions.Default;
		PragueMessagePack.Configure(custom);

		Assert.DoesNotThrow(() => PragueMessagePack.Configure(custom));
		Assert.That(PragueMessagePack.Options, Is.SameAs(custom));
	}

	[Test]
	public void Configure_ConflictingSecondCall_Throws() {
		var a = MessagePackSerializerOptions.Default;
		var b = MessagePackSerializerOptions.DotNetOptimized;
		PragueMessagePack.Configure(a);

		var ex = Assert.Throws<InvalidOperationException>(() => PragueMessagePack.Configure(b));
		Assert.That(ex!.Message, Does.Contain("conflicting"));
	}
}
