using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Perks;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>Filters native Terraria projectiles suitable for proxy bridging and field/shield/eater interaction.</summary>
public static class TerrariaProjectileFilter
{
	public static bool IsNativeCombatProjectile(Projectile p)
	{
		if (p == null || !p.active || p.damage <= 0)
			return false;
		if (p.minion || p.sentry || p.bobber || p.aiStyle == ProjAIStyleID.HeldProjectile || p.netImportant)
			return false;
		int type = p.type;
		if ((uint)type < (uint)Main.projPet.Length && Main.projPet[type])
			return false;
		if ((uint)type < (uint)Main.projHook.Length && Main.projHook[type])
			return false;
		if ((uint)type < (uint)ProjectileID.Sets.IsAWhip.Length && ProjectileID.Sets.IsAWhip[type])
			return false;
		if ((uint)type < (uint)ProjectileID.Sets.MinionShot.Length && ProjectileID.Sets.MinionShot[type])
			return false;
		return true;
	}

	public static bool CanDeflectOrEat(Projectile p)
	{
		if (!IsNativeCombatProjectile(p))
			return false;
		if (!float.IsFinite(p.velocity.X) || !float.IsFinite(p.velocity.Y))
			return false;
		float speedSq = p.velocity.LengthSquared();
		if (speedSq <= TerrariaProjectileRules.MinDeflectWorldSpeedSq)
			return false;
		if (p.trap && speedSq < 1f)
			return false;
		if (p.aiStyle == 0 && p.penetrate < 0 && !p.tileCollide && speedSq <= 1.05f)
			return false;
		return true;
	}
}

/// <summary>Per-projectile cooldown and single-touch-per-frame state for Noita shield/field interactions.</summary>
public sealed class TerrariaProjectileState : GlobalProjectile
{
	private long _lastCooldownTickFrame = -1;

	public override bool InstancePerEntity => true;

	public int ReflectedCooldownTicks { get; internal set; }
	public long LastFieldFrame { get; internal set; } = -1;
	public int ReflectedTeam { get; internal set; }

	public override void SetDefaults(Projectile entity) => ResetState();

	public override void OnSpawn(Projectile projectile, IEntitySource source) => ResetState();

	public override void PostAI(Projectile projectile)
	{
		if (ReflectedCooldownTicks <= 0)
			return;
		long frame = (long)Main.GameUpdateCount;
		if (_lastCooldownTickFrame != frame) {
			_lastCooldownTickFrame = frame;
			ReflectedCooldownTicks--;
		}
	}

	private void ResetState()
	{
		_lastCooldownTickFrame = -1;
		ReflectedCooldownTicks = 0;
		LastFieldFrame = -1;
		ReflectedTeam = TerrariaProjectileRules.TeamNone;
	}

	internal bool TryMarkFieldFrame(long frame)
	{
		if (!TerrariaProjectileRules.CanTouchField(frame, LastFieldFrame))
			return false;
		LastFieldFrame = frame;
		return true;
	}

	public static bool TryGet(Projectile p, out TerrariaProjectileState state)
	{
		if (p == null || !p.active || !p.TryGetGlobalProjectile(out state)) {
			state = null;
			return false;
		}
		return true;
	}

	public static bool CanReflect(Projectile p, int shieldTeam) =>
		TerrariaProjectileFilter.CanDeflectOrEat(p) &&
		TryGet(p, out var state) &&
		TerrariaProjectileRules.CanReflect(state.ReflectedCooldownTicks, state.ReflectedTeam, shieldTeam);

	public static bool TryTouchField(Projectile p, long frame) =>
		TerrariaProjectileFilter.CanDeflectOrEat(p) &&
		TryGet(p, out var state) &&
		state.TryMarkFieldFrame(frame);
}

/// <summary>Authoritative host-projectile mutation bridge and Noita melee thorns dispatcher.</summary>
public static class TerrariaProjectileBridge
{
	[ThreadStatic] private static bool _inThornsRetaliation;
	[ThreadStatic] private static bool _meleeBlowContext;

	private sealed class MeleeBlowScope : IDisposable
	{
		[ThreadStatic] private static MeleeBlowScope _pool;
		private MeleeBlowScope _next;
		private bool _previous;

		internal static MeleeBlowScope Acquire(bool isMelee)
		{
			var scope = _pool;
			if (scope != null) {
				_pool = scope._next;
				scope._next = null;
			}
			else {
				scope = new MeleeBlowScope();
			}
			scope._previous = _meleeBlowContext;
			_meleeBlowContext = isMelee;
			return scope;
		}

		public void Dispose()
		{
			_meleeBlowContext = _previous;
			_next = _pool;
			_pool = this;
		}
	}

