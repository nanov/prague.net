namespace Prague.Generated.Tests.Kafka;

using MessagePack;
using NUnit.Framework;
using Prague.Core;
using Prague.Kafka;

/// <summary>
///   <c>[DataCacheStringIntern(false)]</c> on a partial property: the generator emits the implementing part with
///   <c>[MessagePackFormatter(typeof(PragueStringFormatter&lt;,&gt;))]</c>, so under <see cref="PragueMessagePack.Options"/>
///   that property decodes fresh strings while every other string member stays interned.
/// </summary>
[TestFixture]
public class DataCacheStringInternTests {
	[Test]
	public void Contractless_OptedOutProperty_IsNotInterned() {
		var bytes = MessagePackSerializer.Serialize(
			new ContractlessInternModel { Code = "intern-code", Note = "intern-note", Explicit = "intern-explicit" },
			PragueMessagePack.Options);

		var a = MessagePackSerializer.Deserialize<ContractlessInternModel>(bytes, PragueMessagePack.Options);
		var b = MessagePackSerializer.Deserialize<ContractlessInternModel>(bytes, PragueMessagePack.Options);

		Assert.That(a.Note, Is.EqualTo("intern-note"));
		Assert.That(b.Note, Is.Not.SameAs(a.Note));
		Assert.That(b.Code, Is.SameAs(a.Code));
		Assert.That(b.Explicit, Is.SameAs(a.Explicit));
	}

	[Test]
	[Ignore("v4 open issue: the source-generated formatter is consulted first and cannot see the generated [MessagePackFormatter], so the opt-out does not apply to [MessagePackObject] types.")]
	public void MessagePackObject_OptedOutProperty_IsNotInterned() {
		var bytes = MessagePackSerializer.Serialize(
			new KeyedInternModel { Code = "keyed-code", Note = "keyed-note" }, PragueMessagePack.Options);

		var a = MessagePackSerializer.Deserialize<KeyedInternModel>(bytes, PragueMessagePack.Options);
		var b = MessagePackSerializer.Deserialize<KeyedInternModel>(bytes, PragueMessagePack.Options);

		Assert.That(a.Note, Is.EqualTo("keyed-note"));
		Assert.That(b.Note, Is.Not.SameAs(a.Note));
		Assert.That(b.Code, Is.SameAs(a.Code));
	}

	[Test]
	[Ignore("v4 open issue: the source-generated formatter is consulted first and cannot see the generated [MessagePackFormatter], so the opt-out does not apply to [MessagePackObject] types.")]
	public void AllowPrivateMessagePackObject_OptedOutProperty_IsNotInterned() {
		var bytes = MessagePackSerializer.Serialize(
			new PrivateKeyedInternModel { Code = "private-code", Note = "private-note" }, PragueMessagePack.Options);

		var a = MessagePackSerializer.Deserialize<PrivateKeyedInternModel>(bytes, PragueMessagePack.Options);
		var b = MessagePackSerializer.Deserialize<PrivateKeyedInternModel>(bytes, PragueMessagePack.Options);

		Assert.That(a.Note, Is.EqualTo("private-note"));
		Assert.That(b.Note, Is.Not.SameAs(a.Note));
		Assert.That(b.Code, Is.SameAs(a.Code));
	}

	[Test]
	[Ignore("v4 open issue: the source-generated formatter is consulted first and cannot see the generated [MessagePackFormatter], so the opt-out does not apply to [MessagePackObject] types.")]
	public void CustomChain_HostFactoryFirst_OptOutStillApplies() {
		// The documented WithMessagePackFormatterFactory shape: host factories first, Prague's chain after.
		var options = PragueMessagePack.CreateOptions(
			MessagePackFormatterFactory.Combine(NativeDateTimeFormatterFactory.Instance, PragueMessagePack.CreateDefaultFactory()));
		var bytes = MessagePackSerializer.Serialize(
			new KeyedInternModel { Code = "host-code", Note = "host-note" }, options);

		var a = MessagePackSerializer.Deserialize<KeyedInternModel>(bytes, options);
		var b = MessagePackSerializer.Deserialize<KeyedInternModel>(bytes, options);

		Assert.That(b.Note, Is.Not.SameAs(a.Note));
		Assert.That(b.Code, Is.SameAs(a.Code));
	}

	[Test]
	public void MessagePackObject_SuppressSourceGeneration_OptOutApplies() {
		// No source-generated formatter, so the reflection formatter reads the member attribute.
		var bytes = MessagePackSerializer.Serialize(
			new SuppressedInternModel { Code = "suppressed-code", Note = "suppressed-note" }, PragueMessagePack.Options);

		var a = MessagePackSerializer.Deserialize<SuppressedInternModel>(bytes, PragueMessagePack.Options);
		var b = MessagePackSerializer.Deserialize<SuppressedInternModel>(bytes, PragueMessagePack.Options);

		Assert.That(b.Note, Is.Not.SameAs(a.Note));
		Assert.That(b.Code, Is.SameAs(a.Code));
	}

	[Test]
	public void OptedOutProperty_WireFormat_IsUnchanged() {
		var model = new ContractlessInternModel { Code = "c", Note = "n", Explicit = "e" };
		var plain = new PlainInternModel { Code = "c", Note = "n", Explicit = "e" };

		Assert.That(MessagePackSerializer.Serialize(model, PragueMessagePack.Options),
			Is.EqualTo(MessagePackSerializer.Serialize(plain, PragueMessagePack.Options)),
			"The generated backing field must not reach the wire.");
	}

	[Test]
	public void OptedOutProperty_KeepsAccessorsAndNullability() {
		var model = new ContractlessInternModel { Code = "c", Note = null, Explicit = "e" };

		Assert.That(model.Note, Is.Null);
		Assert.That(ContractlessInternModel.Shared, Is.Null);
		ContractlessInternModel.Shared = "s";
		Assert.That(ContractlessInternModel.Shared, Is.EqualTo("s"));
	}
}

public partial class ContractlessInternModel {
	public string Code { get; set; } = "";

	[DataCacheStringIntern(false)]
	public partial string? Note { get; init; }

	[DataCacheStringIntern(true)]
	public partial string Explicit { get; set; }

	[DataCacheStringIntern(false)]
	public static partial string? Shared { get; set; }
}

public class PlainInternModel {
	public string Code { get; set; } = "";
	public string? Note { get; init; }
	public string Explicit { get; set; } = "";
}

[MessagePackObject]
public partial class KeyedInternModel {
	[Key(0)]
	public string Code { get; set; } = "";

	[Key(1)]
	[DataCacheStringIntern(false)]
	public partial string Note { get; set; }
}

[MessagePackObject(AllowPrivate = true)]
public partial class PrivateKeyedInternModel {
	[Key(0)]
	public string Code { get; set; } = "";

	[Key(1)]
	[DataCacheStringIntern(false)]
	public partial string Note { get; set; }
}

[MessagePackObject(SuppressSourceGeneration = true)]
public partial class SuppressedInternModel {
	[Key(0)]
	public string Code { get; set; } = "";

	[Key(1)]
	[DataCacheStringIntern(false)]
	public partial string Note { get; set; }
}
