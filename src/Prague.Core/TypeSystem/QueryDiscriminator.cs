namespace Prague.Core.TypeSystem;

// Discriminator flags — empty markers, no methods
public interface IBaseFilterable : IIndexNarrower { }
public interface IBaseJoinable { }
public interface IInnerJoinable { }
public interface ISortable { }
public interface IExecutableQuery { }

// A live (eager) query: its join callbacks get the eager builder. Prepared builders do not carry it, so the
// generated filtered JoinWith{T} overloads that take an eager callback do not bind on them; their prepared
// twins (a callback over the right cache's prepared builder) do.
public interface ILiveQuery { }

// Cache carrier — discriminators that carry a cache reference implement this
public interface ICacheCarrier<out TCache> {
	TCache Cache { get; }
}

// Discriminator types — combine the flags they support

public struct NonExecutableQuery : IBaseFilterable, IBaseJoinable, IInnerJoinable, ISortable, ILiveQuery { }

public struct NonExecutableQuery<TCache> : IBaseFilterable, IBaseJoinable, IInnerJoinable, ISortable, ILiveQuery, ICacheCarrier<TCache> {
	public TCache Cache { get; }
	public NonExecutableQuery(TCache cache) => Cache = cache;
}

public struct ExecutableQuery : IBaseFilterable, IBaseJoinable, IInnerJoinable, ISortable, ILiveQuery, IExecutableQuery { }

public struct ExecutableQuery<TCache> : IBaseFilterable, IBaseJoinable, IInnerJoinable, ISortable, ILiveQuery, IExecutableQuery, ICacheCarrier<TCache> {
	public TCache Cache { get; }
	public ExecutableQuery(TCache cache) => Cache = cache;
}

public struct SortedQuery<T> : IBaseJoinable {
	public T Inner;
	public SortedQuery(T inner) => Inner = inner;
}

