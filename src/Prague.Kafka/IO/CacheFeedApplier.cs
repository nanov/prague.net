namespace Prague.Kafka.IO;

using Core;
using Utils;
using Microsoft.Extensions.Logging;

internal static class CacheFeedApplier {
	/// <summary>Entries the load-phase compacting buffer holds before it flushes into the cache.</summary>
	internal const int LoadBufferCapacity = 50;
}

/// <summary>
///   The apply half of a feed: writes decoded, filtered, enriched messages into the cache. Load phase batches through a
///   compacting buffer; live phase writes directly and runs the after-handlers. Knows nothing about Kafka, so a second
///   feed type can reuse it as is.
/// </summary>
internal sealed class CacheFeedApplier<TCache, TKey, TValue>(
	TCache cache,
	IEnumerable<ICacheAfterHandler<TKey, TValue>> afterHandlers,
	ILogger logger)
	where TKey : IEquatable<TKey>
	where TValue : class, IDataCacheItem<TKey, TValue>, ICacheEquatable<TValue>, ICacheClonable<TValue>
	where TCache : IDataCache<TKey, TValue> {
	private readonly ICacheAfterHandler<TKey, TValue>[] _afterHandlers = afterHandlers.ToArray();
	private ValueCompactingBuffer<TKey, TValue>? _loadBuffer;

	public void LoadUpsert(TKey key, TValue value, long timestampMs) {
		var buffer = _loadBuffer ??= new ValueCompactingBuffer<TKey, TValue>(CacheFeedApplier.LoadBufferCapacity);
		buffer.AddOrReplace(key, value, timestampMs);
		if (buffer.IsFull(CacheFeedApplier.LoadBufferCapacity))
			FlushLoadBuffer();
	}

	/// <summary>Cancels any buffered value for the key and removes an already-flushed one from the cache.</summary>
	public void LoadRemove(TKey key, long timestampMs) {
		_loadBuffer?.Remove(key);
		cache.Remove(key, timestampMs, out _);
	}

	/// <summary>Flushes what the load phase buffered; live writes go straight to the cache from here on.</summary>
	public void EndLoad() {
		FlushLoadBuffer();
		_loadBuffer = null;
	}

	/// <summary>
	///   Cache mutation failures are deliberately NOT caught. Bad <i>input</i> is skippable and is handled upstream (a
	///   failed deserialization logs and drops that one message); a failed <i>state mutation</i> is not:
	///   <c>InMemoryDataCache.AddOrUpdate</c> mutates the store before walking the indexes, so a throw mid-walk leaves
	///   the store and the not-yet-visited indexes permanently divergent. Continuing would go live on a knowingly corrupt
	///   cache, so the exception reaches the feed's loop, which latches fatal and faults the load.
	/// </summary>
	private void FlushLoadBuffer() {
		if (_loadBuffer is null)
			return;
		foreach (var (value, ts) in _loadBuffer)
			cache.AddOrUpdate(value, ts);

		_loadBuffer.Clear();
	}

	public ValueTask LiveUpsert(TKey key, TValue value, long timestampMs) {
		var updated = cache.AddOrUpdate(value, timestampMs, out var old);
		return (updated, old) switch {
			(false, _) => RunAfterHandlers(UpdateType.Same, key, value, null),
			(_, null) => RunAfterHandlers(UpdateType.Add, key, value, null),
			_ => RunAfterHandlers(UpdateType.Update, key, value, old)
		};
	}

	public ValueTask LiveDelete(TKey key, long timestampMs)
		=> cache.Remove(key, timestampMs, out var old)
			? RunAfterHandlers(UpdateType.Delete, key, null, old)
			: ValueTask.CompletedTask;

	public ValueTask LiveFiltered() => RunAfterHandlers(UpdateType.Filtered, default!, null, null);

	private ValueTask RunAfterHandlers(UpdateType type, TKey key, TValue? value, TValue? old)
		=> _afterHandlers.Length == 0 ? ValueTask.CompletedTask : RunAfterHandlersAsync(type, key, value, old);

	private async ValueTask RunAfterHandlersAsync(UpdateType type, TKey key, TValue? value, TValue? old) {
		foreach (var handler in _afterHandlers)
			try {
				await handler.Handle(type, key, value, old).ConfigureAwait(false);
			}
			catch (Exception e) {
				logger.AfterHandlerError(e);
			}
	}
}
