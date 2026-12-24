namespace Prague.Core;

/// <summary>
///   Written by praguec on every cache class it generates. Nothing is generated from it: <c>Prague.Codegen</c> reads it to
///   know which caches follow praguec's contract, and gives them the indexes the project's queries use.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class PragueCacheAttribute : Attribute {
	/// <summary>False when the service only reads the table: the cache then has no public writes and no update types.</summary>
	public bool Producible { get; init; } = true;
}
