namespace Prague.Codegen;

/// <summary>
///   The text of a generated cache that is the same for every row. The tokens are replaced when the cache is written:
///   <c>$Cache</c>, <c>$Row</c> and <c>$Update</c> are types, <c>$Key</c> the key's type and <c>$key</c> its member. praguec writes the same
///   text for the caches of a <c>.prague</c> schema: a change here belongs in both.
/// </summary>
internal static class CacheSourceText {
	/// <summary>The class, its constructor and what every cache declares. $Indexes is where explicit indexes are built.</summary>
	public const string Head = """
/// <summary>The cache of <see cref="$Name">$Name</see> rows.</summary>
[PragueCache$Producible]
$Access sealed partial class $Cache :
    IDataCache<$Key, $Row>,
    IDataCache<$Cache, $Key, $Row>,
    ICacheRegisterable<$Cache>$Interfaces
{
    /// <summary>The topic the rows are read from, unless a registration names another.</summary>
    public const string TopicNameTemplate = "$Topic";

    private readonly DataCacheStatistics _statistics;

    /// <summary>Creates an empty cache that reports to <paramref name="statisticsCollector"/>, if it is given one.</summary>
    public $Cache(DataCacheStatisticsCollector? statisticsCollector = null)
    {
        Cache = statisticsCollector is null
            ? new InMemoryDataCache<$Key, $Row>()
            : new InMemoryDataCache<$Key, $Row>(statisticsCollector);
        _statistics = DataCacheStatistics.Create(Cache);
        QueryParser = new RowQueryParser(this);
$Indexes        DerivedIndexes<$Cache>.Apply(this);
        Cache.AddDerivedIndexStatistics(_statistics);
    }

    /// <summary>Creates an empty cache that counts its writes when <paramref name="collectStatistics"/> is true.</summary>
    public $Cache(bool collectStatistics)
        : this(collectStatistics ? new DataCacheCountersStatisticsCollector() : null) { }

    /// <summary>The store the rows are in.</summary>
    public InMemoryDataCache<$Key, $Row> Cache { get; }

    /// <inheritdoc/>
    public DataCacheStatistics Statistics => _statistics;

    /// <inheritdoc/>
    public string TopicTemplate => TopicNameTemplate;

    /// <inheritdoc/>
    public static bool IsKeyParsable => $Parsable;

    /// <inheritdoc/>
    public IQueryParser<$Row> QueryParser { get; }

""";

	/// <summary>The writes of a cache its service produces. Any row may be an update with open edits, so every write takes them first.</summary>
	public const string Writes = """

    /// <summary>Stores a row under its key, as of now.</summary>
    public void AddOrUpdate($Row document)
        => Cache.AddOrUpdate(document.$key, Taken(document), Now());

    /// <summary>Stores a row under its key, as of <paramref name="timestamp"/> in Unix milliseconds.</summary>
    public void AddOrUpdate($Row document, long timestamp)
        => Cache.AddOrUpdate(document.$key, Taken(document), timestamp);

    /// <summary>
    /// Stores a row under its key, as of now, and gives the row it replaced. Returns false, and stores nothing, when
    /// the cache holds an equal row.
    /// </summary>
    public bool AddOrUpdate($Row document, out $Row? oldDocument)
        => Cache.AddOrUpdate(document.$key, Taken(document), Now(), out oldDocument);

    /// <summary>
    /// Stores a row under its key, as of <paramref name="timestamp"/> in Unix milliseconds, and gives the row it
    /// replaced. Returns false, and stores nothing, when the cache holds an equal row.
    /// </summary>
    public bool AddOrUpdate($Row document, long timestamp, out $Row? oldDocument)
        => Cache.AddOrUpdate(document.$key, Taken(document), timestamp, out oldDocument);

    /// <summary>Removes the row under <paramref name="key"/>, as of now.</summary>
    public void Remove($Key key) => Cache.Remove(key, Now());

    /// <summary>Removes the row under <paramref name="key"/>, as of <paramref name="timestamp"/> in Unix milliseconds.</summary>
    public void Remove($Key key, long timestamp) => Cache.Remove(key, timestamp);

    /// <summary>Removes the row under <paramref name="key"/>, as of now, and gives it. Returns false when there is none.</summary>
    public bool Remove($Key key, [MaybeNullWhen(false)] out $Row value) => Cache.Remove(key, Now(), out value);

    /// <summary>
    /// Removes the row under <paramref name="key"/>, as of <paramref name="timestamp"/> in Unix milliseconds, and gives
    /// it. Returns false when there is none.
    /// </summary>
    public bool Remove($Key key, long timestamp, [MaybeNullWhen(false)] out $Row value) => Cache.Remove(key, timestamp, out value);

    private static $Row Taken($Row document)
    {
        document.__TakeEdits();
        return document;
    }

""";

