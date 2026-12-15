namespace Prague.Kafka.Tests.SerDe;

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using Prague.Kafka;
using Prague.Kafka.SerDe;
using MessagePack;
using NUnit.Framework;

[TestFixture]
public class StringInterningTests {
	[Test]
	public void Deserialize_RepeatedStrings_ShareSameInstance() {
		var content = new string(new[] { 'p', 'r', 'a', 'g', 'u', 'e', '-', 'r', 'e', 'p', 'e', 'a', 't' });
		var bytes1 = MessagePackSerializer.Serialize(content, PragueMessagePack.Options);
		var bytes2 = MessagePackSerializer.Serialize(content, PragueMessagePack.Options);

		var a = MessagePackSerializer.Deserialize<string>(bytes1, PragueMessagePack.Options);
		var b = MessagePackSerializer.Deserialize<string>(bytes2, PragueMessagePack.Options);

		Assert.That(ReferenceEquals(a, b), Is.True,
			"Repeated wire strings must dedupe to the same CLR instance via PragueStringInterningFormatter.");
	}

	[Test]
	public void Deserialize_ObjectMembers_ShareSameInstance() {
		var bytes = MessagePackSerializer.Serialize(new Named { Name = "member-repeat" }, PragueMessagePack.Options);

		var a = MessagePackSerializer.Deserialize<Named>(bytes, PragueMessagePack.Options);
		var b = MessagePackSerializer.Deserialize<Named>(bytes, PragueMessagePack.Options);

		Assert.That(ReferenceEquals(a.Name, b.Name), Is.True,
			"Generated formatters must resolve string members through Prague's interning formatter.");
	}

	[Test]
	public void Deserialize_LongString_IsNotInterned() {
		var bytes = MessagePackSerializer.Serialize(new string('x', 300), PragueMessagePack.Options);

		var a = MessagePackSerializer.Deserialize<string>(bytes, PragueMessagePack.Options);
		var b = MessagePackSerializer.Deserialize<string>(bytes, PragueMessagePack.Options);

		Assert.That(a, Is.EqualTo(b));
		Assert.That(ReferenceEquals(a, b), Is.False);
	}

	[Test]
	public void Deserialize_NullString_ReturnsNull() {
		var bytes = MessagePackSerializer.Serialize<string?>(null, PragueMessagePack.Options);
		var back = MessagePackSerializer.Deserialize<string?>(bytes, PragueMessagePack.Options);
		Assert.That(back, Is.Null);
	}

	[Test]
	public void Deserialize_EmptyString_ReturnsEmpty() {
		var bytes = MessagePackSerializer.Serialize(string.Empty, PragueMessagePack.Options);
		Assert.That(MessagePackSerializer.Deserialize<string>(bytes, PragueMessagePack.Options), Is.SameAs(string.Empty));
	}

	[Test]
	public void Serialize_RoundTripsContent() {
		var s = "hello-prague-string-ünïcødé";
		var bytes = MessagePackSerializer.Serialize(s, PragueMessagePack.Options);
		var back = MessagePackSerializer.Deserialize<string>(bytes, PragueMessagePack.Options);
		Assert.That(back, Is.EqualTo(s));
	}

	[Test]
	public void Deserialize_SegmentedString_IsInterned() {
		var bytes = MessagePackSerializer.Serialize("split-across-segments", PragueMessagePack.Options);
		var first = new Segment(bytes.AsMemory(0, 7));
		var last = first.Append(bytes.AsMemory(7));
		var sequence = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);

		var a = MessagePackSerializer.Deserialize<string>(sequence, PragueMessagePack.Options);
		var b = MessagePackSerializer.Deserialize<string>(bytes, PragueMessagePack.Options);

