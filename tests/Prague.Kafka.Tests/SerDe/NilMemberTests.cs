namespace Prague.Kafka.Tests.SerDe;

using MessagePack;
using NUnit.Framework;
using Prague.Kafka;
using Prague.Kafka.Options;

/// <summary>
///   A nil in a member declared non-nullable, or a missing one, never fails a record: the consumer skips what it cannot
///   read. MessagePack 4 refuses both by default, on writes as well.
/// </summary>
[TestFixture]
public class NilMemberTests {
	private static readonly MessagePackSerializerOptions[] Options = [
		PragueMessagePack.DefaultOptions(),
		new PragueSerializationBuilder().WithMessagePackFormatterFactory(static f => MessagePackFormatterFactory.Combine(f)).Build(),
	];

	[TestCaseSource(nameof(Options))]
	public void ANullInANonNullableMember_IsWrittenAndRead(MessagePackSerializerOptions options) {
		var keyed = RoundTrip(new Keyed { Name = null!, Tags = null! }, options);
		var loose = RoundTrip(new Loose { Name = null!, Tags = null! }, options);

		Assert.That((keyed.Name, keyed.Tags), Is.EqualTo(((string?)null, (List<string>?)null)));
		Assert.That((loose.Name, loose.Tags), Is.EqualTo(((string?)null, (List<string>?)null)));
		Assert.That(RoundTrip(new Money { Amount = 3 }, options), Is.EqualTo(new Money { Amount = 3 }), "a struct's string is null until it is set");
		Assert.That(RoundTrip(new LooseMoney { Amount = 3 }, options), Is.EqualTo(new LooseMoney { Amount = 3 }));
		Assert.That(RoundTrip(new List<string> { "a", null! }, options), Is.EqualTo(new[] { "a", null }));
	}

	[TestCaseSource(nameof(Options))]
	public void AMissingRequiredMember_IsReadAsItsDefault(MessagePackSerializerOptions options) {
		var read = MessagePackSerializer.Deserialize<Needed>(new byte[] { 0x80 }, options)!;
		Assert.That((read.Id, read.Name), Is.EqualTo((0, (string?)null)));
	}

	private static T RoundTrip<T>(T value, MessagePackSerializerOptions options)
		=> MessagePackSerializer.Deserialize<T>(MessagePackSerializer.Serialize(value, options), options)!;

	[MessagePackObject]
	public sealed class Keyed {
		[Key(0)] public string Name { get; set; } = "";
		[Key(1)] public List<string> Tags { get; set; } = [];
	}

	public sealed class Loose {
		public string Name { get; set; } = "";
		public List<string> Tags { get; set; } = [];
	}

	[MessagePackObject]
	public record struct Money {
		[Key(0)] public int Amount { get; set; }
		[Key(1)] public string Currency { get; set; }
	}

	public record struct LooseMoney {
		public int Amount { get; set; }
		public string Currency { get; set; }
	}

	public sealed class Needed {
		public required int Id { get; init; }
		public required string Name { get; init; }
	}
}
