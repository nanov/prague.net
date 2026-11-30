// ReSharper disable once CheckNamespace
namespace Prague.Core;

/// <summary>
///   Makes a cache read-only for application code. Put it on a <c>[DataCache]</c> type, or on a
///   <c>[DataCache&lt;T&gt;]</c> cache class. The generated cache then has no public <c>AddOrUpdate</c> or
///   <c>Remove</c> methods. With Prague.Kafka referenced, it also has no <c>AddOrUpdateAndProduce</c>,
///   <c>RemoveAndProduce</c> or <c>ForceProduceAll</c> extensions and no <c>CacheMarshall.Produce</c> or
///   <c>CacheMarshall.Delete</c>.
/// </summary>
/// <remarks>
///   Only the Kafka consumer fills a read-only cache. It writes through the <c>IDataCache&lt;TKey, TValue&gt;</c>
///   members, which the cache implements explicitly. Queries, indexes, joins and registration work as usual.
///   This is a compile-time guard on the generated surface, not a runtime lock: code that casts the cache to
///   <c>IDataCache&lt;TKey, TValue&gt;</c> or writes to its <c>Cache</c> store can still mutate it.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class PragueReadOnlyAttribute : Attribute;
