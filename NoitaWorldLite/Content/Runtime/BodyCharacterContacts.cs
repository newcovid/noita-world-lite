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
	private readonly struct CreditedBody(
		Body body,
		NoitaEntity owner,
		FallingGround loose,
		int creditFrame,
		int creditCaster,
		bool directThrow,
		bool kickCredited,
		int spellCaster,
		bool spellCredited,
		int groundCaster,
		bool groundCredited,
		bool hostFallingGround)
	{
		public readonly Body Body = body;
		public readonly NoitaEntity Owner = owner;
		public readonly FallingGround Loose = loose;
		public readonly int CreditFrame = creditFrame;
		public readonly int CreditCaster = creditCaster;
		public readonly bool DirectThrow = directThrow;
		public readonly bool KickCredited = kickCredited;
		public readonly int SpellCaster = spellCaster;
		public readonly bool SpellCredited = spellCredited;
		public readonly int GroundCaster = groundCaster;
		public readonly bool GroundCredited = groundCredited;
		public readonly bool HostFallingGround = hostFallingGround;
	}

	private readonly struct ResolvedBodyContact(
		bool isStatic,
		bool isAwake,
		float mass,
		bool damagesPlayer,
		int source,
		int creditFrame,
		int creditCaster,
		bool directThrow,
		int spellCaster)
	{
		public readonly bool IsStatic = isStatic;
		public readonly bool IsAwake = isAwake;
		public readonly float Mass = mass;
		public readonly bool DamagesPlayer = damagesPlayer;
		public readonly int Source = source;
		public readonly int CreditFrame = creditFrame;
		public readonly int CreditCaster = creditCaster;
		public readonly bool DirectThrow = directThrow;
		public readonly int SpellCaster = spellCaster;
	}

	private readonly struct HostHitboxScanState(
		NoitaComponent damage,
		Vector2 centre,
		bool isPlayer,
		ResolvedBodyContact contact)
	{
		public readonly NoitaComponent Damage = damage;
		public readonly Vector2 Centre = centre;
		public readonly bool IsPlayer = isPlayer;
		public readonly ResolvedBodyContact Contact = contact;
	}

	private static readonly List<CreditedBody> CreditedBodies = new();
	private static readonly BodyCells.BossHitboxPixelVisitor<HostHitboxScanState> VisitHostHitboxPixelDelegate = VisitHostHitboxPixel;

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

	/// <summary>
	/// Identifies player-cast spell physics bodies (such as Summon Rock, Propane Tank, TNT Box, or Minecart)
	/// so they can deal velocity-based rigid-body impact damage to hostile Terraria NPCs and credit the caster,
	/// while leaving unowned world rocks, falling terrain chunks, and corpses governed by their own rules.
	/// </summary>
	internal static bool TryGetSpellPhysicsCaster(NoitaEntity owner, out int casterId)
	{
		casterId = 0;
		if (owner == null || owner.First<FallingGround>() != null ||
			owner.HasTag("corpse") || owner.HasTag("necromancy_corpse"))
			return false;
		Player player = Damage.OwnerOf(owner);
		if (player == null && owner.DpsOwnerSlot >= 0 && (uint)owner.DpsOwnerSlot < Main.maxPlayers &&
			Main.player[owner.DpsOwnerSlot] is { active: true } stamped)
			player = stamped;
		if (player is not { active: true } || owner.World is not TWorld world)
			return false;
		casterId = world.PlayerEntity(player)?.Id ?? 0;
		return casterId != 0;
	}

	/// <summary>True for non-corpse falling terrain chunks that carry LooseGround's player-crush mark.</summary>
	internal static bool IsHostFallingGround(NoitaEntity owner) =>
		owner?.First<FallingGround>() is { DamagesPlayer: true, IsCorpse: false } loose &&
		!EdibleRagdolls.IsCorpse(loose) && !owner.HasTag("corpse") && !owner.HasTag("necromancy_corpse");

	/// <summary>
	/// Identifies player-attributed falling terrain chunks (Earthquake, Nuke, Holy Bomb, Giga Black Hole)
	/// so they credit kills, DPS and trick kills while respecting <see cref="NoitaWorldConfig.SelfDamage"/>,
	/// leaving enemy-origin, environmental, unowned rubble and corpses unattributed.
	/// </summary>
	internal static bool TryGetFallingGroundCaster(NoitaEntity owner, out int casterId, bool requireDamagesPlayer = true)
	{
		casterId = 0;
		if (owner == null || owner.First<FallingGround>() is not { } loose ||
			loose.IsCorpse || EdibleRagdolls.IsCorpse(loose) ||
			(requireDamagesPlayer && !loose.DamagesPlayer) ||
			owner.HasTag("corpse") || owner.HasTag("necromancy_corpse") ||
			TerrainProtection.FromEnemy(owner) || TerrainProtection.HasEnvironmentTag(owner))
			return false;
		Player player = Damage.OwnerOf(owner);
		if (player == null && owner.DpsOwnerSlot >= 0 && (uint)owner.DpsOwnerSlot < Main.maxPlayers &&
			Main.player[owner.DpsOwnerSlot] is { active: true } stamped)
			player = stamped;
		if (player is not { active: true } || owner.World is not TWorld world)
			return false;
		casterId = world.PlayerEntity(player)?.Id ?? 0;
		return casterId != 0;
	}

	/// <summary>Protects town NPCs, friendly NPCs and critters from falling-terrain crush kills, matching <see cref="Damage.HitNpc"/>.</summary>
	internal static bool IsProtectedFriendlyTarget(NoitaEntity target, NoitaEntity bodyOwner)
	{
		if (target is not NpcProxy { Npc: { } npc }) return false;
		bool friendlyOrTownOrCritter = npc.friendly || npc.townNPC || npc.CountsAsACritter ||
			(uint)npc.type < (uint)NPCID.Sets.CountsAsCritter.Length && NPCID.Sets.CountsAsCritter[npc.type];
		if (!friendlyOrTownOrCritter) return false;
		if (TerrainProtection.FromEnemy(bodyOwner) &&
			npc.ModNPC is global::NoitaWorld.Content.Creatures.NoitaCreature { Charmed: true })
			return false;
		return true;
	}

	private static bool IsSelfExemptPlayerFallingGround(NoitaEntity target, int groundCasterId)
	{
		if (groundCasterId == 0 || target is not PlayerProxy victim) return false;
		if (target.World?.Get(groundCasterId) is not PlayerProxy caster) return false;
		if (caster.Player == victim.Player) return !NoitaWorldConfig.SelfDamage;
		return !Damage.Rivals(caster.Player, victim.Player);
	}

	internal static void Scan(NoitaComponent damage, bool hostKickScan = false)
	{
		if (!hostKickScan && !DamageModelCellScan.Due(damage)) return;
		NoitaEntity target = damage.Entity;
		Vector2 centre = Centre(target);
		int minX = (int)(target.X - 2), maxX = (int)(target.X + 2);
		int minY = (int)(target.Y - 12), maxY = (int)(target.Y + 4);
		if (BodyCells.AnyInBoxFast(minX, minY, maxX, maxY)) {
			int frame = unchecked((int)target.World.Frame);
			bool isPlayer = target.HasTag("player_unit");
			Body lastBody = null;
			bool lastValid = false;
			ResolvedBodyContact lastContact = default;
			for (int y = minY; y <= maxY; y++)
				for (int x = minX; x <= maxX; x++) {
					if (!BodyCells.TryCell(x, y, out Body body, out ushort material) || BodyPlatform.Type(MatterSystem.Rules.Defs[material]) != 1 || body.UserData is not NoitaEntity owner ||
						!BodyCells.DamagePixel(body, x, y, out Vector2 velocity, out int width, out int height)) continue;
					if (!ReferenceEquals(body, lastBody)) {
						lastBody = body;
						lastValid = TryResolveBodyContact(body, owner, target, frame, hostKickScan, out lastContact);
					}
					if (!lastValid) continue;
					AccumulateBodyPixel(damage, centre, in lastContact, x, y, velocity, width, height, isPlayer);
				}
		}
		if (hostKickScan && target is NpcProxy hostProxy && CreditedBodies.Count > 0)
			ScanHostHitbox(damage, hostProxy, centre);
	}

	private static void ScanHostHitbox(NoitaComponent damage, NpcProxy hostProxy, Vector2 centre)
	{
		var box = hostProxy.Npc.Hitbox;
		int minX = (int)MathF.Floor(box.Left / NoitaScale.Px);
		int minY = (int)MathF.Floor(box.Top / NoitaScale.Px);
		int maxX = (int)MathF.Ceiling(box.Right / NoitaScale.Px);
		int maxY = (int)MathF.Ceiling(box.Bottom / NoitaScale.Px);
		bool isPlayer = hostProxy.HasTag("player_unit");
		for (int i = 0; i < CreditedBodies.Count; i++) {
			CreditedBody credited = CreditedBodies[i];
			if (!credited.Owner.Alive) continue;
			if (!TryResolveCreditedContact(in credited, hostProxy, out ResolvedBodyContact contact)) continue;
			if (contact.IsStatic || !contact.IsAwake) continue;
			var state = new HostHitboxScanState(damage, centre, isPlayer, contact);
			BodyCells.VisitBossHitboxPixels(credited.Body, minX, minY, maxX, maxY, ref state, VisitHostHitboxPixelDelegate);
		}
	}

	private static bool TryResolveBodyContact(Body body, NoitaEntity owner, NoitaEntity target, int frame, bool hostKickScan, out ResolvedBodyContact contact)
	{
		contact = default;
		FallingGround loose = owner.First<FallingGround>();
		if (loose != null && IsProtectedFriendlyTarget(target, owner))
			return false;
		var credit = Perks.LitePerkMovement.BodyCredit(body);
		bool kickCredited = credit.Caster != 0 && unchecked(frame - 180) < credit.Frame;
		int spellCaster = 0;
		bool spellCredited = !kickCredited && TryGetSpellPhysicsCaster(owner, out spellCaster);
		int groundCaster = 0;
		bool groundCredited = !kickCredited && !spellCredited && TryGetFallingGroundCaster(owner, out groundCaster);
		if (groundCredited && IsSelfExemptPlayerFallingGround(target, groundCaster))
			return false;
		// Vanilla NPC proxies have no native DamageModel physics flag. A credited player impulse, player-cast physics spell,
		// or falling terrain chunk opts them into the same hit test across their full host hitbox.
		bool hostCredited = hostKickScan && (kickCredited || spellCredited || groundCredited || IsHostFallingGround(owner));
		int effectiveCaster = spellCredited ? spellCaster : groundCaster;
		contact = new ResolvedBodyContact(
			body.Type() == BodyType.Static,
			body.IsAwake(),
			BodyCells.NoitaMass(owner, body),
			loose?.DamagesPlayer == true || hostCredited,
			loose == null || groundCredited ? owner.Id : 0,
			credit.Frame,
			credit.Caster,
			credit.DirectThrow,
			effectiveCaster);
		return true;
	}

	private static bool TryResolveCreditedContact(in CreditedBody credited, NoitaEntity target, out ResolvedBodyContact contact)
	{
		contact = default;
		if (credited.Loose != null && IsProtectedFriendlyTarget(target, credited.Owner))
			return false;
		if (credited.GroundCredited && IsSelfExemptPlayerFallingGround(target, credited.GroundCaster))
			return false;
		bool hostCredited = credited.KickCredited || credited.SpellCredited || credited.GroundCredited || credited.HostFallingGround;
		int effectiveCaster = credited.SpellCredited ? credited.SpellCaster : credited.GroundCaster;
		contact = new ResolvedBodyContact(
			credited.Body.Type() == BodyType.Static,
			credited.Body.IsAwake(),
			BodyCells.NoitaMass(credited.Owner, credited.Body),
			credited.Loose?.DamagesPlayer == true || hostCredited,
			credited.Loose == null || credited.GroundCredited ? credited.Owner.Id : 0,
			credited.CreditFrame,
			credited.CreditCaster,
			credited.DirectThrow,
			effectiveCaster);
		return true;
	}

	private static void VisitHostHitboxPixel(ref HostHitboxScanState state, int px, int py, Vector2 velocity, int width, int height) =>
		AccumulateBodyPixel(state.Damage, state.Centre, in state.Contact, px, py, velocity, width, height, state.IsPlayer);

	private static void AccumulateBodyPixel(NoitaComponent damage, Vector2 centre, in ResolvedBodyContact contact,
		int x, int y, Vector2 velocity, int width, int height, bool isPlayer)
	{
		var candidate = new BodyCharacterDamage.Body(contact.IsStatic, contact.IsAwake, contact.Mass,
			width, height, contact.DamagesPlayer, contact.Source,
			LastTelekinesisFrame: contact.CreditFrame, TelekinesisCaster: contact.CreditCaster, DirectThrow: contact.DirectThrow,
			SpellCaster: contact.SpellCaster);
		BodyCharacterDamage.Accumulate(damage, candidate, centre, new Vector2(x, y), velocity, isPlayer);
	}

	/// <summary>
	/// Samples fast falling terrain chunks against the player before <see cref="BodyContacts"/> pushes them clear,
	/// so off-center overhead drops and stationary players still register crush impacts on the contact frame.
	/// </summary>
	internal static void ObservePlayerCollision(Player player, Body body)
	{
		if (!Authority.Write() || player == null || body == null ||
			body.Type() != BodyType.Dynamic || !body.IsAwake() ||
			body.UserData is not NoitaEntity { Alive: true } owner || !IsHostFallingGround(owner) ||
			TWorld.Instance is not { } world ||
			world.PlayerEntity(player) is not { Alive: true, Dying: false, Wreck: false } target ||
			Electric.DamageModelOf(target) is not { Enabled: true } damage)
			return;
		ObserveHitboxCollision(world, damage, target, player.Hitbox, body, owner);
	}

	/// <summary>Samples fast falling terrain chunks against walking Noita creatures before <see cref="CreatureBodyContacts"/> resolves overlap.</summary>
	internal static void ObserveNpcCollision(NPC npc, Body body)
	{
		if (!Authority.Write() || npc == null || !npc.active || body == null ||
			body.Type() != BodyType.Dynamic || !body.IsAwake() ||
			body.UserData is not NoitaEntity { Alive: true } owner || !IsHostFallingGround(owner) ||
			TWorld.Instance is not { } world ||
			world.NpcEntityIfAny(npc) is not { Alive: true, Dying: false, Wreck: false } target ||
			Electric.DamageModelOf(target) is not { Enabled: true } damage)
			return;
		ObserveHitboxCollision(world, damage, target, npc.Hitbox, body, owner);
	}

	private static void ObserveHitboxCollision(TWorld world, NoitaComponent damage, NoitaEntity target,
		Microsoft.Xna.Framework.Rectangle box, Body body, NoitaEntity owner, bool hostKickScan = false)
	{
		if (!TryResolveBodyContact(body, owner, target, unchecked((int)world.Frame), hostKickScan, out ResolvedBodyContact contact))
			return;
		Vector2 centre = Centre(target);
		int minX = (int)MathF.Floor(box.Left / NoitaScale.Px);
		int minY = (int)MathF.Floor(box.Top / NoitaScale.Px);
		int maxX = (int)MathF.Ceiling(box.Right / NoitaScale.Px);
		int maxY = (int)MathF.Ceiling(box.Bottom / NoitaScale.Px);
		var state = new HostHitboxScanState(damage, centre, target.HasTag("player_unit"), contact);
		BodyCells.VisitBossHitboxPixels(body, minX, minY, maxX, maxY, ref state, VisitHostHitboxPixelDelegate);
		if (damage.F("mPhysicsDamageThisFrame") > 0f)
			world.HasPendingBodyContactDamage = true;
	}

	/// <summary>
	/// Samples an awake falling terrain chunk against overlapping hostile Terraria NPCs, Bosses and Noita creatures
	/// immediately before a collision-triggered <see cref="BodyBlasts"/> explosion removes its grid pixels in the same tick.
	/// </summary>
	internal static void ObserveHostBodyBeforeBlast(TWorld world, Body body, NoitaEntity owner)
	{
		if (!Authority.Write() || world == null || body == null || owner == null ||
			body.Type() != BodyType.Dynamic || !body.IsAwake() || !IsHostFallingGround(owner))
			return;
		var tracked = world.BodyContactEntities;
		if (tracked.Count == 0) return;
		for (int i = 0; i < tracked.Count; i++) {
			NoitaEntity entity = tracked[i];
			if (!entity.Alive || entity.Dying || entity.Wreck ||
				entity is not NpcProxy { Npc: { active: true, friendly: false, townNPC: false, CountsAsACritter: false } } hostProxy ||
				Electric.DamageModelOf(entity) is not { Enabled: true } damage)
				continue;
			ObserveHitboxCollision(world, damage, hostProxy, hostProxy.Npc.Hitbox, body, owner,
				hostKickScan: entity.GetType() == typeof(NpcProxy));
		}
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
		NoitaEntity sourceEntity = target.World.Get(hit.Source);
		NoitaEntity responsible = target.World.Get(hit.TelekinesisCaster);
		if (responsible == null && sourceEntity != null && TryGetSpellPhysicsCaster(sourceEntity, out int spellCasterId))
			responsible = target.World.Get(spellCasterId);
		if (responsible == null && sourceEntity != null && TryGetFallingGroundCaster(sourceEntity, out int groundCasterId))
			responsible = target.World.Get(groundCasterId);
		if (responsible == null && hit.SpellCaster != 0)
			responsible = target.World.Get(hit.SpellCaster);
		// The native pass keeps the physical body for the scan but reports the credited telekinesis or spell caster at payment.
		NativeDamage.ApplyAttributed(target, hit.Damage, "physics_hit", responsible, cause: "$damage_physicshit", blow: blow,
			dpsSource: sourceEntity ?? responsible);
	}

	private static readonly List<NoitaEntity> _contactScratch = new();

	internal static void Update(TWorld world)
	{
		if (!Authority.Write()) return;
		// A kicked body, player-cast physics spell (e.g. Homing Rock), or falling terrain chunk can cross a host NPC
		// between native material samples. Only run the additional host hitbox scans while such movable bodies are awake.
		int frame = unchecked((int)world.Frame);
		CreditedBodies.Clear();
		_contactScratch.Clear();
		try {
			if (PhysicsSystem.World != null) {
				foreach (Body body in PhysicsSystem.World.Dynamic) {
					if (!body.IsAwake() || body.UserData is not NoitaEntity owner) continue;
					var credit = Perks.LitePerkMovement.BodyCredit(body);
					bool kickCredited = credit.Caster != 0 && unchecked(frame - 180) < credit.Frame;
					bool kickEligibleNow = kickCredited && unchecked(frame - 1) > credit.Frame;
					int spellCaster = 0;
					bool spellCredited = !kickCredited && TryGetSpellPhysicsCaster(owner, out spellCaster);
					int groundCaster = 0;
					bool groundCredited = !kickCredited && !spellCredited && TryGetFallingGroundCaster(owner, out groundCaster);
					bool hostFallingGround = !kickCredited && !spellCredited && IsHostFallingGround(owner);
					if (kickEligibleNow || spellCredited || groundCredited || hostFallingGround) {
						CreditedBodies.Add(new CreditedBody(
							body,
							owner,
							owner.First<FallingGround>(),
							credit.Frame,
							credit.Caster,
							credit.DirectThrow,
							kickCredited,
							spellCaster,
							spellCredited,
							groundCaster,
							groundCredited,
							hostFallingGround));
					}
				}
			}
			bool creditedBody = CreditedBodies.Count > 0;
			bool hasBodyCells = BodyCells.HasCells;
			if (!creditedBody && !hasBodyCells && !world.HasPendingBodyContactDamage)
				return;
			var tracked = world.BodyContactEntities;
			if (tracked.Count == 0) {
				world.HasPendingBodyContactDamage = false;
				return;
			}
			for (int i = 0; i < tracked.Count; i++)
				_contactScratch.Add(tracked[i]);
			bool stillPending = false;
			for (int i = 0; i < _contactScratch.Count; i++) {
				NoitaEntity entity = _contactScratch[i];
				if (!entity.Alive || entity.Dying || entity.Wreck || Electric.DamageModelOf(entity) is not { Enabled: true } damage) continue;
				if (creditedBody || hasBodyCells) {
					bool hostKickScan = creditedBody && entity.GetType() == typeof(NpcProxy) &&
						entity is NpcProxy { Npc: { friendly: false, townNPC: false, CountsAsACritter: false } };
					Scan(damage, hostKickScan);
				}
				Deliver(damage);
				if (damage.F("mPhysicsDamageThisFrame") > 0f)
					stillPending = true;
			}
			world.HasPendingBodyContactDamage = stillPending;
		}
		finally {
			_contactScratch.Clear();
			CreditedBodies.Clear();
		}
	}
}