	internal static IDisposable EnterMeleeBlow(bool isMelee = true) =>
		isMelee ? MeleeBlowScope.Acquire(true) : null;

	public static bool NeedsHostProjectileProxies(TWorld world)
	{
		if (world == null)
			return false;
		if (EnergyShieldBehaviour.HasActiveShield(world))
			return true;
		foreach (Player p in Main.ActivePlayers) {
			if (!p.active || p.dead || p.ghost || PlayerCessation.IsAbsent(p))
				continue;
			var perks = p.GetModPlayer<LitePerkPlayer>();
			if (perks.Has("SHIELD") ||
				perks.Has("PROJECTILE_REPULSION") ||
				perks.Has("PROJECTILE_SLOW_FIELD") ||
				perks.Has("PROJECTILE_REPULSION_SECTOR") ||
				perks.Has("PROJECTILE_EATER_SECTOR") ||
				perks.Has("ORBIT") ||
				perks.Has("TELEPORTITIS_DODGE"))
				return true;
		}
		return false;
	}

	public static bool TrySetVelocity(Projectile p, Vector2 worldVelocity)
	{
		if (!Authority.Write() || !TerrariaProjectileFilter.CanDeflectOrEat(p))
			return false;
		var (vx, vy) = TerrariaProjectileRules.ClampVelocity(worldVelocity.X, worldVelocity.Y);
		p.velocity = new Vector2(vx, vy);
		p.netUpdate = true;
		return true;
	}

	public static bool TrySetFromFieldScript(Projectile p, Vec2 noitaVelocity, long frame)
	{
		if (!Authority.Write() || !TerrariaProjectileState.TryTouchField(p, frame))
			return false;
		Vector2 worldVel = NoitaScale.VelToWorld(new Vector2(noitaVelocity.X, noitaVelocity.Y));
		var (vx, vy) = TerrariaProjectileRules.ClampVelocity(worldVel.X, worldVel.Y);
		p.velocity = new Vector2(vx, vy);
		p.netUpdate = true;
		return true;
	}

	public static bool TryRelocateOrbit(Projectile p, Vector2 centerWorld, long frame)
	{
		if (!Authority.Write() || !float.IsFinite(centerWorld.X) || !float.IsFinite(centerWorld.Y))
			return false;
		if (!TerrariaProjectileState.TryTouchField(p, frame))
			return false;
		var (vx, vy) = TerrariaProjectileRules.ClampVelocity(p.velocity.X, p.velocity.Y);
		p.velocity = new Vector2(vx, vy);
		p.Center = centerWorld;
		p.netUpdate = true;
		return true;
	}

	public static bool TrySetPosition(Projectile p, float noitaX, float noitaY)
	{
		if (!Authority.Write() || !TerrariaProjectileFilter.CanDeflectOrEat(p) ||
			!float.IsFinite(noitaX) || !float.IsFinite(noitaY))
			return false;
		p.Center = NoitaScale.ToWorld(noitaX, noitaY);
		p.netUpdate = true;
		return true;
	}

	public static bool TrySetLifetime(Projectile p, int noitaFrames)
	{
		if (!Authority.Write() || !TerrariaProjectileFilter.CanDeflectOrEat(p))
			return false;
		p.timeLeft = Math.Max(1, noitaFrames * (p.extraUpdates + 1));
		p.netUpdate = true;
		return true;
	}

	public static bool TryFlipToHostile(Projectile p)
	{
		if (!Authority.Write() || !TerrariaProjectileState.CanReflect(p, TerrariaProjectileRules.TeamEnemy))
			return false;
		if (!TerrariaProjectileRules.ShouldDeflect(p.friendly, p.hostile, guardsEnemy: true))
			return false;
		if (!TerrariaProjectileState.TryGet(p, out var state))
			return false;
		p.friendly = false;
		p.hostile = true;
		state.ReflectedCooldownTicks = TerrariaProjectileRules.ReflectedCooldownTicks;
		state.ReflectedTeam = TerrariaProjectileRules.TeamEnemy;
		p.netUpdate = true;
		return true;
	}

