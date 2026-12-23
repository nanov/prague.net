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

	/// <summary>A two-parameter range lambda whose result goes through a local.</summary>
	public int Shifts { get; set; }

	/// <summary>A foreign key with an index of its own: joins and filters go through it, and nothing is derived.</summary>
	[DataCacheIndex(DataCacheIndexType.Many, Symmetric = true)]
	[DataCacheForeignKey<Show>(DataCacheJoinType.ManyToOne)]
	public long ShowId { get; set; }
}

/// <summary>Its key is a dual-form one-to-one selector foreign key, declared by <see cref="Badge" />: no index of its own, so no factory.</summary>
[DataCache(DeriveIndexes = true)]
public partial class Locker {
	[DataCacheKey]
	public long Id { get; set; }
}

[DataCache(DeriveIndexes = true)]
public partial class Badge {
	[DataCacheKey]
	[DataCacheForeignKey<Locker, SameId>(DataCacheJoinType.OneToOne, nameof(Locker.Id))]
	public long Id { get; set; }
}

public readonly struct SameId : IForeignKeySelector<long, long> {
	public static long Select(long key) => key;
}
