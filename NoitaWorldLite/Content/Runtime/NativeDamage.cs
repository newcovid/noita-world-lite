using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

/// <summary>Fractional native damage over time, without Terraria's hit invulnerability or random damage variation.</summary>
public static class NativeDamage
{
	private static readonly Dictionary<NoitaEntity, DamageFraction> Fractions = new();
	public static void Clear()
	{
		Fractions.Clear();
		Damage.ClearDps();
	}
	public static void Forget(NoitaEntity target) => Fractions.Remove(target);

	public static double Units(NoitaEntity e) => e is NpcProxy { Npc.ModNPC: global::NoitaWorld.Content.Creatures.PhysicsCreature p }
		? p.Health?.Units ?? 25 : 25;
	public static double Hp(NoitaEntity e) => e switch {
		CastActor actor => actor.Health.Value,
		PlayerProxy p => (p.Player.statLife - Fractions.GetValueOrDefault(e).Amount) / 25,
		NpcProxy { Npc.ModNPC: global::NoitaWorld.Content.Creatures.PhysicsCreature p } => p.Health?.Hp ?? 0,
		NpcProxy n => (n.Npc.life - Fractions.GetValueOrDefault(e).Amount) / 25,
		_ => e.First<MortalBehaviour>()?.PreciseHp ?? 0,
	};
	internal static int CreatureBar(double hp) => (int)Math.Clamp(Math.Ceiling(hp * Balance.NoitaDamageUnit), 0, int.MaxValue);

	internal static void SetCreatureHp(CreatureProxy target, double hp)
	{
		if (!double.IsFinite(hp)) return;
		int visible = CreatureBar(hp);
		double residue = visible - hp * Balance.NoitaDamageUnit;
		if (residue == 0) Fractions.Remove(target);
		else Fractions[target] = new(residue, DamageFlashKind.Ordinary);
		if (target.Npc.life != visible) target.Npc.netUpdate = true;
		target.Npc.life = visible;
	}
	// Whole Terraria life and the existing native fractional debit represent one health value.
	internal static int ProjectCreatureImpact(CreatureProxy target, double damage, bool grace)
	{
		if (grace) {
			Fractions.Remove(target);
			return Math.Max(0, target.Npc.life - 1);
		}
		Fractions[target] = Fractions.GetValueOrDefault(target).Add(damage * Units(target), DamageFlashKind.Ordinary, out int whole, out _);
		return whole;
	}

	public static double MaxHp(NoitaEntity e) => e switch {
		CastActor actor => actor.Health.Maximum,
		PlayerProxy p => p.Player.statLifeMax2 / 25d,
		NpcProxy { Npc.ModNPC: global::NoitaWorld.Content.Creatures.PhysicsCreature p } => p.Health?.MaxHp ?? 0,
		CreatureProxy { Npc.ModNPC: global::NoitaWorld.Content.Creatures.NoitaCreature creature } => creature.NativeMaxHp,
		NpcProxy n => n.Npc.lifeMax / 25d,
		_ => e.First("DamageModelComponent")?.D("max_hp", 1) ?? 1,
	};

	/// <summary>Ingestion is capped at the native health floor before projection to whole Terraria life.</summary>
	internal static bool ApplyOvereating(PlayerProxy target, double amount, bool lethal) =>
		ApplyIngestionDamage(target, amount, "overeating", "$damage_overeating", lethal);

	internal static void ApplyHunger(PlayerProxy target, double amount) =>
		ApplyIngestionDamage(target, amount, "curse", "$damage_hunger", lethal: false);