	/// <summary>The writes that take an on-write callback, which needs the update type to have anything to set.</summary>
	public const string WriteCallbacks = """

    /// <summary>
    /// Stores a row under its key, as of now. If the cache holds no equal row, <paramref name="onWrite"/> gets the row
    /// about to be stored, to edit it, and the row it replaces, or null for a new key. It runs at most once, under the
    /// store's lock: it must not use the cache, and a new key or an exception stores nothing. Returns whether the row was
    /// stored.
    /// </summary>
    /// <exception cref="global::System.InvalidOperationException"><paramref name="onWrite"/> changed the key.</exception>
    public bool AddOrUpdate($Update document, Action<$Update, $Row?> onWrite)
        => AddOrUpdate(document, Now(), onWrite, out _);

    /// <summary>
    /// Stores a row as of <paramref name="timestamp"/> in Unix milliseconds, and gives the row it replaced. <paramref
    /// name="onWrite"/> edits it first, as in the overload without a timestamp.
    /// </summary>
    /// <exception cref="global::System.InvalidOperationException"><paramref name="onWrite"/> changed the key.</exception>
    public bool AddOrUpdate($Update document, long timestamp, Action<$Update, $Row?> onWrite, out $Row? oldDocument)
    {
        ArgumentNullException.ThrowIfNull(onWrite);
        return AddOrUpdate(document, timestamp, onWrite, static (next, current, call) => call(next, current), out oldDocument);
    }

    /// <summary>
    /// Stores a row as of now. <paramref name="onWrite"/> edits it first, as in the overload without <paramref
    /// name="state"/>, which it is given so that it need not capture anything.
    /// </summary>
    /// <exception cref="global::System.InvalidOperationException"><paramref name="onWrite"/> changed the key.</exception>
    public bool AddOrUpdate<TState>($Update document, TState state, Action<$Update, $Row?, TState> onWrite)
        => AddOrUpdate(document, Now(), state, onWrite, out _);

    /// <summary>
    /// Stores a row as of <paramref name="timestamp"/> in Unix milliseconds, and gives the row it replaced. <paramref
    /// name="onWrite"/> edits it first, as in the overload without <paramref name="state"/>.
    /// </summary>
    /// <exception cref="global::System.InvalidOperationException"><paramref name="onWrite"/> changed the key.</exception>
    public bool AddOrUpdate<TState>($Update document, long timestamp, TState state, Action<$Update, $Row?, TState> onWrite, out $Row? oldDocument)
    {
        ArgumentNullException.ThrowIfNull(onWrite);
        var key = document.$key;
        return Cache.AddOrUpdate(key, Taken(document), timestamp, (key, onWrite, state), static (next, current, call) =>
        {
            // The store hands back the object it was given.
            var update = Unsafe.As<$Update>(next);
            call.onWrite(update, current, call.state);
            update.__TakeEdits();
            if (!EqualityComparer<$Key>.Default.Equals(update.$key, call.key))
                throw new InvalidOperationException("The onWrite callback changed the key of the $Name it was given. Nothing was stored.");
        }, out oldDocument);
    }

""";

