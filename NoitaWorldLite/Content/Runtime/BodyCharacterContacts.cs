using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Box2D.NetStandard.Dynamics.Bodies;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

/// <summary>DamageModel's rigid pixel contacts, over the same published grid as material contacts.</summary>
internal static class BodyCharacterContacts
{
	private static readonly List<Body> CreditedBodies = new();

	internal static Vector2 Centre(NoitaEntity entity)
	{
		Vector2 centre = new(entity.X, entity.Y);
		if (entity.First("HitboxComponent") is { } hitbox) {
			centre.X += (hitbox.F("aabb_min_x") + hitbox.F("aabb_max_x")) * .5f + hitbox.F("offset_x") * entity.ScaleX;
			centre.Y += (hitbox.F("aabb_min_y") + hitbox.F("aabb_max_y")) * .5f + hitbox.F("offset_y") * entity.ScaleY;
		}
		return centre;
	}

	/// <summary>Fast allocation-free Boss check matching <see cref="TryGetBossGroup"/>.</summary>
	internal static bool IsBossNpc(NPC npc)
	{
		if (npc == null || !npc.active) return false;
		if (MultiPartBossFamily(npc.type) > 0 || npc.boss || NPCID.Sets.ShouldBeCountedAsBoss[npc.type]) return true;
		return npc.realLife >= 0 && npc.realLife < Main.maxNPCs && Main.npc[npc.realLife] is { active: true } root &&
			(MultiPartBossFamily(root.type) > 0 || root.boss || NPCID.Sets.ShouldBeCountedAsBoss[root.type]);
	}

	/// <summary>
	/// Resolves logical Boss grouping (shared invincibility frames and adaptive dynamic DR across multi-part and worm Bosses)
	/// and effective Boss MaxHP in Noita HP units. Returns false for regular non-Boss entities.
	/// </summary>
	internal static bool TryGetBossGroup(NoitaEntity target, out int groupKey, out double bossMaxHp)
	{
		groupKey = 0;
		bossMaxHp = 0;
		if (target is not NpcProxy npcProxy) return false;
		NPC npc = npcProxy.Npc;
		if (!npc.active) return false;

		int family = MultiPartBossFamily(npc.type);
		if (family > 0) {
			groupKey = -family;
			bossMaxHp = FamilyBossMaxHp(npc, family);
			return bossMaxHp > 0;
		}

		if (npc.realLife >= 0 && npc.realLife < Main.maxNPCs && Main.npc[npc.realLife] is { active: true } root) {
			int rootFamily = MultiPartBossFamily(root.type);
			if (rootFamily > 0) {
				groupKey = -rootFamily;
				bossMaxHp = FamilyBossMaxHp(root, rootFamily);
				return bossMaxHp > 0;
			}
			if (root.boss || NPCID.Sets.ShouldBeCountedAsBoss[root.type]) {
				NoitaEntity rootEntity = (target.World as TWorld)?.NpcEntityIfAny(root);
				groupKey = rootEntity?.Id ?? target.Id;
				bossMaxHp = rootEntity != null ? NativeDamage.MaxHp(rootEntity) : root.lifeMax / (double)Balance.NoitaDamageUnit;
				return bossMaxHp > 0;
			}
		}

		if (npc.boss || NPCID.Sets.ShouldBeCountedAsBoss[npc.type]) {
			groupKey = target.Id;
			bossMaxHp = NativeDamage.MaxHp(target);
			return bossMaxHp > 0;
		}
		return false;
	}

	private static int MultiPartBossFamily(int type) => type switch {
		NPCID.EaterofWorldsHead or NPCID.EaterofWorldsBody or NPCID.EaterofWorldsTail => NPCID.EaterofWorldsHead,
		NPCID.BrainofCthulhu or NPCID.Creeper => NPCID.BrainofCthulhu,
		NPCID.SkeletronHead or NPCID.SkeletronHand => NPCID.SkeletronHead,
		NPCID.WallofFlesh or NPCID.WallofFleshEye => NPCID.WallofFlesh,
		NPCID.TheDestroyer or NPCID.TheDestroyerBody or NPCID.TheDestroyerTail => NPCID.TheDestroyer,
		NPCID.SkeletronPrime or NPCID.PrimeCannon or NPCID.PrimeSaw or NPCID.PrimeVice or NPCID.PrimeLaser => NPCID.SkeletronPrime,
		NPCID.Plantera or NPCID.PlanterasHook or NPCID.PlanterasTentacle => NPCID.Plantera,
		NPCID.Golem or NPCID.GolemHead or NPCID.GolemHeadFree or NPCID.GolemFistLeft or NPCID.GolemFistRight => NPCID.Golem,
		NPCID.MoonLordCore or NPCID.MoonLordHead or NPCID.MoonLordHand or NPCID.MoonLordFreeEye => NPCID.MoonLordCore,
		NPCID.MartianSaucer or NPCID.MartianSaucerCore or NPCID.MartianSaucerTurret or NPCID.MartianSaucerCannon => NPCID.MartianSaucerCore,
		NPCID.PirateShip or NPCID.PirateShipCannon => NPCID.PirateShip,
		_ => 0,
	};

