namespace Prague.Core;

/// <summary>
///   This member's place in the message, counted from 1 as in a <c>.prague</c> schema. Never change or reuse a number: a
///   topic holds the old records. A new member takes the next one. A <see cref="PragueCacheHeaderAttribute" /> member without
///   a number travels in the header only, with one in both, and then the header wins.
/// </summary>
/// <param name="number">From 1.</param>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class PragueFieldAttribute(int number) : Attribute {
	/// <summary>The place in the message, from 1.</summary>
	public int Number { get; } = number;
}

/// <summary>This member holds a value that never reaches the topic. A computed property needs no attribute.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class PragueIgnoreAttribute : Attribute;

/// <summary>
///   A class that a member of this base class can hold, and the number a message names it by. Each class that is not abstract
///   needs one, the base class itself too. Never change or reuse a number.
/// </summary>
/// <param name="number">From 0.</param>
/// <typeparam name="TRow">The derived class.</typeparam>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class PragueUnionAttribute<TRow>(int number) : Attribute where TRow : class {
	/// <summary>The number that names the class in a message.</summary>
	public int Number { get; } = number;
}
