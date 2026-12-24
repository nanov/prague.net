namespace Prague.Core;

/// <summary>The row's key. A computed property can combine several members: <c>(long, int) Key =&gt; (ShowId, Seat)</c>.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class PragueCacheKeyAttribute : Attribute;

/// <summary>
///   At most one row holds each value of this member. A foreign key marked with it joins one row to one row. If two rows do
///   hold the same value, the last one written wins and the index counts it (<c>LiveOverwrites</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class PragueCacheUniqueAttribute : Attribute;

/// <summary>
///   Builds this member's index always, not only when a query of the project uses it. It is for queries the build cannot see,
///   and for types no index is derived for.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class PragueCacheIndexAttribute : Attribute {
	/// <summary>Whether the index keeps the values in order, for <c>WithX(b =&gt; b.Gte(from).Lt(to))</c>, instead of finding equal ones.</summary>
	public bool Range { get; init; }
}

/// <summary>
///   This member holds the key of a <typeparamref name="TRow" />, or a <see cref="T:Prague.Core.PragueList`1" /> of them. Both caches get the join:
///   <c>orders.Query().JoinWithCustomer()</c> and <c>customers.Query().JoinWithOrder()</c>.
/// </summary>
/// <remarks>Whether a side gets one row or a list follows from <see cref="PragueCacheUniqueAttribute" />; there is nothing to declare here.</remarks>
/// <typeparam name="TRow">The row the key belongs to, a <see cref="PragueCacheSourceAttribute" /> class.</typeparam>
[AttributeUsage(AttributeTargets.Property)]
public sealed class PragueCacheForeignKeyAttribute<TRow> : Attribute where TRow : class;

/// <summary>Leaves this member out when two rows are compared: a row that differs in nothing else is not written.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class PragueCacheIgnoreEqualityAttribute : Attribute;

/// <summary>This member is read from a message header, and written to it when the row is produced.</summary>
/// <param name="name">The header; the member's name when it is not given.</param>
[AttributeUsage(AttributeTargets.Property)]
public sealed class PragueCacheHeaderAttribute(string? name = null) : Attribute {
	/// <summary>The header, or null for one named like the member.</summary>
	public string? Name { get; } = name;
}

/// <summary>This member is the message's timestamp: a <c>DateTime</c> in UTC, a <c>DateTimeOffset</c>, or a <c>long</c> of Unix milliseconds.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class PragueCacheFromTimestampAttribute : Attribute;
