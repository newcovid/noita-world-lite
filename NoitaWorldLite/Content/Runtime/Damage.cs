using System;
using System.Collections.Generic;
using System.Reflection;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Runtime.Audio;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.Audio;
using Terraria.DataStructures;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

/// <summary>Applies Noita damage (already converted to Terraria units) to player / NPC proxies.</summary>
public static class Damage
{
	/// <summary>Total Terraria damage dealt to NPCs by Noita entities this session (tests read it).</summary>
	public static long DealtToNpcs;
	public static long DealtToPlayers;
	private static readonly long[] PendingServerDps = new long[Main.maxPlayers];

	internal static bool ShouldRecordDps(Player owner, NPC npc, int dealt) =>
		owner is { active: true } && dealt > 0 && npc != null && !npc.HideStrikeDamage;

	internal static void RecordDps(Player owner, NPC npc, int dealt, NPC realNpc = null, int clampedDamage = -1, bool crit = false, int abilityId = 0)
	{
		if (!ShouldRecordDps(owner, npc, dealt))
			return;
		if (Main.netMode == NetmodeID.SinglePlayer) {
			if (owner.accDreamCatcher)
				owner.addDPS(dealt);
			DpsExtremeBridge.RecordHit(owner, npc, realNpc, clampedDamage >= 0 ? clampedDamage : dealt, crit, abilityId);
			return;
		}
		if (Main.netMode == NetmodeID.Server && (uint)owner.whoAmI < (uint)PendingServerDps.Length) {
			PendingServerDps[owner.whoAmI] += dealt;
			DpsExtremeBridge.RecordHit(owner, npc, realNpc, clampedDamage >= 0 ? clampedDamage : dealt, crit, abilityId);
		}
	}

	internal static void FlushDps(NetworkPeer peer)
	{
		if (Main.netMode != NetmodeID.Server || peer is not { Guard.Ready: true })
			return;
		int slot = peer.Guard.Sender;
		if ((uint)slot >= (uint)PendingServerDps.Length)
			return;
		long pending = PendingServerDps[slot];
		bool hasExtreme = DpsExtremeBridge.HasPendingServerBatches(slot);
		if (pending <= 0 && !hasExtreme)
			return;
		PendingServerDps[slot] = 0;
		int credit = pending > 0 ? (int)Math.Min(int.MaxValue, pending) : 0;
		NetworkSession.Send(peer, PacketKind.DpsCredit, writer => {
			writer.Write(credit);
			DpsExtremeBridge.WriteAndMirrorServerBatches(slot, writer);
		});
	}

	internal static void ClearDps()
	{
		Array.Clear(PendingServerDps);
		DpsExtremeBridge.ClearPending();
	}

	internal static void ClearDps(int slot)
	{
		if ((uint)slot < (uint)PendingServerDps.Length)
			PendingServerDps[slot] = 0;
		DpsExtremeBridge.ClearPending(slot);
	}

	internal static void ReceiveDpsCredit(NetworkPeer peer, System.IO.BinaryReader reader)
	{
		int credit = reader.ReadInt32();
		var batches = DpsExtremeBridge.ReadWireBatches(reader);
		Protocol.End(reader);
		if (credit < 0 || (credit == 0 && batches.Length == 0))
			throw new System.IO.InvalidDataException("dps credit");
		void Apply()
		{
			if (Main.netMode == NetmodeID.MultiplayerClient && !Main.gameMenu && NetworkSession.Ready &&
				NetworkSession.Client == peer && Main.LocalPlayer is { active: true } player) {
				if (credit > 0 && player.accDreamCatcher)
					player.addDPS(credit);
				if (batches.Length > 0)
					DpsExtremeBridge.ApplyClientBatches(player.whoAmI, batches);
			}
		}
		if (Program.IsMainThread) Apply();
		else Main.QueueMainThreadAction(Apply);
	}

	/// <summary>
	/// A Noita blow is being dealt to a player through Terraria's hurt: the player's damage multipliers and game effects are
	/// already in its amount, so Terraria's hooks leave it (<see cref="NoitaEffectsPlayer"/>).
	/// </summary>
	[ThreadStatic] public static bool NoitaBlow;
	[ThreadStatic] private static NoitaEntity _hurtSource;
	internal static NoitaEntity HurtSource => _hurtSource;

	/// <summary>Runs a hurt as a Noita blow (<see cref="NoitaBlow"/>).</summary>
	public static T AsNoita<T>(Func<T> hurt, NoitaEntity source = null)
	{
		bool outer = NoitaBlow;
		NoitaEntity outerSource = _hurtSource;
		NoitaBlow = true;
		_hurtSource = source;
		try {
			return hurt();
		}
		finally {
			NoitaBlow = outer;
			_hurtSource = outerSource;
		}
	}

	/// <param name="scaled">The damage carries its source's multiplier (the DamageScale of the projectile it comes from): a
	/// player takes it at the character's durability instead (<see cref="Progression.ToPlayer"/>).</param>
	/// <summary>
	/// The damage message's blood fields (<see cref="Core.Cells.BloodSpray"/>): the impulse (Noita px/s) and its scale, the
	/// blow's blood_count_multiplier and the hit point (Noita px).
	/// </summary>
	public readonly record struct Blow(Vector2 Impulse, float Scale, float Count, Vector2 At,
		bool DirectTelekineticThrow = false, Vector2? ProjectileVelocity = null)
	{
		public bool IncludesExplosion { get; init; }
		internal bool AuthoredContact { get; init; }
		internal bool MeleeBite { get; init; }
		internal bool RigidBodyImpact { get; init; }
		internal string Message { get; init; }
		internal NoitaEntity Responsible { get; init; }
		internal NoitaEntity Recipient { get; init; }
		internal NoitaComponent Projectile { get; init; }
		internal float? ChannelPenetration { get; init; }

		/// <summary>A projectile's: its velocity × ragdoll_force_multiplier, scaled by √(0.005 / ragdoll_force_multiplier).</summary>
		public static Blow Of(NoitaComponent projectile, Vector2 velocity, Vector2 at)
		{
			float r = projectile.F("ragdoll_force_multiplier", Core.Cells.BloodSpray.DefaultRagdollForce);
			return new Blow(velocity * r, Core.Cells.BloodSpray.ImpulseScale(r), projectile.F("blood_count_multiplier", 1), at,
				ProjectileVelocity: velocity) { Projectile = projectile, IncludesExplosion = projectile.OF("damage_by_type", "explosion") > 0 };
		}
	}

