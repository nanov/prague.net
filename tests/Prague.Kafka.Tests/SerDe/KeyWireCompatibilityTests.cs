namespace Prague.Kafka.Tests.SerDe;

using MessagePack;
using NUnit.Framework;
using Prague.Kafka.Generated;
using Prague.Kafka.SerDe;

/// <summary>
///   Kafka compacts and partitions by key bytes, so a key (and, for outside readers, a header value) must encode
///   exactly as the MessagePack v3 release did:
///   v3's <c>TypelessContractlessStandardResolver</c> wrote top-level integers at full width. Expected bytes were
///   captured from MessagePack 3.1.12 with that resolver.
/// </summary>
[TestFixture]
public class KeyWireCompatibilityTests {
	[SetUp]
	[TearDown]
	public void Reset() => PragueMessagePack.ResetForTests();

	[Test]
	public void IntegerKeys_EncodeAtFullWidth_AsV3Did() {
		Assert.Multiple(() => {
			Assert.That(Hex<byte>(7), Is.EqualTo("CC07"));
			Assert.That(Hex<sbyte>(7), Is.EqualTo("D007"));
			Assert.That(Hex<short>(7), Is.EqualTo("D10007"));
			Assert.That(Hex<ushort>(7), Is.EqualTo("CD0007"));
			Assert.That(Hex(7), Is.EqualTo("D200000007"));
			Assert.That(Hex(7u), Is.EqualTo("CE00000007"));
			Assert.That(Hex(7L), Is.EqualTo("D30000000000000007"));
			Assert.That(Hex(7UL), Is.EqualTo("CF0000000000000007"));
			Assert.That(Hex<int?>(7), Is.EqualTo("D200000007"));
			Assert.That(Hex(-1L), Is.EqualTo("D3FFFFFFFFFFFFFFFF"));
			Assert.That(Hex<long?>(7), Is.EqualTo("D30000000000000007"));
		});
	}

	[Test]
	public void NonIntegerKeys_EncodeAsV3Did() {
		Assert.Multiple(() => {
			Assert.That(Hex("a"), Is.EqualTo("A161"));
			Assert.That(Hex(WireEnum.B), Is.EqualTo("01"));
			Assert.That(Hex('a'), Is.EqualTo("61"));
			Assert.That(Hex(true), Is.EqualTo("C3"));
			Assert.That(Hex(Guid.Empty),
				Is.EqualTo("D92430303030303030302D303030302D303030302D303030302D303030303030303030303030"));
		});
	}

	[Test]
	public void ContractlessMembers_StayCompact_AsV3Did()
		=> Assert.That(Hex(new WireRow { Id = 7, Count = 3L }), Is.EqualTo("82A2496407A5436F756E7403"));

	[Test]
	public void IntegerHeaderValues_EncodeAtFullWidth_AsV3Did() {
		Assert.Multiple(() => {
			Assert.That(Convert.ToHexString(HeadersSerDe.SerializeMessagePack(7)), Is.EqualTo("D200000007"));
			Assert.That(Convert.ToHexString(HeadersSerDe.SerializeMessagePack<long?>(7)), Is.EqualTo("D30000000000000007"));
			Assert.That(Convert.ToHexString(HeadersSerDe.SerializeMessagePack("a")), Is.EqualTo("A161"));
		});
	}

	[Test]
	public void FullWidthKey_RoundTrips()
		=> Assert.That(MessagePackSerializer.Deserialize<long>(CacheSerde<long>.Serialize(42L), PragueMessagePack.Options),
			Is.EqualTo(42L));

	private static string Hex<T>(T value) => Convert.ToHexString(CacheSerde<T>.Serialize(value));

	public enum WireEnum { A, B }

	public class WireRow {
		public int Id { get; set; }
		public long Count { get; set; }
	}
}
