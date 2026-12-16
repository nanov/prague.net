namespace Prague.Kafka.IO;

using System.Collections.Frozen;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Nanov.Kafka;
using Core;
using Filters;
using Generated;
using Internal;
using Microsoft.Extensions.Logging;
using Nanov.HighPerformance.Threading.Workers;
using Options;
using SerDe;
using Utils;

internal abstract class KafkaCacheHandler {
	internal const int COMPACTING_BUFFER_CAPACITY = 50;

	public readonly KafkaHeaderFilters HeadersFilters;

	private readonly Action<int>? _partitionCountResolved;

	public KafkaCacheHandler(KafkaHeaderFilters headersFilters, Action<int>? partitionCountResolved = null) {
		HeadersFilters = headersFilters;
		_partitionCountResolved = partitionCountResolved;
	}

	public abstract KafkaDataCacheStatistics Statistics { get; }
	internal KafkaCachesConsumerStatistics? ConsumerStatistics { get; private protected set; }
	internal void SetConsumerStatistics(KafkaCachesConsumerStatistics consumerStatistics) =>
		ConsumerStatistics = consumerStatistics;
	public abstract string Name { get; }

	public abstract Task WaitForCompletionAsync();

	// --- Raw consume path ---

	/// <summary>
	///   Process one raw message. During loading it deserializes + enriches off the native spans and
	///   compacts the materialized value by key; live it publishes the materialized value to the
	///   per-handler ring-buffer worker. All span reads complete before the caller disposes the message.
	/// </summary>
	internal abstract void DispatchRaw(in RawMessage raw, bool isLoading);

	/// <summary>Live-phase only: fire the <c>Filtered</c> after-handler (header-filtered message).</summary>
	internal abstract void PublishRawFiltered();

	/// <summary>At partition EOF: flush the object-compaction buffer to the cache, signal load complete, go live.</summary>
	internal abstract void FlushRawLoadBufferAndGoLive(AsyncCountdownEvent countdownEvent, long offset, CancellationToken ct);

	/// <summary>Tear down the live worker on shutdown.</summary>
	internal abstract void StopRawWorker();

	/// <summary>
	///   Whether the live worker has finished. Drives the shutdown diagnostic: a cache reported here as
	///   undrained is one whose after-handlers were still running when the host stopped waiting.
	/// </summary>
	internal bool IsDrained {
		get {
			var completion = WaitForCompletionAsync();
			// Canceled is the normal graceful stop -- the worker's token *is* the shutdown token. Faulted
			// is the abandonment TimeoutException from the worker's join deadline. Still pending means the
			// host stopped waiting first. Only the first of those three is a drain.
			return completion.IsCompleted && !completion.IsFaulted;
		}
	}

	/// <summary>
	///   Span-based header filtering for the raw path — producer-instance self-filter plus the handler's
	///   configured header filters, evaluated against UTF-8 name/value spans with no allocation.
	///   <para>
	///   Returns the reason rather than a bare bool, because the consume loop treats one of them differently:
	///   <see cref="HeaderGate.MissingRequiredHeader" /> is waived for a tombstone, since a delete carries no
	///   headers to satisfy a <c>WithHeaderExistsFilter</c> with and requiring one would pin the key forever —
	///   against Prague's own producer included, as <c>KafkaCacheProducer.Delete</c> stamps no user headers.
	///   <see cref="HeaderGate.SelfProduced" /> and <see cref="HeaderGate.Rejected" /> stay absolute.
	///   </para>
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal HeaderGate EvaluateHeaderGate(in RawHeaders headers) {
		var filters = HeadersFilters;
		// One bit per required header name, collected as they are resolved. Required names compose with AND: a
		// single shared bool meant any one required header satisfied all of them.
		var seen = 0UL;
		foreach (var (name, value) in headers) {
			if (System.Text.Ascii.Equals(name, KafkaCaches.ProducerInstanceIdHeaderName)
			    && value.SequenceEqual(KafkaCaches.InstanceIdBytes))
				return HeaderGate.SelfProduced;
			if (!filters.ShouldProcess(ref seen, name, value))
				return HeaderGate.Rejected;
		}

		// seen only ever collects bits that are in RequiredMask, so equality means every requirement was met.
		return seen == filters.RequiredMask ? HeaderGate.Accept : HeaderGate.MissingRequiredHeader;
	}

	internal bool IsInitialConsumeDone { get; set;}

	// Load handshake, one entry per assigned partition: the high watermark it had at assignment, replaced by
	// LOADED once its EOF reaches that watermark. The cache goes live when every partition of the topic has.
	// Touched only on the consume thread -- rebalance callbacks run inside ConsumeRaw.
	private const long LOADED = long.MaxValue;
	private readonly Dictionary<int, long> _partitionWatermarks = new();
	private int _loadedPartitions;
	// The topic's partition count from metadata at startup; 0 when unknown. Raised to the assigned count when
	// assignment shows more, so an unknown or stale count degrades to "wait for what was assigned".
	private int _expectedPartitions;
	private protected long LoadStartTimestamp;

