namespace Prague.DerivedIndexes.Tests.Model;

using Caches;
using Prague.Core;

/// <summary>Members whose one use in this project has a lambda a naive reading would classify wrongly.</summary>
[DataCache(DeriveIndexes = true)]
public partial class Roster {
	[DataCacheKey]
	public long Id { get; set; }

	/// <summary>Equality from the arguments through a method call: <c>a => a.StationId()</c> is not a range builder.</summary>
	public int Station { get; set; }

	/// <summary>A range builder with a block body.</summary>
	public int Hours { get; set; }

	/// <summary>A range builder choosing its bounds.</summary>
	public int Pay { get; set; }

	/// <summary>A foreign key with an index of its own: joins and filters go through it, and nothing is derived.</summary>
	[DataCacheIndex(DataCacheIndexType.Many, Symmetric = true)]
	[DataCacheForeignKey<Show>(DataCacheJoinType.ManyToOne)]
	public long ShowId { get; set; }
}