	/// <summary>The blow being dealt to an NPC by <see cref="Apply"/>, for its hit effect; null for Terraria's own hits.</summary>
	public static Blow? Current { get; private set; }

	/// <summary>
	/// Runs a strike on an NPC from a Noita source that has no blow of its own (a creature's bite, a material, electricity):
	/// its blood falls where it was hit.
	/// </summary>
	internal static T Struck<T>(NPC npc, Func<T> strike, Blow? blow = null)
	{
		Blow? outer = Current;
		Current = blow ?? new Blow(Vector2.Zero, 1, 1, npc.Center / NoitaScale.Px);
		try {
			return strike();
		}
		finally {
			Current = outer;
		}
	}

	public static void Apply(NoitaEntity target, float terrariaDamage, NoitaEntity source, Vector2 knockbackDir, bool crit, bool healing = false,
		float knockback = 0, bool scaled = false, string damageType = "projectile", NoitaComponent projectile = null, Blow? blow = null, string cause = null) =>
		ApplyCore(target,terrariaDamage,source,knockbackDir,crit,healing,knockback,scaled,damageType,projectile,blow,cause,false);

	/// <summary>A direct Lua damage amount: physical creatures retain its resisted fraction through Terraria's integer hit.</summary>
	internal static void ApplyScript(NoitaEntity target, float terrariaDamage, NoitaEntity source, Vector2 knockbackDir, bool crit, bool healing = false,
		float knockback = 0, bool scaled = false, string damageType = "projectile", NoitaComponent projectile = null, Blow? blow = null, string cause = null)
	{
		if (target is NpcProxy { Npc.ModNPC: global::NoitaWorld.Content.Creatures.PhysicsCreature })
			ApplyCore(target,terrariaDamage,source,knockbackDir,crit,healing,knockback,scaled,damageType,projectile,blow,cause,true);
		else Apply(target,terrariaDamage,source,knockbackDir,crit,healing,knockback,scaled,damageType,projectile,blow,cause);
	}

	private static void ApplyCore(NoitaEntity target,float terrariaDamage,NoitaEntity source,Vector2 knockbackDir,bool crit,bool healing,
		float knockback,bool scaled,string damageType,NoitaComponent projectile,Blow? blow,string cause,bool precise)
	{
		using var hit = new Multiplayer.CastActorSamples.HitScope(target);
		if (target?.World is OwnerSpellWorld local) {
			var previous = Current;
			Current = blow ?? new Blow(Vector2.Zero, 1, 1, new(target.X, target.Y));
			try {
				local.ApplyDamage(target, (healing ? -Math.Abs(terrariaDamage) : terrariaDamage) * BerserkShots.DamageMultiplier(source) /
					Balance.NoitaDamageUnit, damageType, source, projectile, Current, cause, crit, knockback,CastDamageRoute.Strike,scaled);
			}
			finally { Current = previous; }
			return;
		}
		if (!Authority.Write() || target == null || PlayerCessation.IsAbsent(target))
			return;
		using var ragdollContext = EdibleRagdolls.EnterDamage(target, damageType, projectile?.S("ragdoll_fx_on_collision", "NORMAL"));
		using var necromancyHit = Necromancy.ObserveHit(target, projectile, source, healing);
		terrariaDamage *= BerserkShots.DamageMultiplier(source);
		Diagnostics.RuntimeDiagnostics.Observer?.BeforeDamage(target, source, healing);
		Blow? outer = Current;
		// a blow without its own fields (areas, beams, materials) carries no impulse: its blood falls where it was hit
		Current = blow ?? new Blow(Vector2.Zero, 1, 1, source != null ? new Vector2(source.X, source.Y) : new Vector2(target.X, target.Y));
		try {
			Deal(target, terrariaDamage, source, knockbackDir, crit, healing, knockback, scaled, damageType, projectile, cause, precise);
		}
		finally {
			Current = outer;
		}
	}

	private static void Deal(NoitaEntity target, float terrariaDamage, NoitaEntity source, Vector2 knockbackDir, bool crit, bool healing,
		float knockback, bool scaled, string damageType, NoitaComponent projectile, string cause, bool precise)
	{
		Player owner = (source?.Root as PlayerProxy)?.Player ?? OwnerOf(source);
		bool summon = Perks.LitePerkCompanions.IsSummonDamage(source);
		if (!healing && summon && target is PlayerProxy or NpcProxy { Npc.friendly: true }) return;
		if (target is NpcProxy credited && !healing && terrariaDamage > 0)
			Perks.LitePerkOathKills.Observe(credited.Npc, owner);
		using var perkKill = target is NpcProxy targetNpc
			? Perks.PerkKillAttribution.Enter(targetNpc.Npc, owner, Perks.PerkKillAttribution.IsTrickDamage(damageType, source, Current),
				summon)
			: Perks.PerkKillAttribution.Enter(null, null, false);
		switch (target) {
			case NpcProxy { Npc.ModNPC: global::NoitaWorld.Content.Creatures.PhysicsCreature physics }:
				physics.Hit(terrariaDamage, owner, knockbackDir, crit, healing, knockback, damageType, projectile, source, precise, Current);
				break;
			case NpcProxy np:
				HitNpc(np.Npc, terrariaDamage, owner, knockbackDir, crit, healing, knockback, damageType, projectile, source, Current);
				break;
			case PlayerProxy pp:
				if (!healing && Perks.LitePerkCompanions.RatPacified(source, pp.Player)) break;
				// the player's own blows (a returning projectile, a saw blade, a beam, an area) as in Noita, unless the config
				// turns self damage off; the player's explosions take the same switch in Explosion
				if (!healing && owner == pp.Player && !NoitaWorldConfig.SelfDamage)
					break;
				// the player's own damage_multipliers by the blow's damage types (Noita's DamageModel)
				float playerDamage = healing ? -Math.Abs(terrariaDamage) * pp.Multiplier("healing")
					: Progression.ToPlayer(terrariaDamage, ScaleOf(source), damageType, projectile, scaled) * HostileOf(source) * pp.Multiplier(projectile, damageType, Current);
				if (playerDamage > 0) playerDamage *= BannerDefense(pp.Player, source);
				bool meleeBlow = !healing && projectile == null && NewGamePlusRules.TypeName(damageType) == "melee";
				HitPlayerWithBlow(pp.Player, Math.Abs(playerDamage), owner, knockbackDir, playerDamage < 0,
					source != null ? Current : null, () => DeathMessages.For(pp.Player, TypeOf(projectile, damageType), owner, source, cause),
					source: source, flashKind: DamageFlashPulse.KindOf(damageType),
					nativeHurtCue: IsMeleeBite(projectile, Current) ? "player/damage/melee" : PlayerHurtCue(damageType, HasProjectileHurtCue(projectile)),
					wardType: !healing && terrariaDamage > 0 ? TypeOf(projectile, damageType) : null,
					melee: meleeBlow);
				break;
			default:
				target.First<MortalBehaviour>()?.TakeDamage((healing ? Math.Abs(terrariaDamage) : terrariaDamage) / Balance.NoitaDamageUnit,
					source, cause ?? damageType, damageType: damageType, projectile: projectile, healing: healing, critical: crit, knockback: knockback, blow: Current);
				break;
		}
		if (!healing && terrariaDamage > 0 && damageType == "electricity" && target.Alive && !target.Dying &&
			!Electric.HasEffect(target, "STUN_PROTECTION_ELECTRICITY") && !Electric.HasEffect(target, "PROTECTION_ELECTRICITY")) {
			bool eligible = target switch {
				NpcProxy { Npc: { active: true, life: > 0 } } => true,
				PlayerProxy { Player: { active: true, dead: false } p } =>
					!p.GetModPlayer<Perks.LitePerkPlayer>().PreventsStatus("ELECTROCUTION") &&
					(owner != p || NoitaWorldConfig.SelfDamage) && !Perks.LitePerkCompanions.RatPacified(source, p),
				_ => false,
			};
			if (eligible) GameEffects.ApplyFile(target, "data/entities/misc/effect_electricity.xml", source);
		}
	}

