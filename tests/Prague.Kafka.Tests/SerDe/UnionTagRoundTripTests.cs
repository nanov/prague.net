namespace Prague.Kafka.Tests.SerDe;

using Prague.Kafka;
using MessagePack;
using NUnit.Framework;

/// <summary>Prague's chain has no typeless tier: polymorphic members round-trip through [UnionTag].</summary>
[TestFixture]
public class UnionTagRoundTripTests {
	[Test]
	public void InterfaceMember_WithUnionTags_RoundTripsConcreteType() {
		var sent = new Holder { Shape = new Circle { Radius = 3 } };

		var bytes = MessagePackSerializer.Serialize(sent, PragueMessagePack.Options);
		var back = MessagePackSerializer.Deserialize<Holder>(bytes, PragueMessagePack.Options);

		Assert.That(back.Shape, Is.TypeOf<Circle>());
		Assert.That(((Circle)back.Shape!).Radius, Is.EqualTo(3));
	}

	/// <summary>What the docs say of an <c>object</c> member: its value is written without its type.</summary>
	[Test]
	public void ObjectMember_ComesBackWithoutItsType() {
		static object? RoundTrip(object value) => MessagePackSerializer.Deserialize<Loose>(
			MessagePackSerializer.Serialize(new Loose { Value = value }, PragueMessagePack.Options), PragueMessagePack.Options)!.Value;

		Assert.That(RoundTrip("a"), Is.EqualTo("a"));
		Assert.That(RoundTrip(true), Is.EqualTo(true));
		Assert.That(RoundTrip(7), Is.EqualTo(7));
		Assert.That(RoundTrip(new Circle { Radius = 3 }), Is.TypeOf<object[]>());
		Assert.That(RoundTrip(new Unmarked { Radius = 3 }), Is.InstanceOf<System.Collections.IDictionary>());
		Assert.That(RoundTrip(Guid.Empty), Is.TypeOf<string>());
		Assert.That(RoundTrip(1.5m), Is.TypeOf<string>());
	}

	public sealed class Unmarked {
		public int Radius { get; set; }
	}

	[MessagePackObject]
	public sealed class Loose {
		[Key(0)] public object? Value { get; set; }
	}

	[MessagePackObject]
	public sealed class Holder {
		[Key(0)] public IShape? Shape { get; set; }
	}

	[MessagePackObject]
	[UnionTag<Circle>(0)]
	[UnionTag<Square>(1)]
	public interface IShape { }

	[MessagePackObject]
	public sealed class Circle : IShape {
		[Key(0)] public int Radius { get; set; }
	}

	[MessagePackObject]
	public sealed class Square : IShape {
		[Key(0)] public int Side { get; set; }
	}
}