	/// <summary>
	///   Registers an assigned partition with the load handshake. A partition seen before (a re-assignment)
	///   keeps its state. Returns <see langword="false" /> for a partition first seen after the cache went
	///   live -- partitions added to a topic at runtime are unsupported.
	/// </summary>
	internal bool TrackAssignedPartition(int partition, long highWatermark) {
		if (_partitionWatermarks.ContainsKey(partition))
			return true;
		if (IsInitialConsumeDone)
			return false;
		if (_partitionWatermarks.Count == 0)
			LoadStartTimestamp = Stopwatch.GetTimestamp();
		_partitionWatermarks.Add(partition, highWatermark);
		if (_partitionWatermarks.Count > _expectedPartitions)
			SetExpectedPartitionCount(_partitionWatermarks.Count);
		return true;
	}

	internal void SetExpectedPartitionCount(int count) {
		_expectedPartitions = count;
		Statistics.PartitionCount = count;
		_partitionCountResolved?.Invoke(count);
	}

	/// <summary>
	///   Records a partition EOF. Returns <see langword="true" /> only when every partition of the topic -- the
	///   metadata count, not just those assigned so far -- has reached its assignment-time high watermark. An EOF
	///   below the watermark (an empty fetch mid-backlog) or on an already loaded partition changes nothing.
	/// </summary>
	internal bool TryCompletePartitionLoad(int partition, long eofOffset) {
		if (!_partitionWatermarks.TryGetValue(partition, out var highWatermark) || eofOffset < highWatermark)
			return false;
		_partitionWatermarks[partition] = LOADED;
		return ++_loadedPartitions == _expectedPartitions;
	}

	internal void UpdateTopicStats(LibrdkafkaTopicStats topicStats) {
		if (topicStats.Partitions is null)
			return;

		long rxMsgs = 0, rxBytes = 0;
		int fetchQueueCount = 0, fetchQueueSize = 0;
		var fetchState = FetchState.Active;
		var any = false;
		foreach (var (partitionId, partitionStats) in topicStats.Partitions) {
			// "-1" is librdkafka's internal unassigned-partition placeholder, not a partition of the topic.
			if (partitionId == "-1")
				continue;
			any = true;
			rxMsgs += partitionStats.RxMsgs;
			rxBytes += partitionStats.RxBytes;
			fetchQueueCount += partitionStats.FetchQueueCount;
			fetchQueueSize += partitionStats.FetchQueueSize;
			// The enum runs towards Active, so the minimum is the least advanced partition: one stuck
			// partition is what a reader of a multi-partition cache needs to see.
			var state = ParseFetchState(partitionStats.FetchState);
			if (state < fetchState)
				fetchState = state;
		}

		Statistics.TotalMessagesReceived = rxMsgs;
		Statistics.TotalBytesReceived = rxBytes;
		Statistics.FetchQueueCount = fetchQueueCount;
		Statistics.FetchQueueSize = fetchQueueSize;
		Statistics.FetchState = any ? fetchState : FetchState.None;
	}

	private static FetchState ParseFetchState(string? state) => state switch {
		"active" => FetchState.Active,
		"stopping" => FetchState.Stopping,
		"stopped" => FetchState.Stopped,
		"offset-query" => FetchState.OffsetQuery,
		"offset-wait" => FetchState.OffsetWait,
		_ => FetchState.None
	};
}