	/// <summary>A blow's damage type for its death message: its projectile's largest damage type, else its own.</summary>
	private static string TypeOf(NoitaComponent projectile, string damageType)
	{
		if (projectile == null)
			return damageType;
		string best = "projectile";
		float most = projectile.F("damage", 0);
		foreach (string t in DeathTypes)
			if (projectile.OF("damage_by_type", t) is var d && d > most) {
				most = d;
				best = t;
			}
		return best;
	}

	private static readonly string[] DeathTypes = {
		"melee", "explosion", "electricity", "fire", "drill", "slice", "ice", "physics_hit", "radioactive", "poison", "curse", "holy", "overeating",
	};

	/// <summary>The multiplier a source's damage carries: its projectile's DamageScale (the root's, as the callers take it).</summary>
	public static float ScaleOf(NoitaEntity source) => source?.Root.First<ProjectileBehaviour>()?.DamageScale ?? 1f;

	/// <summary>
	/// The game-mode strength a source's blow to a player carries (<see cref="Difficulty.CreatureStrength"/>): its projectile's
	/// (the creature that shot it), or the creature's own when one inflicts it; 1 for players' and the world's damage.
	/// </summary>
	public static float HostileOf(NoitaEntity source) => source?.Root is not { } root ? 1f
		: root.First<ProjectileBehaviour>() is { } pb ? pb.HostileStrength : root is CastActor actor ? actor.Combat.SourceStrength : StrengthOfHost(root.Host);

	/// <summary>A hostile creature host's game-mode damage strength (1 for anything else).</summary>
	public static float StrengthOfHost(object host) => host switch {
		global::NoitaWorld.Content.Creatures.NoitaCreature c => c.Strength.Damage,
		global::NoitaWorld.Content.Creatures.PhysicsCreature c => c.Strength.Damage,
		_ => 1f,
	};

	public static Player OwnerOf(NoitaEntity source) => OwnerOfCore(source, 0);

	private static Player OwnerOfCore(NoitaEntity source, int depth)
	{
		if (source == null || depth > 8 || source.World is OwnerSpellWorld)
			return null;
		if (Perks.LitePerkCompanions.OwnerOf(source) is { } companionOwner) return companionOwner;
		if (Perks.LitePerkMatter.CorpseOwner(source) is { } corpseOwner) return corpseOwner;
		for (NoitaEntity e = source; e != null; e = e.Parent) {
			if (e is PlayerProxy pp)
				return pp.Player;
			if (e.First<NecromancyCorpseBehaviour>() is { } corpse && corpse.I("owner", -1) is var id && id >= 0 && id < Main.maxPlayers && Main.player[id].active)
				return Main.player[id];
			if (e.First<ProjectileBehaviour>(includeDisabled: true) is { Shooter: { } shooter } && !ReferenceEquals(shooter, e)) {
				if (shooter is PlayerProxy direct)
					return direct.Player;
				if (OwnerOfCore(shooter, depth + 1) is { } nested)
					return nested;
			}
		}
		return null;
	}

	internal static void SetDpsOwner(NoitaEntity entity, Player player)
	{
		if (entity == null || entity.World is OwnerSpellWorld || entity is PlayerProxy or NpcProxy || player is not { active: true })
			return;
		if ((uint)player.whoAmI < Main.maxPlayers)
			entity.DpsOwnerSlot = (short)player.whoAmI;
	}

	internal static void InheritDpsOwner(NoitaEntity target, NoitaEntity from)
	{
		if (target == null || from == null || target.World is OwnerSpellWorld || target is PlayerProxy or NpcProxy)
			return;
		if (target.DpsOwnerSlot >= 0)
			return;
		if (DpsOwnerOf(from) is { } owner)
			SetDpsOwner(target, owner);
	}

	internal static Player DpsOwnerOf(NoitaEntity source, Player resolvedOwner = null)
	{
		if (resolvedOwner is { active: true })
			return resolvedOwner;
		if (source == null || source.World is OwnerSpellWorld)
			return null;
		if (OwnerOf(source) is { active: true } direct)
			return direct;
		for (NoitaEntity e = source; e != null; e = e.Parent) {
			if ((uint)e.DpsOwnerSlot < Main.maxPlayers && Main.player[e.DpsOwnerSlot] is { active: true } stamped)
				return stamped;
			if (e.First<ProjectileBehaviour>(includeDisabled: true)?.Shooter is { } shooter &&
				(uint)shooter.DpsOwnerSlot < Main.maxPlayers && Main.player[shooter.DpsOwnerSlot] is { active: true } shotStamped)
				return shotStamped;
		}
		return null;
	}

	internal static short DpsOwnerSlotOf(NoitaEntity source)
	{
		if (source?.World is not TWorld || DpsOwnerOf(source) is not { } player || (uint)player.whoAmI >= Main.maxPlayers)
			return -1;
		return (short)player.whoAmI;
	}

