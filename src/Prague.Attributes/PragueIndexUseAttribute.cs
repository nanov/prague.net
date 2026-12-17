// ReSharper disable once CheckNamespace
namespace Prague.Core;

using System.ComponentModel;

/// <summary>How a prepared query narrows a property: by value (equality or membership) or by a range.</summary>
public enum DerivedIndexUse {
	Equality = 0,
	Range = 1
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
