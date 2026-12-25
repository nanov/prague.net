namespace Prague.Core;

/// <summary>
///   Generates a cache from this class, <c>OrderCache</c> from <c>Order</c>. Its rows cannot be changed at any depth: every
///   member is <c>init</c>, lists are <see cref="T:Prague.Core.PragueList`1" />. A service that writes the table edits an <c>OrderUpdate</c>, from
///   <c>order.ToUpdate()</c>. The cache builds the indexes the project's queries use.
/// </summary>
/// <remarks>The class must be <c>partial</c>. Its members are marked with the <c>[PragueCache…]</c> attributes, not the <c>[DataCache…]</c> ones.</remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class PragueCacheSourceAttribute : Attribute {
	/// <summary>The cache class's name; <c>{Class}Cache</c> when it is not given.</summary>
	public string? CacheName { get; init; }

	/// <summary>The topic the rows are read from unless a registration names another; <c>Cache.{Class}</c> when it is not given.</summary>
	public string? Topic { get; init; }

	/// <summary>False when the service only reads the table: the cache then has no public writes, and the rows no update types.</summary>
	public bool Producible { get; init; } = true;
}