	internal static int OwnerSlot(NoitaEntity source)
	{
		if (source?.World is not OwnerSpellWorld) return OwnerOf(source)?.whoAmI ?? -1;
		for (var entity=source; entity!=null; entity=entity.Parent) {
			if (entity is CastActor actor) return actor.PlayerActor ? actor.HostSlot : actor.Combat.OwnerSlot;
			if (entity.First<ProjectileBehaviour>(true)?.Shooter?.Root is CastActor shooter)
				return shooter.PlayerActor ? shooter.HostSlot : shooter.Combat.OwnerSlot;
			if (entity.First<NecromancyCorpseBehaviour>() is { } corpse && corpse.I("owner",-1) is >= 0 and var slot) return slot;
		}
		return -1;
	}

	internal static CastActor SampledOwner(NoitaEntity source)
	{
		if (source?.World is not OwnerSpellWorld world || OwnerSlot(source) is not (>=0 and var slot)) return null;
		return world.Actors.Find(actor => actor.PlayerActor && actor.HostSlot == slot) ??
			throw new InvalidOperationException("the attacker's combat sample is outside the current view");
	}

	internal static bool IsPlayerCaster(NoitaEntity caster) => caster?.Root is PlayerProxy or CastActor { PlayerActor: true };

	internal static bool IsPlayerProjectile(NoitaComponent projectile) =>
		projectile is ProjectileBehaviour shot && IsPlayerCaster(shot.Shooter);

	internal static float DirectAmount(NoitaEntity target,float amount,string type, NoitaEntity responsible, NoitaEntity carrier,bool summon)
	{
		if (target is PlayerProxy player) {
			amount=Progression.ToPlayer(amount*Balance.NoitaDamageUnit,ScaleOf(carrier),type)/Balance.NoitaDamageUnit*HostileOf(carrier);
			float defense=player.Player.statDefense,effect=player.Player.DefenseEffectiveness.Value;
			return amount*(NoitaWorldConfig.BalanceAdjustment ? PlayerHarm.DefenseShare(defense,effect,Progression.Tier())
				: PlayerHarm.DefenseLeft(defense,effect,Progression.Tier()));
		}
		if (target is CastActor { PlayerActor:true } sampled)
			return Progression.ToPlayer(amount*Balance.NoitaDamageUnit,ScaleOf(carrier),type)/Balance.NoitaDamageUnit*HostileOf(carrier)*sampled.Combat.DefenseShare;
		if (target is NpcProxy && OwnerOf(responsible) is { } owner) return owner.GetTotalDamage(summon?DamageClass.Summon:DamageClass.Magic).ApplyTo(amount);
		return target is CastActor { HostSlot: >=0 } && SampledOwner(responsible) is { } caster ? caster.Combat.ClassDamage(amount,summon) : amount;
	}

	/// <summary>Native entity attacks bypass Terraria's contact/projectile hooks, so consume its banner policy once here.</summary>
	internal static (float Offense, float Defense) BannerFactors(NPC npc)
	{
		var active = Main.SceneMetrics?.NPCBannerBuff;
		if (active == null) return (1, 1);
		float Factor(int npcId, bool offense) {
			int banner = Item.NPCtoBanner(npcId);
			if (banner <= 0 || banner >= active.Length || !active[banner]) return 1;
			var strength = ItemID.Sets.BannerStrength[Item.BannerToItem(banner)];
			return offense ? (Main.expertMode ? strength.ExpertDamageDealt : strength.NormalDamageDealt)
				: Main.expertMode ? strength.ExpertDamageReceived : strength.NormalDamageReceived;
		}
		return (Factor(npc.BannerID(), true), npc.ModNPC?.Banner is > 0 and var id ? Factor(id, false) : 1);
	}

	public static float BannerDefense(Player player, NoitaEntity source)
	{
		if (source == null) return 1;
		var pending = new Stack<NoitaEntity>(); var seen = new HashSet<NoitaEntity>();
		if (source != null) pending.Push(source);
		while (pending.Count > 0) {
			var entity = pending.Pop();
			if (!seen.Add(entity)) continue;
			if (entity is CastActor sampled && sampled.Combat.Has(CastCombatProfile.Traits.HasBanner)) return sampled.Combat.BannerDefense;
			if (player != null && entity.Host is ModNPC host && host.Banner > 0) {
				int banner = Item.NPCtoBanner(host.Banner);
				if (banner <= 0 || !player.HasNPCBannerBuff(banner)) return 1;
				var effect = ItemID.Sets.BannerStrength[Item.BannerToItem(banner)];
				return Main.expertMode ? effect.ExpertDamageReceived : effect.NormalDamageReceived;
			}
			if (entity.Parent != null) pending.Push(entity.Parent);
			if (entity.First<ProjectileBehaviour>()?.Shooter is { } shooter) pending.Push(shooter);
		}
		return 1;
	}
	public static float BannerOffense(Player player, NPC target)
	{
		if (player == null) return 1;
		var modifiers = new NPC.HitModifiers();
		player.ApplyBannerOffenseBuff(target, ref modifiers);
		return modifiers.TargetDamageMultiplier.Value;
	}
	[ThreadStatic] private static bool _pendingSmoothHostDefense;
	[ThreadStatic] private static bool _pendingSmoothHostDefenseMarked;
	private static bool _hostDefenseHookInstalled;
	private static readonly MethodInfo ToHitInfoMethod = typeof(NPC.HitModifiers).GetMethod(
		nameof(NPC.HitModifiers.ToHitInfo),
		BindingFlags.Instance | BindingFlags.Public,
		binder: null,
		types: new[] { typeof(float), typeof(bool), typeof(float), typeof(bool), typeof(float) },
		modifiers: null);
	private static readonly FieldInfo ModifyHitInfoField = typeof(NPC.HitModifiers).GetField(
		"ModifyHitInfo",
		BindingFlags.Instance | BindingFlags.NonPublic);
	private static readonly NPC.HitModifiers.HitInfoModifier SmoothHostDefenseMarker = (ref NPC.HitInfo _) => { };

	private delegate NPC.HitInfo ToHitInfoOrig(ref NPC.HitModifiers self, float baseDamage, bool crit, float baseKnockback, bool damageVariation, float luck);
	private delegate NPC.HitInfo ToHitInfoHook(ToHitInfoOrig orig, ref NPC.HitModifiers self, float baseDamage, bool crit, float baseKnockback, bool damageVariation, float luck);

	internal static void InstallHostDefenseHook()
	{
		if (_hostDefenseHookInstalled)
			return;
		if (ToHitInfoMethod == null)
			throw new InvalidOperationException("NPC.HitModifiers.ToHitInfo unavailable");
		MonoModHooks.Add(ToHitInfoMethod, (ToHitInfoHook)HookToHitInfo);
		_hostDefenseHookInstalled = true;
	}

