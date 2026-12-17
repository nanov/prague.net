// ReSharper disable once CheckNamespace
namespace Prague.Core;

using System.ComponentModel;

/// <summary>How a prepared query narrows a property.</summary>
public enum DerivedIndexUse {
	/// <summary>By value or membership: <c>WithX(v)</c>, <c>WithX([a, b])</c>.</summary>
	Equality = 0,

	/// <summary>By a range: <c>WithX(rb =&gt; rb.Gte(v))</c>.</summary>
	Range = 1,

	/// <summary>A nullable member has a value: <c>WithX()</c>.</summary>
	HasValue = 2,

	/// <summary>A nullable member is null: <c>WithoutX()</c>.</summary>
	NoValue = 3,

	/// <summary>A foreign key is joined on (<c>JoinWith{T}()</c>, either direction) or filtered by (<c>WithX(v)</c>).</summary>
	ForeignKey = 4
}

/// <summary>
///   Written by the generator, never by hand: one prepared query in this assembly narrows <see cref="Member" /> of
///   <see cref="Cache" /> as <see cref="Use" /> says. The executable that hosts the cache reads these from every
///   assembly it references and generates the indexes they need.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class PragueIndexUseAttribute(Type cache, string member, DerivedIndexUse use) : Attribute {
	public Type Cache { get; } = cache;

	public string Member { get; } = member;

	public DerivedIndexUse Use { get; } = use;
}