	/// <summary>The writes of a cache its service only reads: the consumer's, through the interface.</summary>
	public const string InterfaceWrites = """

    // No client produces this row, so only the consumer writes it, through the interface.
    void IDataCache<$Key, $Row>.AddOrUpdate($Row document)
        => Cache.AddOrUpdate(document.$key, document, Now());

    void IDataCache<$Key, $Row>.AddOrUpdate($Row document, long timestamp)
        => Cache.AddOrUpdate(document.$key, document, timestamp);

    bool IDataCache<$Key, $Row>.AddOrUpdate($Row document, out $Row? oldDocument)
        => Cache.AddOrUpdate(document.$key, document, Now(), out oldDocument);

    bool IDataCache<$Key, $Row>.AddOrUpdate($Row document, long timestamp, out $Row? oldDocument)
        => Cache.AddOrUpdate(document.$key, document, timestamp, out oldDocument);

    void IDataCache<$Key, $Row>.Remove($Key key, long timestamp) => Cache.Remove(key, timestamp);

    bool IDataCache<$Key, $Row>.Remove($Key key, long timestamp, [MaybeNullWhen(false)] out $Row value)
        => Cache.Remove(key, timestamp, out value);

""";

	/// <summary>Reading, querying and registration. $Joins is where the joined caches are wired.</summary>
	public const string Reads = """

    /// <summary>Gives the row under <paramref name="key"/>. Returns false when there is none.</summary>
    public bool TryGet($Key key, [MaybeNullWhen(false)] out $Row document) => Cache.TryGet(key, out document);

    /// <summary>Starts a query that runs once.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public CacheQueryBuilderCombined<
        global::Prague.Core.TypeSystem.ExecutableQuery<$Cache>,
        CacheQueryBuilderCoreCombined<$Key, $Row>,
        $Key, $Row, Resolvers<BaseResolver<$Key, $Row>>, $Row> Query()
        => new(new(this), new(Cache), new(new()), 0);

    /// <summary>Starts a query that is built once and executed many times, with every value bound when it is built.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public CacheQueryBuilderCombined<
        global::Prague.Core.TypeSystem.PreparedQueryDiscriminator<$Cache>,
        PreparedNarrowers<$Key, $Row, NoArgs, EmptyNarrowers<$Key, $Row, NoArgs>>,
        $Key, $Row, Resolvers<BaseResolver<$Key, $Row>>, $Row> Prepare()
        => Cache.Prepare<$Cache, $Key, $Row, NoArgs>(this);

    /// <summary>Starts a query that is built once and takes a <typeparamref name="TArgs"/> on every execution.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public CacheQueryBuilderCombined<
        global::Prague.Core.TypeSystem.PreparedQueryDiscriminator<$Cache>,
        PreparedNarrowers<$Key, $Row, TArgs, EmptyNarrowers<$Key, $Row, TArgs>>,
        $Key, $Row, Resolvers<BaseResolver<$Key, $Row>>, $Row> Prepare<TArgs>()
        where TArgs : struct
        => Cache.Prepare<$Cache, $Key, $Row, TArgs>(this);

    static void ICacheRegisterable<$Cache>.Register(DataCacheRegistryBuildContext context)
    {
        if (context.IsRegistered<$Cache>())
            return;
        var cache = new $Cache(context.CollectStatistics);
        context.AddCache<$Cache, $Key, $Row>(cache, new CacheInfo(
            "$Cache",
            typeof($Cache),
            cache.QueryParser.QueryableFields,
            query => cache.QueryParser.StringQueryPooled(query),
            static row => (($Row)row).$key));
$Joins    }

    private static long Now() => global::System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

""";