	internal static void UninstallHostDefenseHook()
	{
		_hostDefenseHookInstalled = false;
		ClearSmoothHostDefense();
	}

	internal static void ArmSmoothHostDefense()
	{
		_pendingSmoothHostDefense = true;
		_pendingSmoothHostDefenseMarked = false;
	}

	internal static void ArmSmoothHostDefense(ref NPC.HitModifiers modifiers)
	{
		_pendingSmoothHostDefense = true;
		if (ModifyHitInfoField != null) {
			_pendingSmoothHostDefenseMarked = true;
			modifiers.ModifyHitInfo += SmoothHostDefenseMarker;
		}
		else {
			_pendingSmoothHostDefenseMarked = false;
		}
	}

	internal static void ClearSmoothHostDefense()
	{
		_pendingSmoothHostDefense = false;
		_pendingSmoothHostDefenseMarked = false;
	}

	private static bool HasSmoothHostDefenseMarker(ref NPC.HitModifiers self)
	{
		if (!_pendingSmoothHostDefenseMarked || ModifyHitInfoField == null)
			return true;
		object raw = ModifyHitInfoField.GetValueDirect(__makeref(self));
		if (ReferenceEquals(raw, SmoothHostDefenseMarker))
			return true;
		if (raw is Delegate del)
			return Array.IndexOf(del.GetInvocationList(), SmoothHostDefenseMarker) >= 0;
		return false;
	}

	private static NPC.HitInfo HookToHitInfo(ToHitInfoOrig orig, ref NPC.HitModifiers self, float baseDamage, bool crit, float baseKnockback, bool damageVariation, float luck)
	{
		bool apply = _pendingSmoothHostDefense && HasSmoothHostDefenseMarker(ref self);
		if (apply) {
			ClearSmoothHostDefense();
			ApplySmoothDefense(baseDamage, ref self);
		}
		return orig(ref self, baseDamage, crit, baseKnockback, damageVariation, luck);
	}

	internal static void ApplySmoothDefense(float baseDamage, ref NPC.HitModifiers modifiers)
	{
		if (modifiers.SuperArmor || !(baseDamage > 0f) || !float.IsFinite(baseDamage))
			return;
		float preDefense = modifiers.SourceDamage.ApplyTo(baseDamage);
		preDefense += modifiers.FlatBonusDamage.Value + modifiers.ScalingBonusDamage.Value * preDefense;
		preDefense *= modifiers.TargetDamageMultiplier.Value;
		float defense = MathF.Max(modifiers.Defense.ApplyTo(0f), 0f);
		float effectiveDefense = SpellDefenseRules.EffectiveDefense(
			defense,
			modifiers.ScalingArmorPenetration.Value,
			modifiers.ArmorPenetration.Value,
			modifiers.DefenseEffectiveness.Value);
		float threshold = SpellDefenseRules.TransitionThreshold(effectiveDefense);
		if (preDefense > 0f && effectiveDefense > 0f && preDefense < threshold) {
			modifiers.DefenseEffectiveness *= SpellDefenseRules.ComputeEffectivenessScale(preDefense, effectiveDefense);
			modifiers.DamageVariationScale *= SpellDefenseRules.ComputeSlope(preDefense, effectiveDefense);
		}
	}

	internal static int StrikeNative(NPC npc, float amount, Player owner, int direction, bool crit, float knockback, bool variation,
		string damageType = "projectile", NoitaComponent projectile = null, bool bypassDefense = false, bool summon = false,
		NoitaEntity source = null, NoitaEntity dpsSource = null, Player dpsOwnerOverride = null)
	{
		NpcProxy target = null;
		if (Authority.IsOwner && !npc.immortal)
			target = npc.ModNPC switch {
				global::NoitaWorld.Content.Creatures.NoitaCreature creature => creature.Proxy,
				global::NoitaWorld.Content.Creatures.PhysicsCreature creature => creature.Proxy,
				_ => null,
			};
		bool nativeNpc = target != null || npc.ModNPC is global::NoitaWorld.Content.Creatures.NoitaCreature or global::NoitaWorld.Content.Creatures.PhysicsCreature;
		bool nativePush = target is CreatureProxy && projectile is ProjectileBehaviour && Current?.ProjectileVelocity != null;
		var modifiers = npc.GetIncomingStrikeModifiers(summon ? DamageClass.Summon : DamageClass.Magic, direction);
		owner?.ApplyBannerOffenseBuff(npc, ref modifiers);
		if (bypassDefense) {
			modifiers.DefenseEffectiveness *= 0f;
		}
		else if (!nativeNpc) {
			if (owner != null) {
				float flatPen = owner.GetTotalArmorPenetration(summon ? DamageClass.Summon : DamageClass.Magic);
				if (flatPen != 0f) modifiers.ArmorPenetration += flatPen;
			}
			float channelPen = Math.Clamp(Current?.ChannelPenetration ?? SpellDefenseRules.ChannelPenetration(damageType), 0f, 1f);
			if (channelPen > 0f) modifiers.ScalingArmorPenetration += channelPen;
			if (NoitaWorldConfig.SpellDefenseRule == SpellDefenseMode.BalancedTerraria)
				ApplySmoothDefense(amount, ref modifiers);
		}
		// Native impact messages carry authored damage. Host modifiers still resolve the strike.
		bool nativeImpact = target != null && IsFixedNativeImpact(projectile, Current);
		if (nativeImpact) modifiers.HideCombatText();
		var hit = modifiers.ToHitInfo(amount, crit, nativePush ? 0f : knockback, variation && !nativeImpact);
		double exactPoints = nativeImpact ? ImpactPoints(amount, modifiers, hit) : hit.Damage;
		using var projection = nativeImpact && target is CreatureProxy && !hit.InstantKill
			? new EnemyPerkDamageSystem.NativeStrikeScope(target, NativeDamage.Hp(target), exactPoints / Balance.NoitaDamageUnit)
			: default;
		if (nativeImpact && npc.ModNPC is global::NoitaWorld.Content.Creatures.PhysicsCreature physics)
			physics.ProjectImpact(exactPoints, hit.Damage);
		NoitaEntity attributionSource = dpsSource ?? source ?? projectile?.Entity;
		Player dpsOwner = dpsOwnerOverride is { active: true } ? dpsOwnerOverride : DpsOwnerOf(attributionSource, owner);
		NPC realNpc = DpsExtremeBridge.ResolveRealNpc(npc);
		int preHitLife = realNpc?.life ?? 0;
		if (owner != null) npc.PlayerInteraction(owner.whoAmI);
		using var ragdollContext = EdibleRagdolls.EnterDamage(target, damageType, projectile?.S("ragdoll_fx_on_collision", "NORMAL"));
		int dealt = npc.StrikeNPC(hit, noPlayerInteraction: owner == null);
		double? accepted = nativeImpact && target is CreatureProxy ? EnemyPerkDamageSystem.AcceptedImpact(target) : null;
		if (dealt > 0 || accepted > 0) {
			if (target != null) {
				bool fatal = npc.life <= 0 || npc.ModNPC is global::NoitaWorld.Content.Creatures.PhysicsCreature { Health.Dead: true };
				if (nativePush && !fatal && projectile is ProjectileBehaviour shot && Current?.ProjectileVelocity is { } velocity)
					ApplyProjectileKnockback((CreatureProxy)target, shot, velocity);
				SpriteDamageFlash.Record(target, damageType, projectile, hit.Crit, fatal, knockback, replica: true);
				NativeAudioSystem.ObserveMusicAttack(target, owner);
			}
			Perks.LitePerkMatter.OnAttack(owner, npc, dealt);
			if (npc.ModNPC is not global::NoitaWorld.Content.Creatures.PhysicsCreature) {
				int clamped = DpsExtremeBridge.ClampDealtDamage(realNpc, preHitLife, dealt);
				int abilityId = DpsExtremeBridge.ResolveAbilityId(attributionSource, damageType, Current?.Message, Current);
				RecordDps(dpsOwner, npc, dealt, realNpc, clamped, hit.Crit, abilityId);
			}
		}
		SyncStrike(npc, in hit, dealt);
		return dealt;
	}

