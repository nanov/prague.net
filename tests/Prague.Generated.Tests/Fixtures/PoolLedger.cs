namespace Prague.Generated.Tests;

using System.Diagnostics.Tracing;
using NUnit.Framework;

/// <summary>
///   Every array rented from a shared <see cref="System.Buffers.ArrayPool{T}" /> on this thread while it lives,
///   by the runtime's own pool events (dispatched on the renting thread): what is still out is a leak.
/// </summary>
internal sealed class PoolLedger : EventListener {
	private readonly int _thread = Environment.CurrentManagedThreadId;
	private readonly HashSet<int> _out = [];
	private bool _recording = true;
	private int _rented;

	protected override void OnEventSourceCreated(EventSource source) {
		if (source.Name == "System.Buffers.ArrayPoolEventSource")
			EnableEvents(source, EventLevel.Verbose);
	}

	protected override void OnEventWritten(EventWrittenEventArgs e) {
		if (!_recording || Environment.CurrentManagedThreadId != _thread || e.Payload is not { Count: > 0 })
			return;
		if (e.EventName == "BufferRented") {
			_rented++;
			_out.Add((int)e.Payload[0]!);
		} else if (e.EventName == "BufferReturned")
			_out.Remove((int)e.Payload[0]!);
	}

	internal void AssertBalanced() {
		_recording = false;
		Assert.That(_rented, Is.GreaterThan(0), "no rent was seen, so nothing was checked");
		Assert.That(_out, Is.Empty, "arrays rented and never returned");
	}
}