	/// <summary>What Prague.Kafka asks of a cache it feeds.</summary>
	public const string Kafka = """

    private string? _topic;
    private int _partitionCount;

    /// <summary>The topic the rows are read from: the one its registration resolved, else <see cref="TopicNameTemplate"/>.</summary>
    public string Topic => _topic ?? TopicNameTemplate;

    /// <summary>How many partitions the topic has, read when the consumer starts. 0 until then, or when it is not known.</summary>
    public int PartitionCount => _partitionCount;

    static void global::Prague.Kafka.IKafkaConfigurable<$Cache>.ConfigureTopic($Cache cache, string topicName)
        => cache._topic = topicName;

    static void global::Prague.Kafka.IKafkaConfigurable<$Cache>.ConfigurePartitionCount($Cache cache, int partitionCount)
        => cache._partitionCount = partitionCount;

    /// <summary>Writes every row to the file at <paramref name="path"/>, as the Kafka records they would be.</summary>
    public void CreateDump(string path)
    {
        using var rows = Cache.Query().ExecutePooled();
        var records = new List<global::Prague.Kafka.Dump.PragueConsumeResult>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var headers = new global::Nanov.Kafka.Headers();
            $Row.Derich(row, headers);
            var written = new List<global::Prague.Kafka.Dump.PragueHeader>(headers.Count);
            for (var h = 0; h < headers.Count; h++)
                written.Add(new global::Prague.Kafka.Dump.PragueHeader { Key = headers[h].Key, Value = headers[h].GetValueBytes() });
            var origin = row.__PragueMetadata__;
            records.Add(new global::Prague.Kafka.Dump.PragueConsumeResult
            {
                Topic = Topic,
                Partition = origin.Partition,
                Offset = origin.Offset,
                TimestampMs = origin.Timestamp,
                Key = global::Prague.Kafka.Generated.CacheSerde<$Key>.Serialize(row.$key),
                Value = global::Prague.Kafka.Generated.CacheSerde<$Row>.Serialize(row),
                Headers = written,
            });
        }
        var bytes = global::MessagePack.MessagePackSerializer.Serialize(records, global::Prague.Kafka.PragueMessagePack.Options);
        if (global::System.IO.Path.GetDirectoryName(path) is { Length: > 0 } directory)
            global::System.IO.Directory.CreateDirectory(directory);
        global::System.IO.File.WriteAllBytes(path, bytes);
    }

""";

	/// <summary>Prague.Kafka gives every cache a producer; this one has no use for it.</summary>
	public const string NoProduce = """

    static void global::Prague.Kafka.IKafkaProducerConfigurable<$Cache>.ConfigureProducer($Cache cache, global::Prague.Kafka.IO.KafkaCacheProducer producer) { }

""";

