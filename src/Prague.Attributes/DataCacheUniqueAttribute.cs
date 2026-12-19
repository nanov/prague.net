// ReSharper disable once CheckNamespace
namespace Prague.Core;

/// <summary>
///   No two rows hold the same value of this property. A fact about the data, not an index: on a cache with
///   <see cref="DataCacheAttribute.DeriveIndexes" />, an equality query on the property gets a unique index instead of
///   a many index.
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class DataCacheUniqueAttribute : Attribute;