internal class KafkaCacheHandler<TCacheEntity, TKey, TVlaue> : KafkaCacheHandler
	where TKey : IEquatable<TKey>
	where TVlaue : class, IDataCacheItem<TKey, TVlaue>, IEnrichable<TVlaue>, ICacheEquatable<TVlaue>, IPragueMetadataSettable,
	ICacheClonable<TVlaue>
	where TCacheEntity : IDataCache<TKey, TVlaue> {
	private readonly ICacheAfterHandler<TKey, TVlaue>[] _afterHandlers;
	private readonly TCacheEntity _cache;
	private readonly Enricher<TVlaue> _enricher;
	private readonly KafkaKeyFilters<TKey> _keyFilters;
	private readonly KafkaValueFilters<TVlaue> _valueFilters;
	private readonly ILogger _logger;
	private readonly KafkaDataCacheStatistics _statistics;

	public KafkaCacheHandler(
		TCacheEntity cache,
		KafkaDataCacheStatistics statistics,
		KafkaHeaderFilters filtes,
		KafkaKeyFilters<TKey> keyFilters,
		KafkaValueFilters<TVlaue> valueFilters,
		IEnumerable<ICacheAfterHandler<TKey, TVlaue>> afterHandlers,
		ILogger logger,
		Action<int>? partitionCountResolved = null) : base(filtes, partitionCountResolved) {
		_cache = cache;
		_statistics = statistics;
		_keyFilters = keyFilters;
		_valueFilters = valueFilters;
		_logger = logger;
		_enricher = TVlaue.GetEnricher();
		_afterHandlers = afterHandlers.ToArray();
	}

	public override KafkaDataCacheStatistics Statistics => _statistics;

	public override string Name => typeof(TCacheEntity).Name;

	public override Task WaitForCompletionAsync() {
		return _rawWorker?.Completion ?? Task.CompletedTask;
	}

	private const byte RAW_KIND_UPDATE = 0;
	private const byte RAW_KIND_DELETE = 1;
	private const byte RAW_KIND_FILTERED = 2;
	private const int RAW_WORKER_CAPACITY = 64;

	private AsyncValueSpWorker<RawWorkItem, RawLiveHandler>? _rawWorker;
	private ValueCompactingBuffer<TKey, TVlaue>? _rawLoadBuffer;

	internal override void DispatchRaw(in RawMessage raw, bool isLoading) {
		var offset = raw.Offset.Value;
		TKey key;
		try {
			key = CacheSerde<TKey>.DeserializeFromSpan(raw.Key);
		} catch (Exception e) {
			_logger.ErrorDeserializingKey(e, Name, offset);
			return;
		}

		// An empty value span is a tombstone: the log's statement that the key is gone, and no key or value
		// predicate may contradict it. Checked here — above the key gate, below the key deserialization it needs —
		// and in exactly ONE place, so the load and live branches cannot drift apart. #35 was one decision written
		// twice. The value gates further down are already downstream of it: a tombstone carries nothing to judge.
		// raw.Value is read inline rather than hoisted into a local: a local here would be live-in to the key
		// filter's catch handler below, which forces RyuJIT to emit an EH write-thru stack home for it on every
		// message, including consumers with no key filters at all.
		if (raw.Value.IsEmpty) {
			if (isLoading)
				RemoveDuringLoad(key, raw.Timestamp.UnixTimestampMs);
			else
				PublishRaw(RAW_KIND_DELETE, key, null, raw.Timestamp.UnixTimestampMs);

			return;
		}

		if (!_keyFilters.IsEmpty) {
			FilterDecision decision;
			try {
				decision = _keyFilters.Evaluate(key);
			} catch (Exception e) {
				_logger.KeyFilterError(e, Name, offset);
				decision = FilterDecision.Skip;
			}
			if (decision != FilterDecision.Accept) {
				if (isLoading) {
					if (decision == FilterDecision.Delete)
						RemoveDuringLoad(key, raw.Timestamp.UnixTimestampMs);
				} else if (decision == FilterDecision.Delete) {
					PublishRaw(RAW_KIND_DELETE, key, null, raw.Timestamp.UnixTimestampMs);
				} else {
					PublishRaw(RAW_KIND_FILTERED, default!, null, 0);
				}

				return;
			}
		}

		var timestamp = raw.Timestamp;
		var valueSpan = raw.Value;

		if (isLoading) {
			TVlaue value;
			try {
				value = CacheSerde<TVlaue>.DeserializeFromSpan(valueSpan);
			} catch (Exception e) {
				_logger.ErrorProcessingMessageDuringLoad(e, Name, offset);
				return;
			}

			if (!_valueFilters.IsEmpty) {
				FilterDecision decision;
				try {
					decision = _valueFilters.Evaluate(value);
				} catch (Exception e) {
					_logger.ValueFilterError(e, Name, offset);
					decision = FilterDecision.Skip;
				}
				if (decision != FilterDecision.Accept) {
					if (decision == FilterDecision.Delete)
						RemoveDuringLoad(key, timestamp.UnixTimestampMs);
					return;
				}
			}

			value.SetPragueMetadata(timestamp.UnixTimestampMs, offset, raw.Partition.Value);
			_enricher.Enrich(value, raw.Headers, timestamp);
			var buffer = _rawLoadBuffer ??= new ValueCompactingBuffer<TKey, TVlaue>(COMPACTING_BUFFER_CAPACITY);
			buffer.AddOrReplace(key, value, timestamp.UnixTimestampMs);
			if (buffer.IsFull(COMPACTING_BUFFER_CAPACITY))
				FlushRawLoadBufferToCache();
			return;
		}

		// live phase
		TVlaue liveValue;
		try {
			liveValue = CacheSerde<TVlaue>.DeserializeFromSpan(valueSpan);
		} catch (Exception e) {
			_logger.ErrorProcessingMessage(e, Name, offset);
			return;
		}

		if (!_valueFilters.IsEmpty) {
			FilterDecision decision;
			try {
				decision = _valueFilters.Evaluate(liveValue);
			} catch (Exception e) {
				_logger.ValueFilterError(e, Name, offset);
				decision = FilterDecision.Skip;
			}
			if (decision != FilterDecision.Accept) {
				PublishRaw(decision == FilterDecision.Delete ? RAW_KIND_DELETE : RAW_KIND_FILTERED,
					key, null, timestamp.UnixTimestampMs);
				return;
			}
		}

		liveValue.SetPragueMetadata(timestamp.UnixTimestampMs, offset, raw.Partition.Value);
		_enricher.Enrich(liveValue, raw.Headers, timestamp);
		PublishRaw(RAW_KIND_UPDATE, key, liveValue, timestamp.UnixTimestampMs);
	}

	internal override void PublishRawFiltered()
		=> PublishRaw(RAW_KIND_FILTERED, default!, null, 0);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void PublishRaw(byte kind, TKey key, TVlaue? value, long timestampMs) {
		var worker = _rawWorker;
		if (worker is null)
			return;
		using var scope = worker.Publish();
		if (!scope.IsOpen)
			return;
		ref var slot = ref scope.Event();
		slot.Kind = kind;
		slot.Key = key;
		slot.Value = value;
		slot.TimestampMs = timestampMs;
	}

	/// <summary>
	///   Load-phase delete: cancel any buffered value for the key and remove an already-flushed one from the cache.
	/// </summary>
	private void RemoveDuringLoad(TKey key, long timestampMs) {
		_rawLoadBuffer?.Remove(key);
		_cache.Remove(key, timestampMs, out _);
	}

	/// <summary>
	///   Drain the load-phase compaction buffer into the cache.
	///   Cache mutation failures are deliberately NOT caught. Bad <i>input</i> is skippable and is
	///   already handled upstream (a failed deserialization logs and drops that one message); a failed
	///   <i>state mutation</i> is not: <c>InMemoryDataCache.AddOrUpdate</c> mutates the store before
	///   walking the indexes, so a throw mid-walk leaves the store and the not-yet-visited indexes
	///   permanently divergent. Continuing past that would go live on a knowingly corrupt cache, so the
	///   exception is allowed to reach <c>ConsumeRawLoop</c>, which latches fatal and faults the load.
	/// </summary>
	private void FlushRawLoadBufferToCache() {
		if (_rawLoadBuffer is null)
			return;
		foreach (var (value, ts) in _rawLoadBuffer)
			_cache.AddOrUpdate(value, ts);

		_rawLoadBuffer.Clear();
	}

	internal override void FlushRawLoadBufferAndGoLive(AsyncCountdownEvent countdownEvent, long offset, CancellationToken ct) {
		var loadTime = Stopwatch.GetElapsedTime(LoadStartTimestamp);
		FlushRawLoadBufferToCache();
		_rawLoadBuffer = null;
		_logger.CacheLoaded(Name, offset, loadTime.TotalMilliseconds);
		_statistics.SetInitialLoad(loadTime);
		countdownEvent.Signal(loadTime);
		_rawWorker = new AsyncValueSpWorker<RawWorkItem, RawLiveHandler>(new RawLiveHandler(this), RAW_WORKER_CAPACITY);
		_rawWorker.Start(ct);
	}

	internal override void StopRawWorker()
		=> _rawWorker?.Dispose();

	private ValueTask ApplyRawLiveAsync(byte kind, TKey key, TVlaue? value, long timestampMs)
		=> kind switch {
			RAW_KIND_UPDATE => HandleRawLiveUpdate(key, value!, timestampMs),
			RAW_KIND_DELETE => HandleRawLiveDelete(key, timestampMs),
			_ => ExecuteAfterHandlers(UpdateType.Filtered, default!, null, null)
		};

	private ValueTask HandleRawLiveUpdate(TKey key, TVlaue value, long timestampMs) {
		var updateResult = _cache.AddOrUpdate(value, timestampMs, out var old);
		return (updateResult, old) switch {
			(false, _) => ExecuteAfterHandlers(UpdateType.Same, key, value, null),
			(_, null) => ExecuteAfterHandlers(UpdateType.Add, key, value, null),
			_ => ExecuteAfterHandlers(UpdateType.Update, key, value, old)
		};
	}

	private ValueTask HandleRawLiveDelete(TKey key, long timestampMs) {
		if (!_cache.Remove(key, timestampMs, out var old))
			return ValueTask.CompletedTask;
		return ExecuteAfterHandlers(UpdateType.Delete, key, null, old);
	}

	private struct RawWorkItem {
		public byte Kind;
		public TKey Key;
		public TVlaue? Value;
		public long TimestampMs;
	}

	/// <summary>
	///   Live-phase apply on <see cref="AsyncValueSpWorker{T, THandler}"/>: the loop runs on the ThreadPool and holds
	///   no thread while the ring is empty. A cache without after-handlers completes every item synchronously.
	/// </summary>
	private readonly struct RawLiveHandler(KafkaCacheHandler<TCacheEntity, TKey, TVlaue> owner) : IAsyncValueWorkerHandler<RawWorkItem> {
		public ValueTask HandleAsync(ref HandleScope<RawWorkItem> scope, CancellationToken cancellationToken) {
			ref var slot = ref scope.Event();
			var kind = slot.Kind;
			var key = slot.Key;
			var value = slot.Value;
			var ts = slot.TimestampMs;
			scope.Release();
			return owner.ApplyRawLiveAsync(kind, key, value, ts);
		}

		// Released slots drop their references, so the ring does not keep the last applied values alive.
		public void Clear(ref RawWorkItem value) {
			value.Key = default!;
			value.Value = null;
		}

		public void OnError(Exception error) => owner._logger.LiveApplyError(error, owner.Name);

		public ValueTask OnCompletedAsync(Exception? error) => default;
	}

	[MethodImpl(MethodImplOptions.AggressiveOptimization)]
	private async ValueTask ExecuteAfterHandlers(UpdateType type, TKey key, TVlaue? value, TVlaue? old) {
		foreach (var handler in _afterHandlers)
			try {
				await handler.Handle(type, key, value, old);
			}
			catch (Exception e) {
				_logger.AfterHandlerError(e);
			}
	}

}