	/// <summary>Writing rows to the topic. The partition is resolved before the store is written, so a rejected call changes nothing.</summary>
	public const string Produce = """

    private global::Prague.Kafka.IO.KafkaCacheProducer? _producer;

    static void global::Prague.Kafka.IKafkaProducerConfigurable<$Cache>.ConfigureProducer($Cache cache, global::Prague.Kafka.IO.KafkaCacheProducer producer)
        => cache._producer = producer;

    /// <summary>
    /// Stores a row as of now, and produces it when the cache did not hold an equal one. A row that replaces another
    /// goes to that one's partition, and the producer chooses a new key's.
    /// </summary>
    public void AddOrUpdateAndProduce($Row document)
        => AddOrUpdateAndProduce(PersistenceInfo.UnknownPartition, document, false);

    /// <summary>
    /// Stores a row as of now, and produces it. Unless <paramref name="force"/> is true, a row the cache holds an equal
    /// of is not produced.
    /// </summary>
    public void AddOrUpdateAndProduce($Row document, bool force)
        => AddOrUpdateAndProduce(PersistenceInfo.UnknownPartition, document, force);

    /// <summary>
    /// Stores a row as of now, and produces it to <paramref name="partition"/> when the cache did not hold an equal one.
    /// </summary>
    /// <exception cref="global::System.ArgumentOutOfRangeException">The topic has no such partition.</exception>
    /// <exception cref="global::System.InvalidOperationException">The key is stored on another partition.</exception>
    public void AddOrUpdateAndProduce(int partition, $Row document)
        => AddOrUpdateAndProduce(partition, document, false);

    /// <summary>
    /// Stores a row as of now, and produces it to <paramref name="partition"/>. Unless <paramref name="force"/> is true,
    /// a row the cache holds an equal of is not produced.
    /// </summary>
    /// <exception cref="global::System.ArgumentOutOfRangeException">The topic has no such partition.</exception>
    /// <exception cref="global::System.InvalidOperationException">The key is stored on another partition.</exception>
    public void AddOrUpdateAndProduce(int partition, $Row document, bool force)
    {
        var key = document.$key;
        partition = Route(key, partition, document);
        if (Cache.AddOrUpdate(key, Taken(document)) || force)
            Producer.Produce(Topic, partition, key, document);
    }

    /// <summary>
    /// Removes the row under <paramref name="key"/> and produces its deletion, which is produced even when the cache
    /// holds no such row. Returns whether it held one.
    /// </summary>
    public bool RemoveAndProduce($Key key) => RemoveAndProduce(PersistenceInfo.UnknownPartition, key);

    /// <summary>
    /// Removes the row under <paramref name="key"/> and produces its deletion to <paramref name="partition"/>, even when
    /// the cache holds no such row. Returns whether it held one.
    /// </summary>
    /// <exception cref="global::System.ArgumentOutOfRangeException">The topic has no such partition.</exception>
    /// <exception cref="global::System.InvalidOperationException">The key is stored on another partition.</exception>
    public bool RemoveAndProduce(int partition, $Key key)
    {
        partition = PartitionOf(key, partition);
        var removed = Cache.Remove(key, out _);
        Producer.Delete(Topic, partition, key);
        return removed;
    }

    /// <summary>
    /// Produces a row and leaves this cache as it is. The consumer drops what its own process produced, so the cache
    /// does not get the row from the topic either.
    /// </summary>
    public void Produce($Row document) => Produce(PersistenceInfo.UnknownPartition, document);

    /// <summary>Produces a row to <paramref name="partition"/>, which is not checked, and leaves this cache as it is.</summary>
    public void Produce(int partition, $Row document) => Producer.Produce(Topic, partition, document.$key, Taken(document));

    /// <summary>
    /// Produces the deletion of <paramref name="key"/> and leaves this cache as it is. The consumer drops what its own
    /// process produced, so the cache keeps the row.
    /// </summary>
    public void ProduceDelete($Key key) => ProduceDelete(PersistenceInfo.UnknownPartition, key);

    /// <summary>
    /// Produces the deletion of <paramref name="key"/> to <paramref name="partition"/>, which is not checked, and leaves
    /// this cache as it is.
    /// </summary>
    public void ProduceDelete(int partition, $Key key) => Producer.Delete(Topic, partition, key);

    /// <summary>
    /// Produces every row the cache holds, and returns how many. It is for repairing a topic: it locks the whole store
    /// while it copies the rows, and does not wait for their delivery.
    /// </summary>
    public int ForceProduceAll()
    {
        var producer = Producer;
        using var rows = Cache.Query().ExecutePooled();
        for (var i = 0; i < rows.Count; i++)
            producer.Produce(Topic, rows[i].__PragueMetadata__.Partition, rows[i].$key, rows[i]);
        return rows.Count;
    }

    private global::Prague.Kafka.IO.KafkaCacheProducer Producer
        => _producer ?? throw new global::System.InvalidOperationException("$Cache has no producer: it is not registered as a cache that Kafka feeds.");

    // The row remembers its partition, so that the next write of its key finds it.
    private int Route($Key key, int partition, $Row document)
    {
        partition = PartitionOf(key, partition);
        var origin = document.__PragueMetadata__;
        ((IPragueMetadataSettable)document).SetPragueMetadata(origin.Timestamp, origin.Offset, partition);
        return partition;
    }

    private int PartitionOf($Key key, int requested)
    {
        var stored = Cache.TryGet(key, out var resident) ? resident.__PragueMetadata__.Partition : PersistenceInfo.UnknownPartition;
        return global::Prague.Kafka.Generated.PartitionRouting.Resolve(requested, stored, _partitionCount, Topic);
    }

""";