	private static bool ApplyIngestionDamage(PlayerProxy target, double amount, string type, string message, bool lethal)
	{
		Player player = target.Player;
		if (!Authority.Write() || !player.active || player.dead || player.creativeGodMode || PlayerCessation.IsAbsent(player) || !(amount > 0) ||
			Multiplayer.NetworkDamage.IsDamageBlockedByHost(player))
			return false;
		player.GetModPlayer<WitchPlayer>().RevealSprite();
		int whole;
		DamageFlashKind flash = DamageFlashKind.Ordinary;
		if (lethal) {
			Fractions.Remove(target);
			whole = player.statLife;
		}
		else
			Fractions[target] = Fractions.GetValueOrDefault(target).Add(amount * Units(target), flash, out whole, out flash);
		if (whole > 0 && Multiplayer.NetworkDamage.ApplyOverTime(player, whole, DeathMessages.For(player, type, cause: message), flash))
			Damage.DealtToPlayers += whole;
		return player.dead;
	}

	/// <summary>NO_HEAL remembers the lowest HP on its holder and caps later increases on its next update.</summary>
	internal static void LimitHealing(NoitaComponent effect, NoitaEntity target)
	{
		if (target?.Alive != true || target.World is not OwnerSpellWorld && !Authority.Write() || PlayerCessation.IsAbsent(target) ||
			target is CastActor a && a.Combat.Has(CastCombatProfile.Traits.Dead | CastCombatProfile.Traits.Absent) ||
			target is PlayerProxy p0 && (!p0.Player.active || p0.Player.dead || p0.Player.ghost || p0.Player.creativeGodMode ||
				Multiplayer.NetworkDamage.IsDamageBlockedByHost(p0.Player)) ||
			target is NpcProxy n0 && (!n0.Npc.active || n0.Npc.life <= 0)) return;
		RequireSettledHealth(target);
		double hp = Hp(target), previous = effect.D("no_heal_max_hp_cap", float.MaxValue);
		double cap = Math.Min(hp, previous);
		if (!double.IsFinite(cap) || cap < 0) return;
		if (cap != previous) {
			effect.Set("no_heal_max_hp_cap", cap);
			MeatBiomeRules.RememberCap(effect, cap);
		}
		if (hp <= cap) return;
		using var receipt = new Multiplayer.CastActorSamples.HitScope(target);
		if (target is CastActor actor) { ApplyLocalHealth(actor, hp - cap); return; }
		if (target is NpcProxy { Npc.ModNPC: global::NoitaWorld.Content.Creatures.PhysicsCreature physics }) {
			physics.Health?.Set("hp", cap);
			physics.DamageData.Set("hp", cap);
			return;
		}
		if (target.First<MortalBehaviour>() is { } mortal) { mortal.Set("hp", cap); return; }
		Fractions[target] = Fractions.GetValueOrDefault(target).Add((hp - cap) * Units(target), DamageFlashKind.Ordinary, out int whole, out _);
		if (whole == 0) return;
		if (target is PlayerProxy player) {
			player.Player.statLife -= whole;
			// A cap projects life without a hit, combat text or a damage flash.
			Multiplayer.NetworkDamage.Correct(player.Player, player.Player.statLife);
		}
		else if (target is NpcProxy npc) {
			npc.Npc.life -= whole;
			npc.Npc.netUpdate = true;
		}
	}

	/// <summary>REGENERATION writes HP directly in game effect pass; it is not damage of type healing.</summary>
	public static void Regenerate(NoitaEntity target)
	{
		if (target?.Alive != true) return;
		RequireSettledHealth(target);
		RestoreHealth(target, RecoveryAndBerserk.Regeneration(Hp(target), MaxHp(target), clampHostNpcMaxHp: NativeStatuses.IsHostOnlyNpc(target)));
	}

	/// <summary>Direct damage-model healing keeps sub-point credit and stops at the current maximum.</summary>
	internal static void RestoreHealth(NoitaEntity target, double requested, bool vampiric = false)
	{
		if (!CanRestore(target, requested, vampiric)) return;
		using var receipt = new Multiplayer.CastActorSamples.HitScope(target);
		RestoreLivingHealth(target, requested);
	}

	internal static void RestoreVampiricHealth(NoitaEntity target, double requested) =>
		RestoreHealth(target, requested, vampiric: true);