		Assert.That(a, Is.EqualTo("split-across-segments"));
		Assert.That(b, Is.SameAs(a));
	}

	[Test]
	public void Pool_UnrootedString_IsReleasedAndReinterned() {
		using var pool = new Utf8WeakInternPool();
		var utf8 = Encoding.UTF8.GetBytes("weakly-held");
		var weak = InternAndForget(pool, utf8);

		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();

		Assert.That(weak.TryGetTarget(out _), Is.False, "The pool must not keep an interned string alive.");
		Assert.That(pool.GetOrAdd(utf8), Is.EqualTo("weakly-held"));
	}

	[Test]
	public void Pool_DeadEntries_AreSwept() {
		using var pool = new Utf8WeakInternPool();
		// A rebuild sizes the new table from the entries still alive, so a gen0 collection partway through
		// a batch would move the next threshold out of reach. Each batch stays rooted while it is added;
		// the first is released only here, for the explicit collection.
		InternThenRelease(pool, 0, 2000);
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();

		// 2000 entries sit in a 4096-slot table; growing past half of it triggers the sweep.
		var second = InternRooted(pool, 2000, 4200);

		Assert.That(pool.Count, Is.LessThan(3000), "Growing past the threshold must sweep the collected first batch.");
		GC.KeepAlive(second);
	}

	[Test]
	public void Pool_ConcurrentReaders_ConvergeOnOneInstance() {
		using var pool = new Utf8WeakInternPool();
		var utf8 = Encoding.UTF8.GetBytes("contended");
		var results = new string[64];

		Parallel.For(0, results.Length, i => results[i] = pool.GetOrAdd(utf8));

		// A thread that loses the slot CAS adopts the winner's instance, so racing misses converge on one.
		var winner = pool.GetOrAdd(utf8);
		Assert.That(results, Has.All.SameAs(winner));
	}

	[Test]
	public void Pool_NonAsciiContent_MatchesWithoutFalsePositives() {
		using var pool = new Utf8WeakInternPool();
		var a = pool.GetOrAdd(Encoding.UTF8.GetBytes("ünïcødé"));

		Assert.That(pool.GetOrAdd(Encoding.UTF8.GetBytes("ünïcødé")), Is.SameAs(a));
		Assert.That(pool.GetOrAdd(Encoding.UTF8.GetBytes("ünïcødë")), Is.EqualTo("ünïcødë"));
		Assert.That(pool.GetOrAdd(Encoding.UTF8.GetBytes("unicode")), Is.EqualTo("unicode"));
	}

	[Test]
	public void Pool_ConcurrentChurn_AlwaysReturnsMatchingContent() {
		using var pool = new Utf8WeakInternPool();
		var keys = new byte[5000][];
		for (var i = 0; i < keys.Length; i++)
			keys[i] = Encoding.UTF8.GetBytes(i % 7 == 0 ? "ключ-" + i : "key-" + i);
		var failures = 0;

		// Overlapping key ranges across threads: racing misses, hits, rebuilds, and collection of unrooted strings.
		Parallel.For(0, 8, t => {
			for (var round = 0; round < 20; round++) {
				for (var n = 0; n < keys.Length; n++) {
					var key = keys[(t * 613 + n) % keys.Length];
					if (pool.GetOrAdd(key) != Encoding.UTF8.GetString(key))
						Interlocked.Increment(ref failures);
				}
				if (t == 0 && round % 5 == 0)
					GC.Collect();
			}
		});

		Assert.That(failures, Is.Zero);
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static WeakReference<string> InternAndForget(Utf8WeakInternPool pool, byte[] utf8) => new(pool.GetOrAdd(utf8));

	// Interns [from, to) with the batch rooted while it is added, then lets it go. The list lives only in
	// this frame: a discarded return value would stay on the caller's frame until that method ends in an
	// unoptimized (Debug) build, keeping the batch alive through the caller's GC.Collect.
	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void InternThenRelease(Utf8WeakInternPool pool, int from, int to) => GC.KeepAlive(InternRooted(pool, from, to));

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static List<string> InternRooted(Utf8WeakInternPool pool, int from, int to) {
		var held = new List<string>(to - from);
		for (var i = from; i < to; i++)
			held.Add(pool.GetOrAdd(Encoding.UTF8.GetBytes("unrooted-" + i)));
		return held;
	}

	private sealed class Segment : ReadOnlySequenceSegment<byte> {
		public Segment(ReadOnlyMemory<byte> memory) => Memory = memory;

		public Segment Append(ReadOnlyMemory<byte> memory) {
			var next = new Segment(memory) { RunningIndex = RunningIndex + Memory.Length };
			Next = next;
			return next;
		}
	}

	[MessagePackObject]
	public sealed class Named {
		[Key(0)] public string? Name { get; set; }
	}
}