	public static bool TryReflect(Projectile p, Player owner, Vector2 shieldCenterWorld, float jitterRadians = 0f,
		int shieldTeam = TerrariaProjectileRules.TeamPlayer)
	{
		if (!Authority.Write() || !TerrariaProjectileState.CanReflect(p, shieldTeam))
			return false;
		if (!TerrariaProjectileRules.ShouldDeflect(p.friendly, p.hostile, shieldTeam == TerrariaProjectileRules.TeamEnemy))
			return false;
		if (!TerrariaProjectileState.TryGet(p, out var state))
			return false;

		Vector2 normal = p.Center - shieldCenterWorld;
		if (normal != Vector2.Zero && jitterRadians != 0f && float.IsFinite(jitterRadians)) {
			var (sin, cos) = MathF.SinCos(jitterRadians);
			normal = new Vector2(normal.X * cos - normal.Y * sin, normal.X * sin + normal.Y * cos);
		}
		var (vx, vy) = TerrariaProjectileRules.ReflectVelocity(p.velocity.X, p.velocity.Y, normal.X, normal.Y);
		p.velocity = new Vector2(vx, vy);
		p.damage = TerrariaProjectileRules.ScaleReflectedDamage(p.damage);
		if (shieldTeam == TerrariaProjectileRules.TeamPlayer) {
			p.hostile = false;
			p.friendly = true;
			if (owner is { active: true })
				p.owner = owner.whoAmI;
		}
		else {
			p.friendly = false;
			p.hostile = true;
			p.owner = Main.maxPlayers;
		}
		state.ReflectedCooldownTicks = TerrariaProjectileRules.ReflectedCooldownTicks;
		state.ReflectedTeam = shieldTeam;
		p.netUpdate = true;
		return true;
	}

	public static bool TryKill(Projectile p)
	{
		if (!Authority.Write() || !TerrariaProjectileFilter.CanDeflectOrEat(p))
			return false;
		p.Kill();
		p.netUpdate = true;
		if (Main.netMode == NetmodeID.Server && !p.active)
			NetMessage.SendData(MessageID.KillProjectile, -1, -1, null, p.identity, p.owner);
		return true;
	}

	internal static void EvaluateMeleeThorns(Player player, Player.HurtInfo info, NoitaEntity hurtSource)
	{
		if (player == null || !player.active || player.dead || info.PvP)
			return;
		bool isMeleeSource = _meleeBlowContext ||
			Damage.Current is { MeleeBite: true } or { AuthoredContact: true } ||
			(hurtSource?.Root is NpcProxy && info.DamageSource.SourceNPCIndex >= 0 && info.DamageSource.SourceProjectileLocalIndex < 0);
		if (!TerrariaProjectileRules.CanApplyThorns(Authority.Write(), Damage.NoitaBlow, isMeleeSource, info.Damage, _inThornsRetaliation))
			return;

		int thornsDamage = TerrariaProjectileRules.ComputeThornsDamage(
			info.Damage, player.thorns, player.turtleThorns, player.cactusThorns, Main.expertMode, Main.masterMode);
		if (thornsDamage <= 0)
			return;

		NPC sourceNpc = hurtSource?.Root is NpcProxy proxy && proxy.Npc is { active: true } pn
			? pn
			: ((uint)info.DamageSource.SourceNPCIndex < Main.maxNPCs ? Main.npc[info.DamageSource.SourceNPCIndex] : null);
		if (sourceNpc is not { active: true })
			return;

		bool realLifeActive = sourceNpc.realLife >= 0 && sourceNpc.realLife < Main.maxNPCs && Main.npc[sourceNpc.realLife].active;
		int headIndex = NpcControlPolicy.ResolveAggregateNpcIndex(sourceNpc.whoAmI, sourceNpc.realLife, realLifeActive);
		if ((uint)headIndex >= Main.maxNPCs)
			return;
		NPC head = Main.npc[headIndex];
		if (!head.active || head.life <= 0 || head.friendly || head.townNPC || head.CountsAsACritter || head.immortal || head.dontTakeDamage)
			return;
		if (head.ModNPC is PhysicsCreature physics && (physics.Protected || physics.HitboxProtected))
			return;

		int hitDir = head.Center.X >= player.Center.X ? 1 : -1;
		var modifiers = head.GetIncomingStrikeModifiers(DamageClass.Default, hitDir);
		int hostDefense = head.ModNPC switch {
			NoitaCreature nc => nc.HostWeaponDefense,
			PhysicsCreature pc => pc.HostWeaponDefense,
			_ => 0,
		};
		if (hostDefense > 0)
			modifiers.Defense.Base += hostDefense;
		if (TWorld.Instance?.NpcEntityIfAny(head) is { } targetProxy) {
			float mult = Damage.Multiplier(targetProxy, "melee");
			if (mult <= 0f)
				return;
			modifiers.FinalDamage *= mult;
		}
		var hit = modifiers.ToHitInfo(thornsDamage, false, 0f, false);
		head.PlayerInteraction(player.whoAmI);
		_inThornsRetaliation = true;
		try {
			int dealt = Damage.Struck(head, () => head.StrikeNPC(hit, noPlayerInteraction: true));
			Damage.SyncStrike(head, in hit, dealt);
		}
		finally {
			_inThornsRetaliation = false;
		}
	}
}
