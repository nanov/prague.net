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
	ForeignKey = 4,

	/// <summary>
	///   A range whose bounds are constants, <c>WithX(rb =&gt; rb.Gt(0))</c>: the index holds only the rows inside it,
	///   as <c>[DataCacheValueIndex]</c> does. A range with any other bounds needs <see cref="Range" />.
	/// </summary>
	Window = 5,

	/// <summary>
	///   Every row whose member is not a constant, <c>WithoutX("info")</c>: a key set, as <c>[DataCacheNoValueIndex]</c>
	///   builds. Null rows are in it.
	/// </summary>
	NotEqual = 6
}

/// <summary>
///   Written by the generator, never by hand: one prepared query in this assembly narrows <see cref="Member" /> of
///   <see cref="Cache" /> as <see cref="Use" /> says. The executable that hosts the cache reads these from every
///   assembly it references and generates the indexes they need.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class PragueIndexUseAttribute(Type cache, string member, DerivedIndexUse use) : Attribute {
	/// <summary>
	///   A <see cref="DerivedIndexUse.Window" />: each bound's kind (0 open, 1 exclusive, 2 inclusive, as
	///   <c>RangeValueType</c>) and constant.
	/// </summary>
	public PragueIndexUseAttribute(Type cache, string member, DerivedIndexUse use, int lowerType, object? lower, int upperType,
		object? upper) : this(cache, member, use) {
		LowerType = lowerType;
		Lower = lower;
		UpperType = upperType;
		Upper = upper;
	}

	/// <summary>A <see cref="DerivedIndexUse.NotEqual" />: the constant the rows differ from.</summary>
	public PragueIndexUseAttribute(Type cache, string member, DerivedIndexUse use, object? value) : this(cache, member, use) {
		Value = value;
	}

	public Type Cache { get; } = cache;

	public string Member { get; } = member;

	public DerivedIndexUse Use { get; } = use;

	public int LowerType { get; }

	public object? Lower { get; }

	public int UpperType { get; }

	public object? Upper { get; }

	public object? Value { get; }
}
