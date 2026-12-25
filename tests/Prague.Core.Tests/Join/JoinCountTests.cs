namespace Prague.Core.Tests.Join;

using System.Runtime.CompilerServices;
using NUnit.Framework;

/// <summary>
///   <see cref="JoinCount{T}" />: an <see cref="int" />'s layout (the count resolvers write an int into the slot), read
///   as an int wherever one is expected, and equal to a boxed int so assertions written against int keep passing.
/// </summary>
[TestFixture]
public class JoinCountTests {
	private sealed class Book;

	[Test]
	public void HasTheLayoutOfAnInt() {
		Assert.That(Unsafe.SizeOf<JoinCount<Book>>(), Is.EqualTo(sizeof(int)));

		var raw = 7;
		Assert.That(Unsafe.As<int, JoinCount<Book>>(ref raw).Value, Is.EqualTo(7));
	}

	[Test]
	public void ReadsAsAnInt() {
		var count = new JoinCount<Book>(3);
		int n = count;

		Assert.That(n, Is.EqualTo(3));
		Assert.That(count + 1, Is.EqualTo(4));
		Assert.That(count > 2, Is.True);
		Assert.That(count == 3, Is.True);
	}

	[Test]
	public void EqualsABoxedInt_AndPrintsTheNumber() {
		var count = new JoinCount<Book>(3);

		Assert.That(count, Is.EqualTo(3));
		Assert.That(count.Equals((object)3), Is.True);
		Assert.That(count.Equals((object)4), Is.False);
		Assert.That(count, Is.EqualTo(new JoinCount<Book>(3)));
		Assert.That(count.GetHashCode(), Is.EqualTo(3.GetHashCode()));
		Assert.That(count.ToString(), Is.EqualTo("3"));
		Assert.That($"{count:D2}", Is.EqualTo("03"));
	}

	[Test]
	public void SerializesAsTheNumber() {
		var json = System.Text.Json.JsonSerializer.Serialize(new { Count = new JoinCount<Book>(3) });

		Assert.That(json, Is.EqualTo("""{"Count":3}"""));
		Assert.That(System.Text.Json.JsonSerializer.Deserialize<JoinCount<Book>>("5").Value, Is.EqualTo(5));
	}

	[Test]
	public void FormatsAsUtf8() {
		Span<byte> utf8 = stackalloc byte[8];

		Assert.That(new JoinCount<Book>(42).TryFormat(utf8, out var written, default, null), Is.True);
		Assert.That(System.Text.Encoding.UTF8.GetString(utf8[..written]), Is.EqualTo("42"));
	}

	[Test]
	public void OrdersByValue()
		=> Assert.That(new[] { new JoinCount<Book>(2), new JoinCount<Book>(0), new JoinCount<Book>(1) }.Order().Select(c => c.Value),
			Is.EqualTo(new[] { 0, 1, 2 }));

	[Test]
	public void ComparesToABoxedInt_AsItEqualsOne()
		=> Assert.That(System.Collections.Comparer.Default.Compare(new JoinCount<Book>(2), 3), Is.LessThan(0));
}
