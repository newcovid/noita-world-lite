namespace NoitaWorld.Core.Physics;

/// <summary>The native pass chooses the next worker after reading a completed path request.</summary>
internal readonly record struct AnimalPathResult(bool DelayNextSearch, bool UseNearTarget)
{
	public static AnimalPathResult Read(bool foundNodes, bool clearedBlocks, bool hasGroundTarget,
		bool sameSelection, bool usedNearTarget) => new(
		foundNodes || hasGroundTarget && !clearedBlocks,
		!foundNodes && hasGroundTarget && sameSelection && !usedNearTarget);
}
