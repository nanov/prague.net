namespace Prague.Core;

public interface IDataCacheItem<TKey, TValue> : IPragueMetadataSettable where TKey : IEquatable<TKey>
	where TValue : IDataCacheItem<TKey, TValue> {
}
