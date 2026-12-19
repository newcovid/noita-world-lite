using System;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Physics;

/// <summary>
/// Pure classification of a live Box2D rigid body for player interaction checks
/// (Telekinetic Kick, normal Kick, and Pickaxe/Drill mining).
/// </summary>
public readonly record struct RigidBodyDescriptor(
	bool IsDynamic,
	bool HasJoints,
	float Mass,
	bool IsAliveRoot,
	bool IsFallingGround,
	bool IsCorpse,
	bool IsActorOrMinion,
	bool IsItem,
	bool IsTablet,
	bool HeldByOther);

/// <summary>
/// Unified player-interaction eligibility rules across every rigid-body creation path
/// (collapsed terrain chunks, cut/split fragments, static-to-Box2D conversions, detached pixel sprites,
/// BodyKeep wrecks/restored pieces, spell-spawned physics objects, and world props).
/// </summary>
public static class RigidBodyInteractionRules
{
	/// <summary>
	/// Upper Box2D mass limit for Telekinetic Kick and Kick. Covers all LooseGround collapse_huge chunks
	/// (max ~22 mass), props, spell physics objects, and large detached terrain slabs up to ~100×100 px.
	/// </summary>
	public const float MaxManipulationMass = 100f;

	/// <summary>
	/// Whether a rigid body can be grabbed/held/thrown by Telekinetic Kick or kicked by normal Kick.
	/// Allows dynamic unjointed loose bodies from all creation paths (including <c>FallingGround</c> collapsed ground,
	/// cut fragments, converted ice/rock, detached pixel sprites, restored pieces, world props, and spell-spawned
	/// physics objects such as ROCK, TNTBOX, BOMB, PROPANE_TANK), while excluding static bodies, jointed bodies,
	/// living creatures/players/companions/minions, hosted/child bodies, and pickup items (except tablets when allowed).
	/// </summary>
	public static bool CanManipulate(in RigidBodyDescriptor body, bool allowTablets = false)
	{
		if (!body.IsDynamic || body.HasJoints || !body.IsAliveRoot || body.IsActorOrMinion || body.HeldByOther)
			return false;
		if (!float.IsFinite(body.Mass) || body.Mass <= 0f || body.Mass > MaxManipulationMass)
			return false;
		if (body.IsItem && !(allowTablets && body.IsTablet))
			return false;
		return true;
	}

	/// <summary>
	/// Whether a rigid body's pixels are eligible for pickaxe/drill mining (both dynamic and static bodies,
	/// including collapsed terrain, cut fragments, converted ice/rock/glass, detached pixel sprites, restored
	/// wrecks, spell-spawned rocks/TNT boxes, world props, and dead ragdoll corpses). Excludes pickup items
	/// (tablets, potions, gold nuggets, beamstone), living actors/companions/minions, and hosted/child bodies.
	/// </summary>
	public static bool CanPickaxeBody(in RigidBodyDescriptor body)
	{
		return body.IsAliveRoot && !body.IsActorOrMinion && !body.IsItem;
	}

	/// <summary>
	/// Whether a rigid body can be latched onto by a Terraria grappling hook (dynamic and static world props,
	/// collapsed terrain chunks, cut fragments, converted ice/rock/glass, spell-spawned physics objects, etc.).
	/// Excludes pickup items, corpses, living actors/companions/minions, and hosted/child bodies.
	/// </summary>
	public static bool CanGrappleBody(in RigidBodyDescriptor body)
	{
		return body.IsAliveRoot && !body.IsActorOrMinion && !body.IsItem && !body.IsCorpse;
	}

	/// <summary>
	/// Raises a material's base pickaxe requirement when a loose piece carries an explicit per-piece or per-pixel
	/// durability override (e.g. a fragment cut from steel or Holy Mountain brick).
	/// </summary>
	public static int EffectivePickPower(int basePickPower, int explicitDurability, int hardPickPower, int sacredPickPower)
	{
		if (basePickPower < 0)
			return -1;
		if (explicitDurability >= 14)
			return Math.Max(basePickPower, sacredPickPower);
		if (explicitDurability >= 11)
			return Math.Max(basePickPower, hardPickPower);
		return basePickPower;
	}

	/// <summary>
	/// Per-pixel pickaxe outcome for an eligible rigid-body pixel. Always returns <see cref="LooseDig.Gone"/>
	/// (never mints Terraria items) when the body is mineable, the pixel is not burning, its material is not
	/// indestructible, and the tool meets the required pickaxe power; otherwise <see cref="LooseDig.Stays"/>.
	/// </summary>
	public static int PickaxePixelOutcome(in RigidBodyDescriptor body, int requiredPickPower, bool burning, bool indestructible, int toolPickPower)
	{
		if (!CanPickaxeBody(body) || burning || indestructible || requiredPickPower < 0 || toolPickPower < requiredPickPower)
			return LooseDig.Stays;
		return LooseDig.Gone;
	}
}