	internal static bool IsFixedNativeImpact(NoitaComponent projectile, Blow? blow) =>
		projectile is ProjectileBehaviour || blow is { IncludesExplosion: true } or { AuthoredContact: true };

	// tModLoader returns whole HitInfo.Damage. Native targets retain the fraction of an unarmoured hit.
	// Explicit host armour, instant kills, damage limits and final hit overrides keep their resolved damage.
	internal static double ImpactPoints(float amount, NPC.HitModifiers modifiers, NPC.HitInfo hit)
	{
		if (hit.InstantKill || modifiers.SuperArmor || modifiers.Defense.ApplyTo(0) > 0) return hit.Damage;
		float source = modifiers.SourceDamage.ApplyTo(amount);
		source += modifiers.FlatBonusDamage.Value + modifiers.ScalingBonusDamage.Value * source;
		source *= modifiers.TargetDamageMultiplier.Value;
		float precise = modifiers.FinalDamage.ApplyTo((hit.Crit ? modifiers.CritDamage : modifiers.NonCritDamage).ApplyTo(source));
		if (!float.IsFinite(precise) || precise <= 0 || precise >= int.MaxValue ||
			hit.Damage != Math.Max(1, (int)precise)) return hit.Damage;
		if (precise > hit.Damage && modifiers.GetDamage(amount + Math.Max(amount, 2), hit.Crit) <= hit.Damage) return hit.Damage;
		return precise;
	}

	private static void ApplyProjectileKnockback(CreatureProxy target, ProjectileBehaviour shot, Vector2 velocity)
	{
		// The native pass checks the incoming momentum before dividing by the actor's mass.
		Vector2 momentum = velocity * (shot.F("knockback_force") * shot.ShotMass);
		if (momentum == Vector2.Zero || target.First("GenomeDataComponent") == null ||
			momentum.Length() < (target.First("DamageModelComponent")?.F("minimum_knockback_force") ?? 0) ||
			Electric.HasEffect(target, "KNOCKBACK_IMMUNITY") || Electric.HasEffect(target, "KNOCKBACK")) return;
		float mass = target.First("CharacterDataComponent")?.F("mass", 1) ?? 1;
		if (!(mass > 0)) return;
		float scale = ((global::NoitaWorld.Content.Creatures.NoitaCreature)target.Npc.ModNPC).Strength.Knockback / mass;
		var command = new Vec2(momentum.X * scale, -Math.Abs(momentum.Y) * scale);
		if (!float.IsFinite(command.X) || !float.IsFinite(command.Y) || command == default) return;
		// The native pass writes Controls.mJumpVelocity and independently adds the installed effect to platforming actors.
		if (target.First<PhysicsAIBehaviour>() is { } controller)
			controller.PublishProjectileKnockback(command);
		else target.First("ControlsComponent")?.Set("mJumpVelocity", command);
		if (target.First("CharacterPlatformingComponent") != null) {
			// The damaged actor owns this effect and its Lua children. The caster has no predicted colour for them.
			using var presentation = Main.netMode == NetmodeID.Server && CastEvents.Current.HasValue
				? new CastEvents.Scope(null) : (CastEvents.Scope?)null;
			((TWorld)target.World).SpawnRestored("data/entities/misc/effect_knockback.xml", target.X, target.Y, target.AddChild);
		}
	}

	internal static void SyncStrike(NPC npc, in NPC.HitInfo hit, int dealt)
	{
		if (Main.netMode != NetmodeID.Server || dealt <= 0) return;
		var accepted = hit;
		accepted.Damage = dealt;
		NetMessage.SendStrikeNPC(npc, in accepted);
		// An inactive NPC will no longer reach the host's normal netUpdate loop.
		if (!npc.active) NetMessage.SendData(MessageID.SyncNPC, number: npc.whoAmI);
		if ((uint)npc.realLife < Main.maxNPCs && npc.realLife != npc.whoAmI && !Main.npc[npc.realLife].active)
			NetMessage.SendData(MessageID.SyncNPC, number: npc.realLife);
	}

	internal static Blow? ImpactFor(NoitaEntity target) => Current is { Message: not null } hit && hit.Recipient == target ? hit : null;

	internal static bool HasNativeDamageModel(NoitaEntity target) =>
		target is CastActor actor && actor.Combat.Has(CastCombatProfile.Traits.NativeNpc|CastCombatProfile.Traits.NativeMortal) ||
		target is CreatureProxy or global::NoitaWorld.Content.Creatures.PhysicsCreatureProxy ||
		target is not (null or NpcProxy or PlayerProxy) && target.First<MortalBehaviour>() != null;

	internal static bool UsesNativeHitRandom(NoitaEntity target) =>
		target is PlayerProxy or CastActor { PlayerActor: true } || HasNativeDamageModel(target);