	/// <summary>Producing with an on-write callback.</summary>
	public const string ProduceCallbacks = """

    /// <summary>
    /// Stores a row as of now, and produces it when the cache did not hold an equal one. <paramref name="onWrite"/> edits
    /// it first, as in AddOrUpdate, and the message carries the edit.
    /// </summary>
    /// <exception cref="global::System.InvalidOperationException"><paramref name="onWrite"/> changed the key.</exception>
    public void AddOrUpdateAndProduce($Update document, Action<$Update, $Row?> onWrite)
        => AddOrUpdateAndProduce(PersistenceInfo.UnknownPartition, document, onWrite);

    /// <summary>
    /// Stores a row as of now, and produces it to <paramref name="partition"/> when the cache did not hold an equal one.
    /// <paramref name="onWrite"/> edits it first, as in AddOrUpdate, and the message carries the edit.
    /// </summary>
    /// <exception cref="global::System.ArgumentOutOfRangeException">The topic has no such partition.</exception>
    /// <exception cref="global::System.InvalidOperationException">The key is stored on another partition, or <paramref name="onWrite"/> changed it.</exception>
    public void AddOrUpdateAndProduce(int partition, $Update document, Action<$Update, $Row?> onWrite)
    {
        var key = document.$key;
        partition = Route(key, partition, document);
        if (AddOrUpdate(document, onWrite))
            Producer.Produce(Topic, partition, key, ($Row)document);
    }

    /// <summary>
    /// Stores a row as of now, and produces it when the cache did not hold an equal one. <paramref name="onWrite"/> edits
    /// it first, given <paramref name="state"/> so that it need not capture anything.
    /// </summary>
    /// <exception cref="global::System.InvalidOperationException"><paramref name="onWrite"/> changed the key.</exception>
    public void AddOrUpdateAndProduce<TState>($Update document, TState state, Action<$Update, $Row?, TState> onWrite)
        => AddOrUpdateAndProduce(PersistenceInfo.UnknownPartition, document, state, onWrite);

    /// <summary>
    /// Stores a row as of now, and produces it to <paramref name="partition"/> when the cache did not hold an equal one.
    /// <paramref name="onWrite"/> edits it first, given <paramref name="state"/> so that it need not capture anything.
    /// </summary>
    /// <exception cref="global::System.ArgumentOutOfRangeException">The topic has no such partition.</exception>
    /// <exception cref="global::System.InvalidOperationException">The key is stored on another partition, or <paramref name="onWrite"/> changed it.</exception>
    public void AddOrUpdateAndProduce<TState>(int partition, $Update document, TState state, Action<$Update, $Row?, TState> onWrite)
    {
        var key = document.$key;
        partition = Route(key, partition, document);
        if (AddOrUpdate(document, state, onWrite))
            Producer.Produce(Topic, partition, key, ($Row)document);
    }

""";

	/// <summary>The part of the query-string parser that does not depend on the row.</summary>
	public const string ParserRun = """
        public IReadOnlyList<QueryableFieldInfo> QueryableFields => Fields;

        public QueryResults<$Row> StringQuery(string queryString) => Run(queryString, pooled: false);

        public QueryResults<$Row> StringQueryPooled(string queryString) => Run(queryString, pooled: true);

        private QueryResults<$Row> Run(string queryString, bool pooled)
        {
            var parser = new QueryStringParser(queryString);
            var builder = cache.Query();
            var from = 0;
            var size = 100;
            while (parser.TryGetNext(out var param))
            {
                if (Named(param, "size"))
                    size = int.TryParse(param.Value, out var s) ? s : size;
                else if (Named(param, "from"))
                    from = int.TryParse(param.Value, out var f) ? f : from;
                else if (Filter(param) is { } filter)
                    builder = builder.Where(filter);
            }
            var results = pooled ? builder.ExecutePooled() : builder.Execute();
            if (size > 0 && from + size < results.Count)
                return results.Slice(from, size);
            return from > 0 && from < results.Count ? results.Slice(from, results.Count - from) : results;
        }

        /// <summary>The filter a parameter asks for: null for a field the row has not, or a value that does not parse.</summary>
        private static Predicate<$Row>? Filter(in QueryParam param)
        {

""";