	// DamageModel sends the resisted, signed message even when the recipient is already at max_hp.
	internal static void ReceiveHealing(NoitaEntity target, double requested, string message, NoitaEntity responsible, NoitaComponent projectile = null)
	{
		if (!CanRestore(target, requested)) return;
		RestoreLivingHealth(target, requested);
		using (new DamageCallbackHealth.Scope(target, null))
			foreach (var script in target.ComponentsOf("LuaComponent").OfType<LuaScriptComponent>().ToArray())
				script.DamageReceived((float)-requested, message, responsible?.Id ?? 0, false, projectile?.Entity);
	}

	private static bool CanRestore(NoitaEntity target, double requested, bool vampiric = false) =>
		requested > 0 && double.IsFinite(requested) && target?.Alive == true && (target.World is OwnerSpellWorld || Authority.Write()) && !PlayerCessation.IsAbsent(target) &&
		(!vampiric || !TerrariaStatusSync.IsMoonLeechActive(target)) &&
		(target is not CastActor actor || !actor.Combat.Has(CastCombatProfile.Traits.Dead | CastCombatProfile.Traits.Absent)) &&
		(target is not PlayerProxy p || p.Player.active && !p.Player.dead) &&
		(target is not NpcProxy n || n.Npc.active && n.Npc.life > 0) &&
		target.First<MortalBehaviour>()?.Dead != true;

	internal static void RequireSettledHealth(NoitaEntity target)
	{
		if (target is CastActor actor && (actor.UncertainHealth.Count != 0 || actor.AwaitsStatusPayment()))
			throw new InvalidOperationException("target health is awaiting a host-resolved hit");
	}

	private static void ApplyLocalHealth(CastActor actor, double debit)
	{
		if (actor.World is OwnerSpellWorld owner && CastEvents.Current is { } key && owner.MayHit(key) && actor.Health.Predict(key, debit))
			actor.ApplyHealth();
	}

	private static void RestoreLivingHealth(NoitaEntity target, double requested)
	{
		RequireSettledHealth(target);
		double hp = Hp(target), maxHp = MaxHp(target);
		double amount = Math.Min(requested, maxHp - hp);
		if (!(amount > 0) || !double.IsFinite(amount)) return;
		if (target is CastActor actor) { ApplyLocalHealth(actor, -amount); return; }
		if (target.First<MortalBehaviour>() is { } mortal) { mortal.Regenerate(amount); return; }
		if (target is NpcProxy { Npc.ModNPC: global::NoitaWorld.Content.Creatures.PhysicsCreature physics }) {
			if (physics.Health == null || physics.Health.Dead) return;
			physics.Health.Set("hp", Math.Min(physics.Health.MaxHp, physics.Health.Hp + amount));
			physics.DamageData.Set("hp", physics.Health.Hp);
			return;
		}
		if (target is CreatureProxy creature) {
			SetCreatureHp(creature, Math.Min(maxHp, hp + amount));
			return;
		}
		Fractions[target] = Fractions.GetValueOrDefault(target).Add(-amount * Units(target), DamageFlashKind.Ordinary, out int whole, out _);
		if (hp + amount >= maxHp - 1e-12) {
			// Project the exact cap too: floating-point residue must not leave a full-health actor one displayed HP short.
			Fractions.Remove(target);
			whole = target is PlayerProxy cappedPlayer ? cappedPlayer.Player.statLife - cappedPlayer.Player.statLifeMax2
				: target is NpcProxy cappedNpc ? cappedNpc.Npc.life - cappedNpc.Npc.lifeMax : 0;
		}
		if (whole == 0) return;
		if (target is PlayerProxy player)
			Multiplayer.NetworkDamage.ApplyOverTime(player.Player, whole, Multiplayer.NetworkDamage.Reason(player.Player));
		else if (target is NpcProxy npc) {
			npc.Npc.life = Math.Min(npc.Npc.lifeMax, npc.Npc.life - whole);
			npc.Npc.netUpdate = true;
		}
	}