	private static double FamilyBossMaxHp(NPC npc, int family)
	{
		if (family == NPCID.EaterofWorldsHead) {
			long total = 0;
			foreach (NPC other in Main.ActiveNPCs)
				if (other.type is NPCID.EaterofWorldsHead or NPCID.EaterofWorldsBody or NPCID.EaterofWorldsTail)
					total += Math.Max(0, other.lifeMax);
			return Math.Max(npc.lifeMax, total) / (double)Balance.NoitaDamageUnit;
		}
		if (npc.realLife >= 0 && npc.realLife < Main.maxNPCs && Main.npc[npc.realLife] is { active: true } root)
			return root.lifeMax / (double)Balance.NoitaDamageUnit;
		if (npc.type is NPCID.Creeper or NPCID.PlanterasHook or NPCID.PlanterasTentacle) {
			int leaderLife = npc.lifeMax;
			foreach (NPC other in Main.ActiveNPCs)
				if (other.type == family && other.lifeMax > leaderLife) leaderLife = other.lifeMax;
			return leaderLife / (double)Balance.NoitaDamageUnit;
		}
		return npc.lifeMax / (double)Balance.NoitaDamageUnit;
	}

	internal static void Scan(NoitaComponent damage, bool hostKickScan = false, bool hostBoss = false)
	{
		if (!hostKickScan && !DamageModelCellScan.Due(damage)) return;
		NoitaEntity target = damage.Entity;
		Vector2 centre = Centre(target);
		for (int y = (int)(target.Y - 12); y <= (int)(target.Y + 4); y++)
			for (int x = (int)(target.X - 2); x <= (int)(target.X + 2); x++) {
				if (!BodyCells.TryCell(x, y, out Body body, out ushort material) || BodyPlatform.Type(MatterSystem.Rules.Defs[material]) != 1 || body.UserData is not NoitaEntity owner ||
					!BodyCells.DamagePixel(body, x, y, out Vector2 velocity, out int width, out int height)) continue;
				AccumulateBodyPixel(damage, target, centre, body, owner, x, y, velocity, width, height, hostKickScan);
			}
		if (hostKickScan && hostBoss && target is NpcProxy bossProxy && CreditedBodies.Count > 0)
			ScanHostBossHitbox(damage, bossProxy, centre);
	}

	private static void ScanHostBossHitbox(NoitaComponent damage, NpcProxy bossProxy, Vector2 centre)
	{
		var box = bossProxy.Npc.Hitbox;
		int minX = (int)MathF.Floor(box.Left / NoitaScale.Px);
		int minY = (int)MathF.Floor(box.Top / NoitaScale.Px);
		int maxX = (int)MathF.Ceiling(box.Right / NoitaScale.Px);
		int maxY = (int)MathF.Ceiling(box.Bottom / NoitaScale.Px);
		foreach (Body body in CreditedBodies) {
			if (body.UserData is not NoitaEntity owner) continue;
			BodyCells.VisitBossHitboxPixels(body, minX, minY, maxX, maxY,
				(px, py, velocity, width, height) => AccumulateBodyPixel(damage, bossProxy, centre, body, owner, px, py, velocity, width, height, hostKickScan: true));
		}
	}