internal class KafkaCacheConsumer : IDisposable {
	private readonly IRawConsumer _rawConsumer;
	private readonly FrozenDictionary<string, KafkaCacheHandler>.AlternateLookup<ReadOnlySpan<char>> _handlersByName;
	private readonly CancellationTokenSource _cts = new();

	// Set before _cts is released so a shutdown-path Cancel skips a source it no longer owns. Stop and
	// Dispose are sequential on every path that reaches here (host shutdown, DI disposal, tests).
	private volatile bool _disposed;

	private readonly FrozenDictionary<string, KafkaCacheHandler> _handlers;
	private readonly ILogger<KafkaCacheConsumer> _logger;

	private readonly AsyncCountdownEvent _manualReset;

	private readonly KafkaCachesConsumerStatistics _statistics;
	private readonly string[] _topics;

	private int _assignedPartitions;
	private Task? _channelLoopTask;

	public KafkaCacheConsumer(
		IKafkaCacheBuilderProvider kafkaCacheBuilderProvider,
		KafkaCachesGlobalOptions globalOptions,
		KafkaCachesOptions configuration,
		KafkaCacheHandlers kafkaCacheHandlers,
		KafkaCachesConsumerStatistics statistics,
		ILogger<KafkaCacheConsumer> logger) {
		_statistics = statistics;
		_statistics.LastPollTimestamp = Stopwatch.GetTimestamp();
		_logger = logger;
		_handlers = kafkaCacheHandlers.Handlers;
		foreach (var handler in _handlers.Values)
			handler.SetConsumerStatistics(_statistics);
		_topics = _handlers.Keys.ToArray();
		_manualReset = new AsyncCountdownEvent(_handlers.Count, statistics);

		var clientSettings = configuration.ClientSettings.ToDictionary(kv => kv.Key, kv => kv.Value);
		// A caller-supplied group.id must win. The initializer below is applied after the dictionary, so
		// hardcoding InstanceId here silently discarded it and forced every consumer in the process into a
		// single group -- where one member leaving triggers a rebalance that can stall another member's
		// initial load indefinitely.
		clientSettings.TryGetValue("group.id", out var configuredGroupId);

		var config = new ConsumerConfig(clientSettings) {
			BootstrapServers = configuration.BootstrapServers,
			PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky, // better safe then sorry
			// TODO: add sensible conifg for fast consume, minumum latency
			AllowAutoCreateTopics = false,
			EnablePartitionEof = true,
			GroupId = string.IsNullOrWhiteSpace(configuredGroupId) ? KafkaCaches.InstanceId.ToString() : configuredGroupId,
			AutoOffsetReset = AutoOffsetReset.Earliest,
			EnableAutoCommit = false,
			EnableAutoOffsetStore = false,
			FetchWaitMaxMs = 250,
			StatisticsIntervalMs =
				globalOptions is { KafkaStatisticsEnabled: true, StatisticsIntervalSeconds: > 1 }
					? (int)TimeSpan.FromSeconds(globalOptions.StatisticsIntervalSeconds).TotalMilliseconds
					: 0
		};

		_handlersByName = _handlers
			.ToFrozenDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal)
			.GetAlternateLookup<ReadOnlySpan<char>>();
		_rawConsumer = BuildRawConsumer(kafkaCacheBuilderProvider, config, configuration.OAuthBearerTokenRefreshHandler);
	}

	public Task WaitForInitialLoadAsync(CancellationToken ct = default) {
		return _manualReset.WaitAsync(ct);
	}

	/// <summary>Caches that have not yet observed partition EOF — what a stalled load is waiting on.</summary>
	// Reports the cache name, not the topic key: the topic is runtime configuration (often generated),
	// the cache name is what a reader maps back to code.
	internal IEnumerable<string> PendingCaches
		=> _handlers.Where(kv => !kv.Value.IsInitialConsumeDone).Select(kv => kv.Value.Name);

	internal Task ExecuteAsync(CancellationToken ct) {
		var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ct);
		// Dedicated thread — the raw loop is fully synchronous per message (no per-message await);
		// per-handler ring-buffer workers start at each cache's partition EOF.
		//
		// The linked source is disposed by the delegate itself, the only place guaranteed to run after
		// the loop has stopped reading its token. That is also why the task is scheduled with None
		// rather than cts.Token: a token already cancelled at schedule time would leave the delegate
		// unrun, leaking the linked registration and skipping the loop's finally, which is what closes
		// the librdkafka consumer. The loop polls ct itself, so scheduling it unconditionally costs a
		// single cancellation check and guarantees the consumer is always disposed.
		_channelLoopTask = Task.Factory.StartNew(
			() => {
				try {
					ConsumeRawLoop(_rawConsumer, cts.Token);
				}
				finally {
					cts.Dispose();
				}
			},
			CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
		return Task.CompletedTask;
	}

	/// <summary>Caches whose live worker has not finished — what a stalled shutdown is waiting on.</summary>
	internal IEnumerable<string> DrainingCaches
		=> _handlers.Where(kv => !kv.Value.IsDrained).Select(kv => kv.Value.Name);

	/// <summary>
	///   Stops the raw loop and drains the live workers.
	///   <para>
	///     <paramref name="cancellationToken" /> is the host's shutdown token: when it fires the host has
	///     stopped waiting, which is not a Prague fault, so the wait is abandoned rather than thrown out
	///     of <see cref="Microsoft.Extensions.Hosting.IHostedService.StopAsync(CancellationToken)" />. The caller reports what was still draining.
	///   </para>
	/// </summary>
	internal async Task WaitForCompletionAsync(CancellationToken cancellationToken = default) {
		if (!_disposed)
			_cts.Cancel();
		// Order matters: the raw loop's finally stops every handler worker and disposes the consumer
		// (leave-group), so await the loop first, then drain the workers. On a graceful stop both complete
		// as Canceled, an abandoned worker faults with TimeoutException (#50), and WaitAsync throws
		// OperationCanceledException once the host gives up -- SuppressThrowing folds all three into
		// "stop waiting", leaving the diagnostic to the caller.
		if (_channelLoopTask is not null)
			await _channelLoopTask.WaitAsync(cancellationToken)
				.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
		await Task.WhenAll(_handlers.Values.Select(h => h.WaitForCompletionAsync()))
			.WaitAsync(cancellationToken)
			.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
	}

	/// <summary>
	///   Releases the loop token source. Cancelling first means a consumer disposed without a prior
	///   StopAsync (DI teardown of a host that never stopped) still tears its raw loop down.
	/// </summary>
	public void Dispose() {
		if (_disposed)
			return;
		_disposed = true;
		_cts.Cancel();
		_cts.Dispose();
	}

	private IRawConsumer BuildRawConsumer(IKafkaCacheBuilderProvider provider, ConsumerConfig config,
		Action<IClient, string>? oAuthBearerTokenRefreshHandler) {
		var rawBuilder = provider.NewRawConsumerBuilder(config);
		if (oAuthBearerTokenRefreshHandler is not null)
			rawBuilder.SetOAuthBearerTokenRefreshHandler(oAuthBearerTokenRefreshHandler);
		rawBuilder.SetPartitionsAssignedHandler((c, partitions) => {
			_assignedPartitions += partitions.Count;
			_statistics.SetAssignedPartitions(_assignedPartitions);
			_statistics.HasLostPartitions = false;
			foreach (var partition in partitions) {
				_logger.AssignedToTopic(partition.Topic, partition.Partition.Value);
				var watermaker = c.QueryWatermarkOffsets(partition, TimeSpan.FromSeconds(10));
				if (watermaker is null) {
					_logger.NullWatermark(partition.Topic);
					throw new Exception($"Kafka returned null watermark for topic: {partition.Topic}");
				}

				if (!_handlers.TryGetValue(partition.Topic, out var handler))
					continue;
				if (!handler.TrackAssignedPartition(partition.Partition.Value, watermaker.High.Value))
					_logger.PartitionAddedAfterLoad(handler.Name, partition.Topic, partition.Partition.Value);
				_statistics.Caches[partition.Topic].AssignedPartitionCount++;
			}
		});
		rawBuilder.SetPartitionsRevokedHandler((_, partitions) => {
			_assignedPartitions -= partitions.Count;
			_statistics.SetAssignedPartitions(_assignedPartitions);
			foreach (var partition in partitions)
				if (_statistics.Caches.TryGetValue(partition.Topic, out var cacheStats))
					cacheStats.AssignedPartitionCount--;
		});
		rawBuilder.SetPartitionsLostHandler((_, partitions) => {
			_assignedPartitions -= partitions.Count;
			_statistics.SetAssignedPartitions(_assignedPartitions);
			_statistics.HasLostPartitions = true;
			foreach (var partition in partitions)
				if (_statistics.Caches.TryGetValue(partition.Topic, out var cacheStats))
					cacheStats.AssignedPartitionCount--;
		});
		rawBuilder.SetErrorHandler((_, e) => _logger.ConsumerError(e.Reason));
		if (config.StatisticsIntervalMs is > 0)
			rawBuilder.SetStatisticsHandler((ReadOnlySpan<byte> s) => {
				_statistics.TakeCachesSnapshot(DateTimeOffset.UtcNow);
				var snapshot = System.Text.Json.JsonSerializer.Deserialize(s, LibrdkafkaStatsJsonContext.Default.LibrdkafkaStatsSnapshot);
				_statistics.UpdateFromLibrdkafkaStats(snapshot);
				if (snapshot.Topics is not null)
					foreach (var (topicName, topicStats) in snapshot.Topics)
						if (_handlers.TryGetValue(topicName, out var handler))
							handler.UpdateTopicStats(topicStats);
			});

		return rawBuilder.BuildRaw();
	}

	/// <summary>
	///   Sets each cache's load target to its topic's partition count, so the load waits for every partition of
	///   the topic, not only those a given assign callback delivered. Read once, before subscribing. A topic the
	///   metadata does not list (not created yet) or a metadata failure leaves the target at 0, and the
	///   handshake falls back to the partitions actually assigned.
	/// </summary>
	private void ResolveExpectedPartitionCounts(IClient client) {
		try {
			using var admin = new DependentAdminClientBuilder(client.Handle).Build();
			foreach (var (topic, handler) in _handlers) {
				var metadata = admin.GetMetadata(topic, TimeSpan.FromSeconds(10));
				foreach (var topicMetadata in metadata.Topics)
					if (topicMetadata.Topic == topic && topicMetadata.Error.Code == ErrorCode.NoError)
						handler.SetExpectedPartitionCount(topicMetadata.Partitions.Count);
			}
		} catch (KafkaException) {
			// Fall back to the assigned partitions; the load still completes, as it did before the lookup existed.
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private KafkaCacheHandler? ResolveHandler(ReadOnlySpan<byte> topicUtf8, Span<char> scratch) {
		var charCount = System.Text.Encoding.UTF8.GetChars(topicUtf8, scratch);
		return _handlersByName.TryGetValue(scratch[..charCount], out var handler) ? handler : null;
	}

	private void ConsumeRawLoop(IRawConsumer consumer, CancellationToken ct) {
		Span<char> topicScratch = stackalloc char[256];
		try {
			ResolveExpectedPartitionCounts(consumer);
			consumer.Subscribe(_topics);
			var loadingCount = _topics.Length;
			while (!ct.IsCancellationRequested)
				try {
					using var raw = consumer.ConsumeRaw(100);
					_statistics.LastPollTimestamp = Stopwatch.GetTimestamp();

					if (ct.IsCancellationRequested || raw.IsEmpty)
						continue;

					var handler = ResolveHandler(raw.Topic, topicScratch);

					if (raw.IsPartitionEOF) {
						if (loadingCount == 0
						    || handler is null
						    || handler.IsInitialConsumeDone
						    || !handler.TryCompletePartitionLoad(raw.Partition.Value, raw.Offset.Value))
							continue;

						loadingCount--;
						handler.IsInitialConsumeDone = true;
						handler.FlushRawLoadBufferAndGoLive(_manualReset, raw.Offset.Value, ct);
						continue;
					}

					if (handler is null)
						continue;

					HeaderGate gate;
					try {
						gate = handler.EvaluateHeaderGate(raw.Headers);
					} catch (Exception e) {
						// The header gate runs first, on raw wire bytes, and invokes a user-supplied predicate —
						// exactly like the key and value gates, which have always caught and degraded. Without this
						// the enclosing catch rethrows, the loop exits, and the finally stops the raw worker of
						// EVERY cache on this consumer; the poisoned record then replays from the log on restart.
						//
						// Caught by origin, not by type. Nothing inside the gate observes this token or talks to the
						// broker, so anything thrown here is the user's predicate (or a bug in header enumeration) —
						// never cancellation, never a broker error. Filtering on the exception TYPE would let a
						// predicate impersonate either: an OperationCanceledException would reach the shutdown
						// handler and stop the loop with nobody having asked, and a KafkaException would reach the
						// broker-error handler and latch the consumer fatal. A real shutdown is distinguished by the
						// token instead, which is the only thing that actually knows -- and it is surfaced as a
						// cancellation bound to that token, not as the predicate's own exception, so a predicate that
						// happens to die mid-shutdown takes the graceful path rather than latching the consumer fatal.
						//
						// Mapped to Rejected, not to a waived reason: the key and value gates already settle that a
						// predicate we could not evaluate must not admit the message, and a throw must never become
						// a way for a foreign tombstone to cross a sub-stream gate.
						ct.ThrowIfCancellationRequested();
						_logger.HeaderFilterError(e, handler.Name, raw.Offset.Value);
						gate = HeaderGate.Rejected;
					}

					if (gate != HeaderGate.Accept) {
						// A tombstone is not dropped merely for lacking a required header — a delete carries none,
						// so a WithHeaderExistsFilter would otherwise pin the key forever, against Prague's own
						// producer included. The other two reasons stay absolute: an explicit reject is how a
						// consumer selects a sub-stream of a shared topic, and the self-filter is what stops a
						// producer re-consuming its own writes. raw.Value is read only on this rejected path.
						if (gate != HeaderGate.MissingRequiredHeader || !raw.Value.IsEmpty) {
							if (handler.IsInitialConsumeDone)
								handler.PublishRawFiltered();
							continue;
						}
					}

					handler.DispatchRaw(in raw, !handler.IsInitialConsumeDone);
				}
				catch (OperationCanceledException) {
					_manualReset.TrySetCanceled();
					break;
				}
				catch (KafkaException e) when (e.Error.IsFatal) {
					_statistics.IsFatalLatched = true;
					_logger.FatalKafkaError(e);
					_manualReset.TrySetException(e);
					throw;
				}
				catch (KafkaException e) when (e.Error.IsFatal is false) {
					if (KafkaErrorHandling.IsErrorFatal.TryGetValue(e.Error.Code, out var isAppFatal) && isAppFatal) {
						_statistics.IsFatalLatched = true;
						_logger.AppFatalKafkaError(e, e.Error.Code.ToString());
						_manualReset.TrySetException(e);
						throw;
					}

					_logger.NonFatalKafkaError(e);
				}
				catch (Exception e) {
					_statistics.IsFatalLatched = true;
					_logger.UnexpectedError(e);
					throw;
				}
		}
		catch (OperationCanceledException) {
			_manualReset.TrySetCanceled();
		}
		catch (Exception ex) {
			_statistics.IsFatalLatched = true;
			_manualReset.TrySetException(ex);
		}
		finally {
			foreach (var handler in _handlers.Values)
				handler.StopRawWorker();
			consumer.Dispose();
		}
	}
}

internal static partial class KafkaCacheConsumerLog {

	[LoggerMessage(Level = LogLevel.Warning,
		Message = "[Prague] Key ring buffer for {CacheName} calculated size {CalculatedSize} exceeds max {MaxSize}, large keys will fall back to heap allocation")]
	public static partial void KeyRingBufferExceedsMax(this ILogger logger, string cacheName, int calculatedSize, int maxSize);

	[LoggerMessage(Level = LogLevel.Error,
		Message = "[Prague] Error applying a live message to {CacheName}")]
	public static partial void LiveApplyError(this ILogger logger, Exception exception, string cacheName);

	[LoggerMessage(Level = LogLevel.Error, Message = "Error executing after handler")]
	public static partial void AfterHandlerError(this ILogger logger, Exception exception);

	[LoggerMessage(Level = LogLevel.Error,
		Message = "[Prague] Error processing message during load {CacheName} - {Offset}")]
	public static partial void ErrorProcessingMessageDuringLoad(this ILogger logger, Exception exception, string cacheName, long offset);

	[LoggerMessage(Level = LogLevel.Information,
		Message = "[Prague] Kafka Cache {CacheName} loaded to offset {Offset} in {LoadTimeMs} ms")]
	public static partial void CacheLoaded(this ILogger logger, string cacheName, long offset, double loadTimeMs);

	[LoggerMessage(Level = LogLevel.Error,
		Message = "[Prague] Error deserializing key {CacheName} - {Offset}")]
	public static partial void ErrorDeserializingKey(this ILogger logger, Exception exception, string cacheName, long offset);

	[LoggerMessage(Level = LogLevel.Error,
		Message = "[Prague] Header filter threw for {CacheName} - {Offset}; message rejected")]
	public static partial void HeaderFilterError(this ILogger logger, Exception exception, string cacheName,
		long offset);

	[LoggerMessage(Level = LogLevel.Error,
		Message = "[Prague] Key filter predicate threw for {CacheName} - {Offset}")]
	public static partial void KeyFilterError(this ILogger logger, Exception exception, string cacheName, long offset);

	[LoggerMessage(Level = LogLevel.Error,
		Message = "[Prague] Value filter predicate threw for {CacheName} - {Offset}")]
	public static partial void ValueFilterError(this ILogger logger, Exception exception, string cacheName, long offset);

	[LoggerMessage(Level = LogLevel.Error,
		Message = "[Prague] Error processing message {CacheName} - {Offset}")]
	public static partial void ErrorProcessingMessage(this ILogger logger, Exception exception, string cacheName, long offset);

	[LoggerMessage(Level = LogLevel.Warning,
		Message = "[Prague] Shutdown stopped waiting after {ElapsedMs} ms. Caches still draining: [{DrainingCaches}]. "
			+ "Their after-handlers were still running; in-flight work was abandoned.")]
	public static partial void ShutdownDrainAbandoned(this ILogger logger, double elapsedMs, string drainingCaches);

	[LoggerMessage(Level = LogLevel.Error,
		Message = "[Prague] {Service} failed; stopping the host")]
	public static partial void BackgroundServiceFailed(this ILogger logger, Exception exception, string service);

	[LoggerMessage(Level = LogLevel.Critical,
		Message = "[Prague] {Handler} channel consumption error")]
	public static partial void ChannelConsumptionError(this ILogger logger, Exception exception, string handler);

	// KafkaCacheConsumer logs

	[LoggerMessage(Level = LogLevel.Information,
		Message = "[Prague] assigned to topic {Topic} partition {Partition}")]
	public static partial void AssignedToTopic(this ILogger logger, string topic, int partition);

	[LoggerMessage(Level = LogLevel.Warning,
		Message = "[Prague] {CacheName}: partition {Partition} of {Topic} was assigned after the initial load. "
			+ "Adding partitions to a cache topic at runtime is unsupported: its records are applied through the live "
			+ "path, and per-key order is lost for any key the new partition count re-maps.")]
	public static partial void PartitionAddedAfterLoad(this ILogger logger, string cacheName, string topic, int partition);

	[LoggerMessage(Level = LogLevel.Critical,
		Message = "[Prague] Kafka returned null watermark for topic: {Topic}")]
	public static partial void NullWatermark(this ILogger logger, string topic);

	[LoggerMessage(Level = LogLevel.Error,
		Message = "Kafka caches consumer error: {Error}")]
	public static partial void ConsumerError(this ILogger logger, string error);

	[LoggerMessage(Level = LogLevel.Critical,
		Message = "Fatal error occured in Kafka Caches Consumer")]
	public static partial void FatalKafkaError(this ILogger logger, Exception exception);

	[LoggerMessage(Level = LogLevel.Warning,
		Message = "[Prague] Error deserializing to bytes {Topic} - {Offset}")]
	public static partial void DeserializationError(this ILogger logger, Exception exception, string topic, long offset);

	[LoggerMessage(Level = LogLevel.Critical,
		Message = "[Prague] App-fatal Kafka error: {Code}")]
	public static partial void AppFatalKafkaError(this ILogger logger, Exception exception, string code);

	[LoggerMessage(Level = LogLevel.Warning,
		Message = "[Prague] Non-fatal error occured in Kafka Caches Consumer")]
	public static partial void NonFatalKafkaError(this ILogger logger, Exception exception);

	[LoggerMessage(Level = LogLevel.Error,
		Message = "[Prague] Unexpected error occured in Kafka Caches Consumer")]
	public static partial void UnexpectedError(this ILogger logger, Exception exception);
}