	public static void Script(NoitaEntity target, float amount, string type, NoitaEntity source, string cause, Damage.Blow? blow = null)
	{
		// Blood to Power's installed gun action prices its output at 20% of the caster's current Noita HP.
		string nativeType = NewGamePlusRules.TypeName(type);
		bool bloodPayment = nativeType == "curse" && cause == "$action_blood_to_power" && ReferenceEquals(source, target);
		if (!bloodPayment) amount = Damage.DirectAmount(target, amount, type, source, source, false);
		Apply(target, amount, nativeType, source, cause, blow);
	}

	public static void Apply(NoitaEntity target, double amount, string type, NoitaEntity source = null, string cause = null, Damage.Blow? blow = null,
		bool healing = false, string material = null) =>
		ApplyCore(target, amount, type, source, cause, blow, healing, material, reportSourceToScripts: true, dpsSource: null);

	internal static void ApplyAttributed(NoitaEntity target, double amount, string type, NoitaEntity source = null, string cause = null, Damage.Blow? blow = null,
		bool healing = false, string material = null, NoitaEntity dpsSource = null) =>
		ApplyCore(target, amount, type, source, cause, blow, healing, material, reportSourceToScripts: true, dpsSource: dpsSource);

	internal static void ApplyPoisonTick(NoitaEntity target, double amount, NoitaEntity source) =>
		ApplyCore(target, amount, "poison", source, "$damage_poison", null, false, null, reportSourceToScripts: false);

