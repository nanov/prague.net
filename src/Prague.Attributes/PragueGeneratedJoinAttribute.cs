namespace Prague.Core;

using System.ComponentModel;

/// <summary>
///   Written by praguec on every named join method (<c>JoinWithShow</c>, <c>CountJoinWithTicket</c>): the foreign key the
///   join goes through, and which way. <c>Prague.Codegen</c> reads it from a query's join calls. Not meant to be written by
///   hand.
/// </summary>
/// <param name="cache">The cache whose rows hold the key, on either side of the join.</param>
/// <param name="member">The property of those rows that holds the key.</param>
/// <param name="relation">The relation, read from the rows that hold the key, whichever way the join goes.</param>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class PragueGeneratedJoinAttribute(Type cache, string member, PragueRelation relation) : Attribute {
	/// <summary>The cache whose rows hold the key.</summary>
	public Type Cache { get; } = cache;

	/// <summary>The property of those rows that holds the key.</summary>
	public string Member { get; } = member;

	/// <summary>The relation, read from the rows that hold the key.</summary>
	public PragueRelation Relation { get; } = relation;

	/// <summary>
	///   False when the query starts at the rows that hold the key (<c>orders.JoinWithCustomer()</c>), true when it starts at
	///   the target (<c>customers.JoinWithOrder()</c>). A cache linked to itself needs it: both joins name one cache and member.
	/// </summary>
	public bool Reverse { get; init; }
}