	internal readonly record struct Critical(int Chance, float Multiplier)
	{
		// DamageModel rolls each incoming message and applies the recipient's resistance.
		internal float Roll(NoitaEntity target, int hostBonus, Blow blow)
		{
			if (target == null) return 1;
			int draw = UsesNativeHitRandom(target) && target.World is SpellWorld native ? native.RollEngine15()
				: target.World is OwnerSpellWorld owner ? (CastEvents.Current.HasValue ? R.Int(0, 32767) : owner.RollEngine15())
				: Main.rand.Next(32768);
			if (draw % 100 + 1 > (long)Chance + hostBonus) return 1;
			float resistance = target.First("DamageModelComponent")?.F("critical_damage_resistance") ?? 0;
			float factor = 1 + (1 - resistance) * (Multiplier * Math.Max(1, Chance / 100f) - 1);
			if (factor <= 1 || resistance >= 1) return 1;
			bool hostNpc = target is CastActor { PlayerActor: false, NativeNpc: false } ||
				target is NpcProxy and not (CreatureProxy or global::NoitaWorld.Content.Creatures.PhysicsCreatureProxy);
			if (!hostNpc && target.First("AnimalAIComponent") == null && target.First("PhysicsAIComponent") == null &&
				target.First("WormComponent") == null && target.First("BossDragonComponent") == null) return 1;
			if (target.World is SpellWorld world && world.Spawn(ProjectileBehaviour.CriticalImpact, blow.At.X, blow.At.Y) is { } fx)
				fx.Rotation = MathF.Atan2(-MathF.Abs(blow.Impulse.Y), blow.Impulse.X);
			return factor;
		}
	}

	/// <summary>A target's native damage multipliers and basic protection/weakness effects, counted once per type.</summary>
	public static float Multiplier(NoitaEntity target, string type, NoitaComponent projectile = null)
	{
		var model = Electric.DamageModelOf(target);
		if (projectile != null && ImpactFor(target) == null)
			return CompositeMultiplier(target, model, projectile);
		// Terraria asks about every potential collision; the usual single-type query needs no per-hit delegate.
		string nativeType = NewGamePlusRules.TypeName(type);
		return CreatureHealth.TypeMultiplier(model, nativeType, EffectMultiplier(target, nativeType));
	}

	// The native pass dispatches the Dragon's melee|bite mask to the default DamageModel branch. Game effect pass
	// still checks the melee bit on the same message.
	internal static bool IsMeleeBite(NoitaComponent projectile, Blow? blow) => projectile == null && blow is { MeleeBite: true };

	internal static float Multiplier(NoitaEntity target, string type, NoitaComponent projectile, Blow? blow) =>
		IsMeleeBite(projectile, blow) ? EffectMultiplier(target, NewGamePlusRules.TypeName(type)) : Multiplier(target, type, projectile);

	private static float CompositeMultiplier(NoitaEntity target, NoitaComponent model, NoitaComponent projectile) =>
		CreatureHealth.Multiplier(model, "projectile", projectile, type => EffectMultiplier(target, type));

	private static float EffectMultiplier(NoitaEntity target, string type)
	{
		if (target is NpcProxy npc) return npc.Npc.GetGlobalNPC<NoitaEffectsNPC>().Taken(target,type);
		if (target is CastActor actor) return actor.Combat.Rate(type) * DamageModelRules.EffectMultiplier(type,actor,
			static (a,effect) => a.Combat.HostEffect(effect) || Electric.HasEffect(a,effect));
		return DamageModelRules.EffectMultiplier(type,target,static (entity,effect) => Electric.HasEffect(entity,effect));
	}

	public static void HitNpc(NPC npc, float damage, Player owner, Vector2 dir, bool crit, bool healing, float knockback,
		string damageType = "projectile", NoitaComponent projectile = null, NoitaEntity source = null, Blow? blow = null,
		bool playerSpell = false, NoitaEntity dpsSource = null, Player dpsOwnerOverride = null)
	{
		if (!Authority.Write())
			return;
		NoitaEntity ragdollTarget = npc.ModNPC switch {
			global::NoitaWorld.Content.Creatures.NoitaCreature creature => creature.Proxy,
			global::NoitaWorld.Content.Creatures.PhysicsCreature creature => creature.Proxy,
			_ => null,
		};
		using var ragdollContext = EdibleRagdolls.EnterDamage(ragdollTarget, damageType, projectile?.S("ragdoll_fx_on_collision", "NORMAL"));
		if (npc.ModNPC is global::NoitaWorld.Content.Creatures.PhysicsCreature physics) {
			physics.Hit(damage, owner, dir, crit, healing, knockback, damageType, projectile, source, blow: blow,
				dpsSource: dpsSource, dpsOwnerOverride: dpsOwnerOverride);
			return;
		}
		if (!npc.active || npc.life <= 0)
			return;
		if (healing) {
			damage = -Math.Abs(damage) * Multiplier(TWorld.Instance?.NpcEntity(npc), "healing");
			if (damage == 0) return;
			healing = damage < 0;
		}
		else {
			damage *= Multiplier(TWorld.Instance?.NpcEntity(npc), damageType, projectile, blow);
			if (damage == 0) return;
			healing = damage < 0;
		}
		if (healing) {
			if (ragdollTarget != null) {
				NativeDamage.ReceiveHealing(ragdollTarget, -damage / Balance.NoitaDamageUnit, blow?.Message ?? damageType,
					blow is { Message: not null } hit ? hit.Responsible : source, projectile);
				return;
			}
			int heal = (int)Math.Round(Math.Abs(damage));
			npc.life = Math.Min(npc.lifeMax, npc.life + heal);
			npc.HealEffect(heal);
			npc.netUpdate = true;
			return;
		}
		// friendly NPCs take no hits, except the player's charmed Noita creatures from non-player sources (hostile creatures)
		bool charmedByEnemy = owner == null && npc.ModNPC is global::NoitaWorld.Content.Creatures.NoitaCreature { Charmed: true };
		if (npc.dontTakeDamage || (npc.friendly && !npc.CountsAsACritter && !npc.townNPC && !charmedByEnemy))
			return;
		if (npc.townNPC && !(owner?.killGuide ?? false))
			return;
		// The retaliation tentacle supplies its own one-unit tip message, separate from its fractional point hits.
		bool retaliationTip = projectile?.Entity?.FilePath == VerletPhysicsBehaviour.RevengeTentacle;
		bool summon = Perks.LitePerkCompanions.IsSummonDamage(source);
		float dmg = damage;
		if (owner != null && !retaliationTip)
			dmg = owner.GetTotalDamage(summon ? DamageClass.Summon : DamageClass.Magic).ApplyTo(dmg);
		// Bosses take thrown tablet hits solely through rigid-body kinetic contact (BodyCharacterContacts -> NativeDamage),
		// never through base_book.xml's passive ProjectileComponent touch.
		if (projectile?.Entity?.HasTag("lite_thrown_tablet") == true && BodyCharacterContacts.IsBossNpc(npc))
			return;
		float final = ragdollTarget != null && IsFixedNativeImpact(projectile, blow)
			? dmg : Math.Max(1, (int)Math.Round(dmg));
		int hitDir = dir.X == 0 ? (owner != null && owner.Center.X > npc.Center.X ? -1 : 1) : Math.Sign(dir.X);
		int dealt;
		Blow? outer = Current;
		Current = blow ?? new Blow(Vector2.Zero, 1, 1, npc.Center / NoitaScale.Px);
		try {
			dealt = StrikeNative(npc, final, owner, hitDir, crit, knockback, variation: !retaliationTip,
				damageType, projectile, bypassDefense: false, summon: summon, source: source,
				dpsSource: dpsSource, dpsOwnerOverride: dpsOwnerOverride);
		}
		finally {
			Current = outer;
		}
		DealtToNpcs += dealt;
	}