	private static void ApplyCore(NoitaEntity target, double amount, string type, NoitaEntity source, string cause, Damage.Blow? blow,
		bool healing, string material, bool reportSourceToScripts, NoitaEntity dpsSource = null)
	{
		if (amount <= 0 || !double.IsFinite(amount) || target?.Alive != true) return;
		NoitaEntity scriptSource = reportSourceToScripts ? source : null;
		if (!reportSourceToScripts && target.First<MortalBehaviour>() != null) {
			var at = source == null ? new Vector2(target.X, target.Y) : new Vector2(source.X, source.Y);
			blow = (blow ?? new Damage.Blow(Vector2.Zero, 1, 1, at)) with {
				Message = cause ?? type, Responsible = null, Recipient = target,
			};
		}
		using var sample = CastEvents.Current.HasValue && target.First<MortalBehaviour>() == null ? new Multiplayer.CastActorSamples.HitScope(target) : default;
		if (target?.World is OwnerSpellWorld local) {
			if (Electric.DamageModelOf(target)?.I("invincibility_frames") > 0) return;
			if (target.First<MortalBehaviour>() != null) {
				local.RollEngine15();
				Damage.Apply(target, (float)amount * Balance.NoitaDamageUnit, source, Vector2.Zero, false, healing,
					damageType: type, blow: blow, cause: cause);
			}
			else local.ApplyDamage(target, (float)(healing ? -amount : amount) * BerserkShots.DamageMultiplier(source), type, source, null, blow, cause, false, 0,CastDamageRoute.Direct);
			return;
		}
		if (!Authority.Write() || PlayerCessation.IsAbsent(target)) return;
		using var ragdollContext = EdibleRagdolls.EnterDamage(target, type);
		// Direct/status damage has no projectile, including a nested hit to the outer projectile's same target.
		using var directHit = Necromancy.ObserveHit(target, null, source, healing);
		if (Electric.DamageModelOf(target)?.I("invincibility_frames") > 0) return;
		Player owner = Damage.OwnerOf(source);
		NoitaEntity attributionSource = dpsSource ?? source;
		Player dpsOwner = Damage.DpsOwnerOf(attributionSource, owner);
		bool summonDamage = Perks.LitePerkCompanions.IsSummonDamage(source);
		bool dpsSummon = summonDamage || Perks.LitePerkCompanions.IsSummonDamage(attributionSource);
		if (type != "healing" && summonDamage && target is PlayerProxy or NpcProxy { Npc.friendly: true }) return;
		using var perkKill = target is NpcProxy victim
			? (IDisposable)Perks.PerkKillAttribution.Enter(victim.Npc, owner, Perks.PerkKillAttribution.IsTrickDamage(type, source, blow), summonDamage)
			: null;
		if (!healing && target is PlayerProxy bannerPlayer) amount *= Damage.BannerDefense(bannerPlayer.Player, source);
		else if (!healing && target is NpcProxy bannerNpc && owner != null) amount *= Damage.BannerOffense(owner, bannerNpc.Npc);
		MortalBehaviour mortal = null;
		if (target is PlayerProxy player) {
			Player p = player.Player;
			if (p.dead || !p.active || p.creativeGodMode ||
				!healing && type != "healing" && Multiplayer.NetworkDamage.IsDamageBlockedByHost(p) ||
				Perks.LitePerkCompanions.RatPacified(source, p) || owner == p && !NoitaWorldConfig.SelfDamage ||
				owner != null && owner != p && !Damage.Rivals(owner, p)) return;
			if (p.GetModPlayer<Perks.LitePerkPlayer>().BlocksDamage(NewGamePlusRules.TypeName(type))) {
				NativeDamageNumbers.Block(player);
				return;
			}
			amount *= player.Multiplier(type);
		}
		else {
			if (target is NpcProxy n && (!n.Npc.active || n.Npc.dontTakeDamage || n.Npc.life <= 0)) return;
			mortal = target.First<MortalBehaviour>();
			if (mortal == null) amount *= Damage.Multiplier(target, type);
		}
		// Material, status and direct script messages reach the same draw with zero critical chance.
		if (target.World is TWorld world && Damage.UsesNativeHitRandom(target))
			world.RollEngine15();
		if (mortal != null) {
			Damage.Apply(target, (float)amount * Balance.NoitaDamageUnit, source, Vector2.Zero, false, healing: healing, damageType: type, blow: blow, cause: cause);
			return;
		}
		if (healing) amount = -amount;
		// MortalBehaviour above delegates to Damage.Apply, which sends this same source-side message once.
		amount *= BerserkShots.DamageMultiplier(source);
		bool targetProtected = target switch {
			NpcProxy { Npc.ModNPC: global::NoitaWorld.Content.Creatures.PhysicsCreature protectedPhysics } =>
				protectedPhysics.Protected || protectedPhysics.Health == null || protectedPhysics.Health.Dead || protectedPhysics.NPC.immortal,
			NpcProxy npcProxy => npcProxy.Npc.immortal,
			_ => false,
		};
		if (!healing && !targetProtected && blow?.RigidBodyImpact == true && amount > 0 && target.World is TWorld bossWorld &&
			BodyCharacterContacts.TryGetBossGroup(target, out int groupKey, out double bossMaxHp)) {
			if (bossWorld.BossPhysics.TryMitigate(groupKey, amount, bossMaxHp, unchecked((int)bossWorld.Frame)) is not { } mitigated)
				return;
			amount = mitigated;
		}
		if (amount == 0) {
			if (!healing && target is CreatureProxy { Npc.immortal: false } blocked &&
				NewGamePlusRules.TypeName(type) == "projectile")
				NativeDamageNumbers.ProjectileBlock(blocked);
			return;
		}
		if (target is NpcProxy { Npc.ModNPC: global::NoitaWorld.Content.Creatures.PhysicsCreature physics }) {
			if (physics.Protected || physics.Health == null || physics.Health.Dead) return;
			if (amount < 0) {
				ReceiveHealing(target, -amount, cause ?? type, source);
				return;
			}
			double requested = amount;
			amount = EnemyPerkEffects.AdjustDamage(target, amount);
			if (amount == 0) return;
			double before = physics.Health.Hp;
			int barBefore = physics.Health.BarLife;
			physics.Health.Set("hp", amount < requested && amount > 0 ? EnemyPerkRules.GraceHp
				: Math.Min(physics.Health.MaxHp, before - amount));
			physics.DamageData.Set("hp", physics.Health.Hp);
			int barDealt = Math.Max(0, barBefore - physics.Health.BarLife);
			Damage.RecordDps(dpsOwner, physics.NPC, barDealt, physics.NPC, barDealt, crit: false,
				DpsExtremeBridge.ResolveAbilityId(attributionSource, type, cause, blow));
			bool isFatal = physics.Health.Dead;
			if (NativeDamageNumbers.Reports(target)) NativeDamageNumbers.Record(target, amount, false);
			EnemyPerkEffects.DamageReceived(target, amount);
			if (amount > 0) {
				Perks.LitePerkOathKills.Observe(physics.NPC, owner);
				if (owner != null) physics.NPC.PlayerInteraction(owner.whoAmI);
				NoitaEffectsNPC.RevealSprite(target);
			}
			if (isFatal) physics.RememberDamageDeath(source, type, blow);
			if (amount > 0) target.First<PhysicsAIBehaviour>()?.Damaged(type, source);
			if (amount > 0)
				using (new DamageCallbackHealth.Scope(target, before))
					foreach (LuaScriptComponent c in target.Components.OfType<LuaScriptComponent>().ToArray())
						c.DamageReceived((float)amount, cause ?? type, scriptSource?.Id ?? 0, isFatal);
			if (amount > 0) Damage.Struck(physics.NPC, () => {
				global::NoitaWorld.Content.Creatures.Blood.Spray(physics.NPC, new NPC.HitInfo { Damage = Math.Max(1, (int)Math.Min(int.MaxValue, amount * Units(target))) }, physics.DamageData, null, type);
				return 0;
			}, blow);
			return;
		}
		// Project the capped native HP with the same fractional balance used by subsequent material payments.
		if (amount < 0) {
			ReceiveHealing(target, -amount, cause ?? type, source);
			return;
		}
		// The native invisibility callback consumes positive damage before the host projects whole HP.
		if (amount > 0 && double.IsFinite(amount) && target is PlayerProxy hurtPlayer)
			hurtPlayer.Player.GetModPlayer<WitchPlayer>().RevealSprite();

		if (target is CreatureProxy creature) {
			NPC npc = creature.Npc;
			if (npc.immortal) return;
			Perks.LitePerkOathKills.Observe(npc, owner);
			if (owner != null) npc.PlayerInteraction(owner.whoAmI);
			NPC realNpc = DpsExtremeBridge.ResolveRealNpc(npc);
			int preHitLife = realNpc?.life ?? 0;
			var hit = new NPC.HitInfo {
				Damage = (int)Math.Clamp(amount * Units(target), 1, int.MaxValue),
				DamageType = dpsOwner != null ? (dpsSummon ? Terraria.ModLoader.DamageClass.Summon : Terraria.ModLoader.DamageClass.Magic) : Terraria.ModLoader.DamageClass.Default,
				HideCombatText = true,
			};
			var at = new Vector2(target.X, target.Y);
			var delivery = (blow ?? new Damage.Blow(Vector2.Zero, 1, 1, at)) with {
				Message = cause ?? type, Responsible = scriptSource, Recipient = target,
			};
			using var projection = new EnemyPerkDamageSystem.NativeStrikeScope(creature, Hp(target), amount);
			int dealt = Damage.Struck(npc, () => npc.StrikeNPC(hit, noPlayerInteraction: true), delivery);
			if (EnemyPerkDamageSystem.AcceptedImpact(creature) is > 0)
				SpriteDamageFlash.Record(creature, type, null, critical: false, fatal: npc.life <= 0, knockback: 0, replica: true);
			Damage.DealtToNpcs += dealt;
			int clamped = DpsExtremeBridge.ClampDealtDamage(realNpc, preHitLife, dealt);
			Damage.RecordDps(dpsOwner, npc, dealt, realNpc, clamped, crit: false,
				DpsExtremeBridge.ResolveAbilityId(attributionSource, type, cause, delivery));
			Damage.SyncStrike(npc, in hit, dealt);
			npc.netUpdate = true;
			return;
		}

		if (target is NpcProxy takenNpc) {
			float takenMultiplier = Math.Max(0f, takenNpc.Npc.takenDamageMultiplier);
			if (takenMultiplier <= 0f) return;
			amount *= takenMultiplier;
		}
		DamageFlashKind kind = target is PlayerProxy ? DamageFlashPulse.KindOf(type) : DamageFlashKind.Ordinary;
		double hpBefore = Hp(target);
		Fractions[target] = Fractions.GetValueOrDefault(target).Add(amount * Units(target), kind, out int whole, out var flashKind);
		if (whole == 0) {
			if (target is PlayerProxy fractional && amount > 0 && hpBefore > Hp(target))
				NotifyPlayerHealthLoss(fractional, owner, source, blow);
			if (target is NpcProxy && amount > 0) EnemyPerkEffects.DamageReceived(target, Math.Max(0, hpBefore - Hp(target)));
			// Whole NPC strikes already reveal through the host HitEffect path.
			if (amount > 0 && double.IsFinite(amount) && target is NpcProxy { Npc.immortal: false })
				NoitaEffectsNPC.RevealSprite(target);
			return;
		}
		switch (target) {
			case PlayerProxy p:
				if (Multiplayer.NetworkDamage.ApplyOverTime(p.Player, whole, DeathMessages.For(p.Player, type, owner, source, cause, material), flashKind,
					Damage.PlayerHurtCue(type))) {
					if (whole > 0 && hpBefore > Hp(target)) NotifyPlayerHealthLoss(p, owner, source, blow);
					Damage.DealtToPlayers += Math.Max(0, whole);
				}
				break;
			case NpcProxy n when whole < 0:
				n.Npc.life = Math.Min(n.Npc.lifeMax, n.Npc.life - whole); n.Npc.netUpdate = true;
				break;
			case NpcProxy n:
				Perks.LitePerkOathKills.Observe(n.Npc, owner);
				if (owner != null) n.Npc.PlayerInteraction(owner.whoAmI);
				NPC realNpc = DpsExtremeBridge.ResolveRealNpc(n.Npc);
				int preHitLife = realNpc?.life ?? 0;
				int strikeDamage = n.Npc.SuperArmor ? 1 : whole;
				var hit = new NPC.HitInfo {
					Damage = strikeDamage,
					DamageType = dpsOwner != null ? (dpsSummon ? Terraria.ModLoader.DamageClass.Summon : Terraria.ModLoader.DamageClass.Magic) : Terraria.ModLoader.DamageClass.Default,
					HitDirection = 0,
					Knockback = 0,
				};
				int dealt = Damage.Struck(n.Npc, () => n.Npc.StrikeNPC(hit, noPlayerInteraction: true), blow);
				Damage.DealtToNpcs += dealt;
				int clamped = DpsExtremeBridge.ClampDealtDamage(realNpc, preHitLife, dealt);
				Damage.RecordDps(dpsOwner, n.Npc, dealt, realNpc, clamped, crit: false,
					DpsExtremeBridge.ResolveAbilityId(attributionSource, type, cause, blow));
				Damage.SyncStrike(n.Npc, in hit, dealt);
				n.Npc.netUpdate = true;
				EnemyPerkEffects.DamageReceived(target, Math.Max(0, hpBefore - Hp(target)));
				break;
		}
	}

	private static void NotifyPlayerHealthLoss(PlayerProxy target, Player owner, NoitaEntity source, Damage.Blow? blow)
	{
		Player player = target.Player;
		if (owner == player && blow is { } impact)
			global::NoitaWorld.Content.Creatures.Blood.SpraySelf(target, impact);
		if (player.dead) return;
		var tactics = player.GetModPlayer<Perks.LitePerkTactics>();
		tactics.Retaliate(source);
		player.GetModPlayer<Perks.LitePerkMatter>().NativeRetaliation(source);
		tactics.OnNativeHealthLoss();
	}
}