	/// <summary>The filter of a member that has an order.</summary>
	public const string ParserCompare = """

        private static Predicate<$Row>? Compare<T>(in QueryParam param, Func<$Row, T?> member)
            where T : struct, global::System.ISpanParsable<T>, global::System.IComparable<T>
        {
            if (!T.TryParse(param.Value, null, out var value))
                return null;
            if (param.IsRange)
            {
                if (!T.TryParse(param.RangeEnd, null, out var end))
                    return null;
                var (above, below) = (param.RangeStartInclusive ? 0 : 1, param.RangeEndInclusive ? 0 : -1);
                return row => member(row) is { } held && held.CompareTo(value) >= above && held.CompareTo(end) <= below;
            }
            return param.Op switch
            {
                QueryComparisonOp.Gt => row => member(row) is { } held && held.CompareTo(value) > 0,
                QueryComparisonOp.Gte => row => member(row) is { } held && held.CompareTo(value) >= 0,
                QueryComparisonOp.Lt => row => member(row) is { } held && held.CompareTo(value) < 0,
                QueryComparisonOp.Lte => row => member(row) is { } held && held.CompareTo(value) <= 0,
                _ => row => member(row) is { } held && held.CompareTo(value) == 0,
            };
        }

""";

	/// <summary>The filter of a string.</summary>
	public const string ParserText = """

        private static Predicate<$Row> Text(in QueryParam param, Func<$Row, string?> member)
        {
            if (!param.IsArray && !param.Value.Contains(','))
            {
                var value = param.Value.ToString();
                return row => member(row) == value;
            }
            var values = new HashSet<string>();
            foreach (var value in new ArrayValueEnumerator(param.Value))
                values.Add(value.ToString());
            return row => member(row) is { } held && values.Contains(held);
        }

""";

	/// <summary>The filter of an enum.</summary>
	public const string ParserArm = """

        private static Predicate<$Row>? Arm<T>(in QueryParam param, Func<$Row, T?> member)
            where T : struct, global::System.Enum
        {
            if (!global::System.Enum.TryParse<T>(param.Value, ignoreCase: true, out var value))
                return null;
            return row => member(row) is { } held && EqualityComparer<T>.Default.Equals(held, value);
        }

""";

	/// <summary>The receiver of the filters of <c>Query()</c>.</summary>
	public const string EagerHead = """
    extension<TDiscriminator, TExecutor, TResolverChain, TResult>(
        in CacheQueryBuilderCombined<TDiscriminator, TExecutor, $Key, $Row, TResolverChain, TResult> builder)
        where TDiscriminator : struct, global::Prague.Core.TypeSystem.IIndexNarrower, global::Prague.Core.TypeSystem.ICacheCarrier<$Cache>
        where TExecutor : struct, ICandidatesExecutor<$Key, $Row>, ICandidatesFilterer<$Key, $Row>
        where TResolverChain : struct, IResolvers
    {

""";

	/// <summary>The receiver of the filters of <c>Prepare()</c>.</summary>
	public const string PreparedHead = """
    extension<TDiscriminator, TArgs, TChain, TResolverChain, TResult>(
        in CacheQueryBuilderCombined<TDiscriminator, PreparedNarrowers<$Key, $Row, TArgs, TChain>, $Key, $Row, TResolverChain, TResult> builder)
        where TDiscriminator : struct, global::Prague.Core.TypeSystem.IIndexNarrower, global::Prague.Core.TypeSystem.ICacheCarrier<$Cache>
        where TChain : struct, INarrowerChain<$Key, $Row, TArgs>
        where TResolverChain : struct, IResolvers
        where TArgs : struct
    {

""";

	/// <summary>The cache a builder queries.</summary>
	public const string CacheOf = """

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static $Cache CacheOf<TDiscriminator, TExecutor, TResolverChain, TResult>(
        in CacheQueryBuilderCombined<TDiscriminator, TExecutor, $Key, $Row, TResolverChain, TResult> builder)
        where TDiscriminator : struct, global::Prague.Core.TypeSystem.ICacheCarrier<$Cache>
        where TExecutor : struct, ICandidatesExecutor<$Key, $Row>
        where TResolverChain : struct, IResolvers
        => CacheQueryBuilderCombined<TDiscriminator, TExecutor, $Key, $Row, TResolverChain, TResult>
            .GetDiscriminator(ref Unsafe.AsRef(in builder)).Cache;

""";
}