	/// <summary>
	/// Hurts (or heals) a player by a Noita blow; <paramref name="death"/> gives the death message, asked only of a blow that
	/// could kill (<see cref="DeathMessages"/>).
	/// </summary>
	public static void HitPlayer(Player p, float damage, Player owner, Vector2 dir, bool healing, Func<PlayerDeathReason> death = null,
		NoitaEntity source = null, DamageFlashKind flashKind = DamageFlashKind.Ordinary, string nativeHurtCue = null, string wardType = null) =>
		HitPlayerWithBlow(p, damage, owner, dir, healing, null, death, source, flashKind, nativeHurtCue, wardType);

	internal readonly record struct SelfExplosionFeedback(PlayerProxy Target, Blow Blow, Critical Critical);

	internal static void HitPlayerWithBlow(Player p, float damage, Player owner, Vector2 dir, bool healing, Blow? selfBlow,
		Func<PlayerDeathReason> death = null, NoitaEntity source = null, DamageFlashKind flashKind = DamageFlashKind.Ordinary,
		string nativeHurtCue = null, string wardType = null, SelfExplosionFeedback? feedback = null, bool melee = false)
	{
		if (!Authority.Write() || !p.active || p.dead || PlayerCessation.IsAbsent(p))
			return;
		// another player's blow follows Terraria's PvP: both have it on and are not on the same team
		if (!healing && owner != null && owner != p && !Rivals(owner, p))
			return;
		if (!healing && damage <= 0) {
			if (wardType != null && p.GetModPlayer<Perks.LitePerkPlayer>().BlocksDamage(wardType) && TWorld.Instance is { } world)
				NativeDamageNumbers.Block(world.PlayerEntity(p));
			return;
		}
		int before = p.statLife;
		double dealt;
		using var meleeScope = melee ? TerrariaProjectileBridge.EnterMeleeBlow() : null;
		if (Main.netMode == NetmodeID.Server) {
			int amount = (int)Math.Clamp(Math.Round(healing ? Math.Abs(damage) : damage), healing ? 0 : 1, int.MaxValue);
			dealt = AsNoita(() => NetworkDamage.Apply(p, Reason(p, damage, healing, death), amount,
				Math.Sign(dir.X), healing, flashKind: flashKind, nativeHurtCue: nativeHurtCue), source);
			DealtToPlayers += (long)dealt;
		}
		else if (healing) {
			p.Heal((int)Math.Round(Math.Abs(damage)));
			return;
		}
		else {
			int final = (int)Math.Clamp(Math.Round(damage), 1, int.MaxValue);
			int hitDir = dir.X == 0 ? 0 : Math.Sign(dir.X);
			var reason = Reason(p, damage, healing, death);
			dealt = AsNoita(() => p.GetModPlayer<NoitaEffectsPlayer>().HurtWithFlash(reason, final, hitDir, 2f, flashKind, nativeHurtCue, feedback), source);
			DealtToPlayers += final;
		}
		if (dealt > 0 && p.statLife < before && owner == p && selfBlow is { } blow && TWorld.Instance is { } hurtWorld)
			Blood.SpraySelf(hurtWorld.PlayerEntity(p), blow);
	}

	internal static string PlayerHurtCue(string damageType, bool allowProjectile = true) => NewGamePlusRules.TypeName(damageType) switch {
		"projectile" when allowProjectile && damageType != null => "player/damage/projectile",
		"explosion" or "slice" => "player/damage/projectile",
		"physics_hit" => "player/damage/physics_hit",
		_ => null,
	};


	// The native pass puts projectile and slice in the same hurt sound branch.
	private static bool HasProjectileHurtCue(NoitaComponent projectile)
	{
		if (projectile == null || !(projectile.F("damage") > 0 || projectile.OF("damage_by_type", "slice") > 0))
			return false;
		foreach (string type in DamageModelRules.Types)
			if (type is not ("projectile" or "slice") && projectile.OF("damage_by_type", type) != 0)
				return false;
		return true;
	}

	internal static void PlayPlayerHurt(string cue, Vector2 at, SoundStyle? fallback = null)
	{
		if (cue == null)
			return;
		Vector2 source = NoitaScale.FromWorld(at);
		// Only an authoritative HP change publishes this voice. The caster needs the same receipt as nearby listeners.
		using var paidHit = Main.netMode == NetmodeID.Server && CastEvents.Current.HasValue
			? new CastEvents.Scope(null) : (CastEvents.Scope?)null;
		if (!NativeAudioSystem.TryPlay("data/audio/Desktop/player.bank", cue, source.X, source.Y, fallback) && fallback is { } style)
			Cosmetics.Sound(style, at);
	}

	/// <summary>Terraria's PvP between two players: both hostile, and on no team or different ones.</summary>
	public static bool Rivals(Player a, Player b) => a.hostile && b.hostile && (a.team == 0 || a.team != b.team);

	/// <summary>The death message of a blow that could kill; a blow that can't takes the player's generic one unbuilt.</summary>
	private static PlayerDeathReason Reason(Player p, float damage, bool healing, Func<PlayerDeathReason> death) =>
		!healing && damage >= p.statLife ? death?.Invoke() ?? DeathMessages.For(p, "projectile") : NetworkDamage.Reason(p);
}

internal sealed class HostDefenseHookSystem : ModSystem
{
	public override void Load() => Damage.InstallHostDefenseHook();

	public override void Unload() => Damage.UninstallHostDefenseHook();
}
