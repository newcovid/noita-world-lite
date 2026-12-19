namespace NoitaWorld.Core.Entities;

/// <summary>
/// Server rule deciding whether slain Noita enemies may leave physical corpses, corpse bleeding,
/// fatal blood cells, spilled death inventories, and death-effect matter cells in the world.
/// </summary>
public static class EnemyDeathMatterRules
{
	/// <summary>Tag placed on non-item, non-creature entities spawned inside a Noita enemy's death callback.</summary>
	public const string DeathEffectTag = "lite_enemy_death_effect";

	/// <summary>
	/// Whether a slain entity may create physical corpse ragdolls or artwork bodies.
	/// Explicit player material-conversion spells (effect 5, e.g. Touch of Gold) remain allowed.
	/// </summary>
	public static bool AllowsCorpseDrop(bool enemyDeathMatterEnabled, bool isNoitaEnemy, bool isPlayerMaterialConversion) =>
		enemyDeathMatterEnabled || !isNoitaEnemy || isPlayerMaterialConversion;

	/// <summary>Whether a hit's real blood cells may be emitted into the matter grid (cosmetic blood sprites remain active).</summary>
	public static bool AllowsFatalBloodCells(bool enemyDeathMatterEnabled, bool isNoitaEnemy, bool isFatal) =>
		enemyDeathMatterEnabled || !isNoitaEnemy || !isFatal;

	/// <summary>Whether a dying entity's MaterialInventoryComponent may spill real matter cells via on_death_spill.</summary>
	public static bool AllowsDeathInventorySpill(bool enemyDeathMatterEnabled, bool isNoitaEnemy) =>
		enemyDeathMatterEnabled || !isNoitaEnemy;

	/// <summary>Whether explosions or particle emitters spawned by an enemy's death callback may create real matter cells.</summary>
	public static bool AllowsDeathEffectMatter(bool enemyDeathMatterEnabled, bool isEnemyDeathEffect) =>
		enemyDeathMatterEnabled || !isEnemyDeathEffect;

	/// <summary>Whether a Necromancy-raised corpse leaves persistent physical corpse parts after its second death.</summary>
	public static bool AllowsNecromancyLeftoverBody(bool enemyDeathMatterEnabled) =>
		enemyDeathMatterEnabled;

	/// <summary>Whether a newly spawned entity during a Noita enemy's death callback should be tagged as a death effect.</summary>
	public static bool ShouldTagDeathEffect(bool inEnemyDeathCallback, bool isItemOrChest) =>
		inEnemyDeathCallback && !isItemOrChest;
}
