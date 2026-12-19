namespace Prague.DerivedIndexes.Tests.Model;

using Prague.Core;

/// <summary>A dual-form anchor generated in the executable: its join to <see cref="Shift" /> does not bind while the generator runs.</summary>
[DataCache(DeriveIndexes = true)]
public partial class Crew {
	[DataCacheKey]
	[DataCacheForeignKey<Shift>(DataCacheJoinType.OneToMany, nameof(Shift.CrewId))]
	public long Id { get; set; }

	public string Name { get; set; } = "";
}

[DataCache(DeriveIndexes = true)]
public partial class Shift {
	[DataCacheKey]
	public long Id { get; set; }

	/// <summary>Joined from the anchor only: <c>crews.JoinWithShift()</c>.</summary>
	public long CrewId { get; set; }
}