	private static void AccumulateBodyPixel(NoitaComponent damage, NoitaEntity target, Vector2 centre, Body body, NoitaEntity owner,
		int x, int y, Vector2 velocity, int width, int height, bool hostKickScan)
	{
		FallingGround loose = owner.First<FallingGround>();
		var credit = Perks.LitePerkMovement.BodyCredit(body);
		// Vanilla NPC proxies have no native DamageModel physics flag. A credited player impulse opts them into the same hit test.
		bool hostKick = hostKickScan && credit.Caster != 0 && unchecked((int)target.World.Frame - 180) < credit.Frame;
		var candidate = new BodyCharacterDamage.Body(body.Type() == BodyType.Static, body.IsAwake(), BodyCells.NoitaMass(owner, body),
			width, height, loose?.DamagesPlayer == true || hostKick, loose == null ? owner.Id : 0,
			LastTelekinesisFrame: credit.Frame, TelekinesisCaster: credit.Caster, DirectThrow: credit.DirectThrow);
		BodyCharacterDamage.Accumulate(damage, candidate, centre, new Vector2(x, y), velocity, target.HasTag("player_unit"));
	}

	internal static void Deliver(NoitaComponent damage)
	{
		NoitaEntity target = damage.Entity;
		bool isBoss = false;
		if (target.World is TWorld bossWorld && TryGetBossGroup(target, out int groupKey, out _)) {
			if (bossWorld.BossPhysics.IsInvincible(groupKey, unchecked((int)bossWorld.Frame))) {
				BodyCharacterDamage.ClearPending(damage);
				return;
			}
			isBoss = true;
		}
		if (BodyCharacterDamage.Take(damage, isBoss ? double.PositiveInfinity : NativeDamage.Hp(target)) is not { } hit) return;
		var blow = new Damage.Blow(new Microsoft.Xna.Framework.Vector2(hit.Velocity.X, hit.Velocity.Y) * 2, 1, 1,
			new Microsoft.Xna.Framework.Vector2(target.X, target.Y), DirectTelekineticThrow: hit.DirectThrow) { RigidBodyImpact = true };
		// The native pass keeps the physical body for the scan but reports the credited telekinesis caster at payment.
		NativeDamage.ApplyAttributed(target, hit.Damage, "physics_hit", target.World.Get(hit.TelekinesisCaster), cause: "$damage_physicshit", blow: blow,
			dpsSource: target.World.Get(hit.Source));
	}

	private static readonly List<NoitaEntity> _contactScratch = new();

	internal static void Update(TWorld world)
	{
		if (!Authority.Write()) return;
		// A kicked body can cross a stationary host NPC between native material samples.
		// Only run the additional host scans while a credited movable body can still hit.
		int frame = unchecked((int)world.Frame);
		CreditedBodies.Clear();
		if (PhysicsSystem.World != null) {
			foreach (Body body in PhysicsSystem.World.Dynamic) {
				var credit = Perks.LitePerkMovement.BodyCredit(body);
				if (credit.Caster != 0 && unchecked(frame - 180) < credit.Frame && unchecked(frame - 1) > credit.Frame && body.IsAwake())
					CreditedBodies.Add(body);
			}
		}
		bool creditedBody = CreditedBodies.Count > 0;
		bool hasBodyCells = BodyCells.HasCells;
		if (!creditedBody && !hasBodyCells && !world.HasPendingBodyContactDamage)
			return;
		var tracked = world.BodyContactEntities;
		if (tracked.Count == 0) {
			world.HasPendingBodyContactDamage = false;
			CreditedBodies.Clear();
			return;
		}
		_contactScratch.Clear();
		for (int i = 0; i < tracked.Count; i++)
			_contactScratch.Add(tracked[i]);
		bool stillPending = false;
		for (int i = 0; i < _contactScratch.Count; i++) {
			NoitaEntity entity = _contactScratch[i];
			if (!entity.Alive || entity.Dying || entity.Wreck || Electric.DamageModelOf(entity) is not { Enabled: true } damage) continue;
			if (creditedBody || hasBodyCells) {
				bool hostKickScan = creditedBody && entity.GetType() == typeof(NpcProxy) &&
					entity is NpcProxy { Npc: { friendly: false, townNPC: false, CountsAsACritter: false } };
				bool hostBoss = hostKickScan && TryGetBossGroup(entity, out _, out _);
				Scan(damage, hostKickScan, hostBoss);
			}
			Deliver(damage);
			if (damage.F("mPhysicsDamageThisFrame") > 0f)
				stillPending = true;
		}
		_contactScratch.Clear();
		world.HasPendingBodyContactDamage = stillPending;
		CreditedBodies.Clear();
	}
}
