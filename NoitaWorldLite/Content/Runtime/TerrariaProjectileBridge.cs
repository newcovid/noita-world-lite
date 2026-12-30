using System;
using System.IO;
using System.Threading;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Perks;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

/// <summary>Filters native Terraria projectiles suitable for proxy bridging and field/shield/eater interaction.</summary>
public static class TerrariaProjectileFilter
{
	public static bool IsWorldFallingBlock(Projectile p) =>
		p != null && TerrariaProjectileRules.IsWorldFallingBlock(
			TerrariaMatterCouplingProjectile.IsFallingBlockProjectile(p),
			isDirtBall: p.type == ProjectileID.DirtBall,
			isAntlionSandSpit: p.type == ProjectileID.SandBallFalling && p.ai[0] == 2f,
			isFriendly: p.friendly,
			isHostile: p.hostile);

	public static bool IsMeleeStrikeProjectile(Projectile p)
	{
		if (p == null)
			return false;
		int type = p.type;
		bool isWhip = (uint)type < (uint)ProjectileID.Sets.IsAWhip.Length && ProjectileID.Sets.IsAWhip[type];
		bool isOwnerHeldProj = p.owner >= 0 && p.owner < Main.maxPlayers &&
			Main.player[p.owner] is { active: true } owner && owner.heldProj == p.whoAmI;
		bool countsAsSummonMeleeSpeed = p.DamageType != null && p.CountsAsClass(DamageClass.SummonMeleeSpeed);
		bool countsAsMelee = p.DamageType != null && p.CountsAsClass(DamageClass.Melee);
		return TerrariaProjectileRules.IsMeleeStrike(
			isWhip: isWhip,
			countsAsSummonMeleeSpeed: countsAsSummonMeleeSpeed,
			countsAsMelee: countsAsMelee,
			isOwnerHeldProj: isOwnerHeldProj,
			usesOwnerMeleeHitCd: p.usesOwnerMeleeHitCD,
			ownerHitCheck: p.ownerHitCheck,
			tileCollide: p.tileCollide,
			aiStyle: p.aiStyle);
	}

	public static string ClassifyDamageChannel(Projectile p) =>
		IsMeleeStrikeProjectile(p) ? "melee" : "projectile";

	public static bool IsNativeCombatProjectile(Projectile p)
	{
		if (p == null || !p.active || p.damage <= 0)
			return false;
		if (p.minion || p.sentry || p.bobber || p.aiStyle == ProjAIStyleID.HeldProjectile || p.netImportant)
			return false;
		if (IsWorldFallingBlock(p))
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
		if (p.friendly && !p.hostile && IsMeleeStrikeProjectile(p))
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
	private static int _nextSpawnGeneration;
	private long _lastCooldownTickFrame = -1;
	private long _lastServerSyncFrame = -1;
	private Vector2 _lastServerSyncPos;
	private Vector2 _lastServerSyncVel;

	public override bool InstancePerEntity => true;

	public int ReflectedCooldownTicks { get; internal set; }
	public long LastFieldFrame { get; internal set; } = -1;
	public int ReflectedTeam { get; internal set; }
	public bool PolarityOverridden { get; internal set; }
	public bool OverriddenFriendly { get; internal set; }
	public bool OverriddenHostile { get; internal set; }
	public int ReflectedByPlayerSlot { get; internal set; } = -1;
	public int LastTransferredFromIdentity { get; internal set; } = -1;
	internal byte SpawnGeneration;

	private static byte AllocateSpawnGeneration()
	{
		uint raw = (uint)Interlocked.Increment(ref _nextSpawnGeneration);
		return (byte)((raw - 1u) % 255u + 1u);
	}

	public override void SetDefaults(Projectile entity) => ResetState();

	public override void OnSpawn(Projectile projectile, IEntitySource source)
	{
		ResetState();
		if (Main.netMode == NetmodeID.MultiplayerClient && projectile.owner == Main.myPlayer)
			SpawnGeneration = AllocateSpawnGeneration();
	}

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

	public override void OnHitNPC(Projectile projectile, NPC target, NPC.HitInfo hit, int damageDone)
	{
		int slot = ReflectedByPlayerSlot;
		if (slot is >= 0 and < Main.maxPlayers && Main.player[slot] is { active: true })
			target.PlayerInteraction(slot);
	}

	public override void SendExtraAI(Projectile projectile, BitWriter bitWriter, BinaryWriter binaryWriter)
	{
		bitWriter.WriteBit(PolarityOverridden);
		if (PolarityOverridden) {
			bitWriter.WriteBit(OverriddenFriendly);
			bitWriter.WriteBit(OverriddenHostile);
			binaryWriter.Write((byte)Math.Clamp(ReflectedTeam, 0, byte.MaxValue));
			binaryWriter.Write((byte)Math.Clamp(ReflectedCooldownTicks, 0, byte.MaxValue));
		}
		bool isLocalClientShot = Main.netMode == NetmodeID.MultiplayerClient && projectile.owner == Main.myPlayer;
		if (isLocalClientShot && SpawnGeneration == 0)
			SpawnGeneration = AllocateSpawnGeneration();
		bool hasSpawnGen = isLocalClientShot && SpawnGeneration != 0;
		bitWriter.WriteBit(hasSpawnGen);
		if (hasSpawnGen)
			binaryWriter.Write(SpawnGeneration);
	}

	public override void ReceiveExtraAI(Projectile projectile, BitReader bitReader, BinaryReader binaryReader)
	{
		bool overridden = bitReader.ReadBit();
		PolarityOverridden = overridden;
		if (overridden) {
			bool friendly = bitReader.ReadBit();
			bool hostile = bitReader.ReadBit();
			OverriddenFriendly = friendly;
			OverriddenHostile = hostile;
			projectile.friendly = friendly;
			projectile.hostile = hostile;
			if (friendly && !hostile)
				projectile.npcProj = false;
			ReflectedTeam = binaryReader.ReadByte();
			ReflectedCooldownTicks = binaryReader.ReadByte();
		}
		else {
			OverriddenFriendly = false;
			OverriddenHostile = false;
		}
		bool hasSpawnGen = bitReader.ReadBit();
		if (hasSpawnGen)
			SpawnGeneration = binaryReader.ReadByte();
	}

	private void ResetState()
	{
		_lastCooldownTickFrame = -1;
		_lastServerSyncFrame = -1;
		_lastServerSyncPos = Vector2.Zero;
		_lastServerSyncVel = Vector2.Zero;
		ReflectedCooldownTicks = 0;
		LastFieldFrame = -1;
		ReflectedTeam = TerrariaProjectileRules.TeamNone;
		PolarityOverridden = false;
		OverriddenFriendly = false;
		OverriddenHostile = false;
		ReflectedByPlayerSlot = -1;
		LastTransferredFromIdentity = -1;
		SpawnGeneration = 0;
	}

	internal void RecordPolarityOverride(bool friendly, bool hostile)
	{
		PolarityOverridden = true;
		OverriddenFriendly = friendly;
		OverriddenHostile = hostile;
	}

	internal void RecordServerSync(long frame, Vector2 pos, Vector2 vel)
	{
		_lastServerSyncFrame = frame;
		_lastServerSyncPos = pos;
		_lastServerSyncVel = vel;
	}

	internal bool ShouldBroadcastFieldSync(long frame, Vector2 pos, Vector2 vel, bool force)
	{
		if (force || _lastServerSyncFrame < 0 || frame < _lastServerSyncFrame) {
			RecordServerSync(frame, pos, vel);
			return true;
		}
		bool velocityChanged = Vector2.DistanceSquared(vel, _lastServerSyncVel) > 0.04f;
		bool positionChanged = Vector2.DistanceSquared(pos, _lastServerSyncPos) > 4f;
		if (!velocityChanged && !positionChanged)
			return false;
		if (frame - _lastServerSyncFrame < 3)
			return false;
		RecordServerSync(frame, pos, vel);
		return true;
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
	private static readonly object TransferredLock = new();
	private static readonly TransferredProjectileSuppression TransferredSuppression = new();
	private static int _transferredSuppressionCount;

	internal static void ClearTransferredSuppression()
	{
		lock (TransferredLock) {
			TransferredSuppression.Clear();
			Volatile.Write(ref _transferredSuppressionCount, 0);
		}
	}

	private static void RecordTransferredSuppression(int oldOwner, int oldIdentity, int projectileType, byte spawnGeneration)
	{
		if (oldOwner is < 0 or >= Main.maxPlayers || oldIdentity < 0 || projectileType <= 0)
			return;
		lock (TransferredLock) {
			TransferredSuppression.Record(oldOwner, oldIdentity, projectileType, Main.GameUpdateCount, spawnGeneration);
			Volatile.Write(ref _transferredSuppressionCount, TransferredSuppression.Count);
		}
	}

	internal static bool ShouldSuppressClientSyncProjectile(MessageBuffer buffer, int start, int length)
	{
		if (Volatile.Read(ref _transferredSuppressionCount) == 0 || length < 22 ||
			start < 0 || start + 22 > buffer.readBuffer.Length ||
			buffer.readBuffer[start] != MessageID.SyncProjectile)
			return false;
		int sender = buffer.whoAmI;
		if ((uint)sender >= (uint)Main.maxPlayers)
			return false;
		short identity = BitConverter.ToInt16(buffer.readBuffer, start + 1);
		short projectileType = BitConverter.ToInt16(buffer.readBuffer, start + 20);
		if (identity < 0 || projectileType <= 0)
			return false;
		lock (TransferredLock) {
			bool suppress = TransferredSuppression.ShouldSuppress(sender, identity, projectileType, Main.GameUpdateCount);
			Volatile.Write(ref _transferredSuppressionCount, TransferredSuppression.Count);
			return suppress;
		}
	}

	internal static void AcknowledgeTransferredSuppression(int ownerSlot, short oldIdentity, short projectileType, byte expectedSpawnGeneration)
	{
		if (Volatile.Read(ref _transferredSuppressionCount) == 0 ||
			ownerSlot is < 0 or >= Main.maxPlayers || oldIdentity < 0 || projectileType <= ProjectileID.None)
			return;
		lock (TransferredLock) {
			TransferredSuppression.Remove(ownerSlot, oldIdentity, projectileType, expectedSpawnGeneration);
			Volatile.Write(ref _transferredSuppressionCount, TransferredSuppression.Count);
		}
	}

	internal static void AcknowledgeClientKillProjectile(int ownerSlot, short identity)
	{
		if (Volatile.Read(ref _transferredSuppressionCount) == 0 ||
			ownerSlot is < 0 or >= Main.maxPlayers || identity < 0)
			return;
		lock (TransferredLock) {
			TransferredSuppression.Remove(ownerSlot, identity);
			Volatile.Write(ref _transferredSuppressionCount, TransferredSuppression.Count);
		}
	}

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
		SyncHostMutationIfNeeded(p, (long)Main.GameUpdateCount);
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
		SyncHostMutationIfNeeded(p, (long)Main.GameUpdateCount);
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
		SyncHostMutationIfNeeded(p, (long)Main.GameUpdateCount);
		return true;
	}

	public static bool TrySetPosition(Projectile p, float noitaX, float noitaY)
	{
		if (!Authority.Write() || !TerrariaProjectileFilter.CanDeflectOrEat(p) ||
			!float.IsFinite(noitaX) || !float.IsFinite(noitaY))
			return false;
		p.Center = NoitaScale.ToWorld(noitaX, noitaY);
		p.netUpdate = true;
		SyncHostMutationIfNeeded(p, (long)Main.GameUpdateCount);
		return true;
	}

	public static bool TrySetLifetime(Projectile p, int noitaFrames)
	{
		if (!Authority.Write() || !TerrariaProjectileFilter.CanDeflectOrEat(p))
			return false;
		p.timeLeft = Math.Max(1, noitaFrames * (p.extraUpdates + 1));
		p.netUpdate = true;
		SyncHostMutationIfNeeded(p, (long)Main.GameUpdateCount, syncTimeLeft: true, force: true);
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
		int oldOwner = p.owner;
		int oldIdentity = p.identity;
		p.friendly = false;
		p.hostile = true;
		state.ReflectedByPlayerSlot = -1;
		state.RecordPolarityOverride(friendly: false, hostile: true);
		state.ReflectedCooldownTicks = TerrariaProjectileRules.ReflectedCooldownTicks;
		state.ReflectedTeam = TerrariaProjectileRules.TeamEnemy;
		if (Main.netMode == NetmodeID.Server) {
			bool transferred = TransferOwnershipToServer(p, state, out oldOwner, out oldIdentity);
			state.RecordServerSync((long)Main.GameUpdateCount, p.position, p.velocity);
			PublishTransferredOrUpdated(p, transferred, oldOwner, oldIdentity, syncPolarity: true, syncDamage: false, syncTimeLeft: false, syncReflection: true, state);
			p.netUpdate = !transferred;
		}
		else {
			p.netUpdate = true;
		}
		return true;
	}

	public static bool TryReflect(Projectile p, Player owner, Vector2 shieldCenterWorld, float jitterRadians = 0f,
		int shieldTeam = TerrariaProjectileRules.TeamPlayer, Vector2? exitWorldCenter = null)
	{
		if (!Authority.Write() || !TerrariaProjectileState.CanReflect(p, shieldTeam))
			return false;
		if (!TerrariaProjectileRules.ShouldDeflect(p.friendly, p.hostile, shieldTeam == TerrariaProjectileRules.TeamEnemy))
			return false;
		if (!TerrariaProjectileState.TryGet(p, out var state))
			return false;

		int oldOwner = p.owner;
		int oldIdentity = p.identity;
		bool transferred = false;
		Vector2 normal = p.Center - shieldCenterWorld;
		if (normal != Vector2.Zero && jitterRadians != 0f && float.IsFinite(jitterRadians)) {
			var (sin, cos) = MathF.SinCos(jitterRadians);
			normal = new Vector2(normal.X * cos - normal.Y * sin, normal.X * sin + normal.Y * cos);
		}
		var (vx, vy) = TerrariaProjectileRules.ReflectVelocity(p.velocity.X, p.velocity.Y, normal.X, normal.Y);
		p.velocity = new Vector2(vx, vy);
		if (exitWorldCenter is { } exit && float.IsFinite(exit.X) && float.IsFinite(exit.Y))
			p.Center = exit;
		p.damage = TerrariaProjectileRules.ScaleReflectedDamage(p.damage);
		if (shieldTeam == TerrariaProjectileRules.TeamPlayer) {
			p.hostile = false;
			p.friendly = true;
			p.npcProj = false;
			state.ReflectedByPlayerSlot = owner is { active: true } ? owner.whoAmI : -1;
			if (Main.netMode == NetmodeID.Server)
				transferred = TransferOwnershipToServer(p, state, out oldOwner, out oldIdentity);
			else if (owner is { active: true })
				p.owner = owner.whoAmI;
		}
		else {
			p.friendly = false;
			p.hostile = true;
			state.ReflectedByPlayerSlot = -1;
			if (Main.netMode == NetmodeID.Server)
				transferred = TransferOwnershipToServer(p, state, out oldOwner, out oldIdentity);
			else
				p.owner = Main.maxPlayers;
		}
		state.RecordPolarityOverride(p.friendly, p.hostile);
		state.ReflectedCooldownTicks = TerrariaProjectileRules.ReflectedCooldownTicks;
		state.ReflectedTeam = shieldTeam;
		if (Main.netMode == NetmodeID.Server) {
			state.RecordServerSync((long)Main.GameUpdateCount, p.position, p.velocity);
			PublishTransferredOrUpdated(p, transferred, oldOwner, oldIdentity, syncPolarity: true, syncDamage: true, syncTimeLeft: false, syncReflection: true, state);
			p.netUpdate = !transferred;
		}
		else {
			p.netUpdate = true;
		}
		return true;
	}

	private static void PublishTransferredOrUpdated(Projectile p, bool transferred, int oldOwner, int oldIdentity,
		bool syncPolarity, bool syncDamage, bool syncTimeLeft, bool syncReflection, TerrariaProjectileState state)
	{
		if (transferred) {
			// Only non-owner clients receive vanilla KillProjectile; the original shooter retires its own slot
			// upon receiving the directed Urgent HostProjectileSync with ExpectedSpawnGeneration and immediately
			// returns HostProjectileTransferAck so rapid-fire slot reuse is never suppressed or mis-killed.
			NetMessage.SendData(MessageID.KillProjectile, -1, ignoreClient: oldOwner, null, oldIdentity, oldOwner);
			NetMessage.SendData(MessageID.SyncProjectile, -1, -1, null, p.whoAmI);
			bool sentToOwner = NetworkSession.Peers.TryGetValue(oldOwner, out NetworkPeer ownerPeer) &&
				ownerPeer is { Guard.Ready: true } &&
				SendHostSyncToPeer(ownerPeer, p, oldOwner, oldIdentity, state?.SpawnGeneration ?? 0,
					syncPolarity, syncDamage, syncTimeLeft, syncReflection, state);
			if (!sentToOwner && oldOwner is >= 0 and < Main.maxPlayers)
				NetMessage.SendData(MessageID.KillProjectile, oldOwner, -1, null, oldIdentity, oldOwner);
			return;
		}
		BroadcastHostSync(p, oldOwner, oldIdentity, expectedSpawnGeneration: 0,
			syncPolarity, syncDamage, syncTimeLeft, syncReflection, state);
	}

	private static void SyncHostMutationIfNeeded(Projectile p, long frame, bool syncTimeLeft = false, bool force = false)
	{
		if (Main.netMode != NetmodeID.Server)
			return;
		if (!syncTimeLeft && p.owner == Main.maxPlayers)
			return;
		TerrariaProjectileState.TryGet(p, out var state);
		if (state != null && !state.ShouldBroadcastFieldSync(frame, p.position, p.velocity, force))
			return;
		BroadcastHostSync(p, p.owner, p.identity, expectedSpawnGeneration: 0,
			syncPolarity: false, syncDamage: false, syncTimeLeft: syncTimeLeft, syncReflection: false, state);
	}

	private static bool TransferOwnershipToServer(Projectile p, TerrariaProjectileState state, out int oldOwner, out int oldIdentity)
	{
		oldOwner = p.owner;
		oldIdentity = p.identity;
		if (oldOwner == Main.maxPlayers)
			return false;
		int newIdentity = FindAvailableServerIdentity(p);
		ClearProjectileIdentityEntry(p, oldOwner, oldIdentity);
		// Projectile.GetByUUID always returns -1 for owner >= 255; clear projUUID so we never overwrite another server slot.
		p.projUUID = -1;
		UpdateProjectileIdentityTable(p, oldOwner, oldIdentity, Main.maxPlayers, newIdentity);
		p.owner = Main.maxPlayers;
		p.identity = newIdentity;
		if (state != null)
			state.LastTransferredFromIdentity = oldIdentity;
		RecordTransferredSuppression(oldOwner, oldIdentity, p.type, state?.SpawnGeneration ?? 0);
		return true;
	}

	private static int FindAvailableServerIdentity(Projectile self)
	{
		int preferred = self.whoAmI;
		if ((uint)preferred < (uint)Main.maxProjectiles && !IsIdentityInUse(Main.maxPlayers, preferred, self))
			return preferred;
		if ((uint)self.identity < (uint)Main.maxProjectiles && !IsIdentityInUse(Main.maxPlayers, self.identity, self))
			return self.identity;
		for (int id = 0; id < Main.maxProjectiles; id++) {
			if (!IsIdentityInUse(Main.maxPlayers, id, self))
				return id;
		}
		return Math.Clamp(self.identity, 0, Main.maxProjectiles - 1);
	}

	private static bool IsIdentityInUse(int owner, int identity, Projectile exclude)
	{
		for (int i = 0; i < Main.maxProjectiles; i++) {
			Projectile other = Main.projectile[i];
			if (other != null && other.active && !ReferenceEquals(other, exclude) &&
				other.owner == owner && other.identity == identity)
				return true;
		}
		return false;
	}

	private static void ClearProjectileIdentityEntry(Projectile p, int owner, int identity)
	{
		if (Main.projectileIdentity == null)
			return;
		int ownerDim = Main.projectileIdentity.GetLength(0);
		int idDim = Main.projectileIdentity.GetLength(1);
		if (owner >= 0 && owner < ownerDim && identity >= 0 && identity < idDim &&
			Main.projectileIdentity[owner, identity] == p.whoAmI)
			Main.projectileIdentity[owner, identity] = -1;
		if (owner >= 0 && owner < ownerDim && p.projUUID >= 0 && p.projUUID < idDim &&
			Main.projectileIdentity[owner, p.projUUID] == p.whoAmI)
			Main.projectileIdentity[owner, p.projUUID] = -1;
	}

	private static void UpdateProjectileIdentityTable(Projectile p, int oldOwner, int oldIdentity, int newOwner, int newIdentity)
	{
		ClearProjectileIdentityEntry(p, oldOwner, oldIdentity);
		if (Main.projectileIdentity == null)
			return;
		int ownerDim = Main.projectileIdentity.GetLength(0);
		int idDim = Main.projectileIdentity.GetLength(1);
		if (newOwner >= 0 && newOwner < ownerDim && newIdentity >= 0 && newIdentity < idDim)
			Main.projectileIdentity[newOwner, newIdentity] = p.whoAmI;
		if (newOwner >= 0 && newOwner < ownerDim && p.projUUID >= 0 && p.projUUID < idDim)
			Main.projectileIdentity[newOwner, p.projUUID] = p.whoAmI;
	}

	private static bool TryBuildHostSyncPacket(Projectile p, int oldOwner, int oldIdentity, byte expectedSpawnGeneration,
		bool syncPolarity, bool syncDamage, bool syncTimeLeft, bool syncReflection, TerrariaProjectileState state,
		out HostProjectileSyncPacket msg)
	{
		msg = default;
		if (p.type <= ProjectileID.None || p.type > short.MaxValue)
			return false;
		if (oldOwner is < 0 or > HostProjectileSyncPacket.MaxOwner ||
			oldIdentity is < 0 or >= HostProjectileSyncPacket.MaxIdentity ||
			p.owner is < 0 or > HostProjectileSyncPacket.MaxOwner ||
			p.identity is < 0 or >= HostProjectileSyncPacket.MaxIdentity)
			return false;
		if (!float.IsFinite(p.position.X) || !float.IsFinite(p.position.Y) ||
			!float.IsFinite(p.velocity.X) || !float.IsFinite(p.velocity.Y))
			return false;
		if (MathF.Abs(p.position.X) > HostProjectileSyncPacket.MaxCoordinate ||
			MathF.Abs(p.position.Y) > HostProjectileSyncPacket.MaxCoordinate)
			return false;
		float clampedVelX = Math.Clamp(p.velocity.X, -HostProjectileSyncPacket.MaxVelocityComponent, HostProjectileSyncPacket.MaxVelocityComponent);
		float clampedVelY = Math.Clamp(p.velocity.Y, -HostProjectileSyncPacket.MaxVelocityComponent, HostProjectileSyncPacket.MaxVelocityComponent);
		byte flags = 0;
		if (p.friendly) flags |= HostProjectileSyncPacket.FlagFriendly;
		if (p.hostile) flags |= HostProjectileSyncPacket.FlagHostile;
		if (syncPolarity) flags |= HostProjectileSyncPacket.FlagPolarityOverridden;
		if (syncDamage) flags |= HostProjectileSyncPacket.FlagSyncDamage;
		if (syncTimeLeft) flags |= HostProjectileSyncPacket.FlagSyncTimeLeft;
		if (syncReflection) flags |= HostProjectileSyncPacket.FlagSyncReflection;
		msg = new HostProjectileSyncPacket(
			(short)oldIdentity,
			(byte)oldOwner,
			(short)p.identity,
			(byte)p.owner,
			(short)p.type,
			expectedSpawnGeneration,
			p.position.X,
			p.position.Y,
			clampedVelX,
			clampedVelY,
			Math.Max(0, p.damage),
			Math.Max(0, p.timeLeft),
			flags,
			(byte)Math.Clamp(state?.ReflectedTeam ?? TerrariaProjectileRules.TeamNone, 0, byte.MaxValue),
			(byte)Math.Clamp(state?.ReflectedCooldownTicks ?? 0, 0, byte.MaxValue));
		return true;
	}

	private static bool SendHostSyncToPeer(NetworkPeer peer, Projectile p, int oldOwner, int oldIdentity, byte expectedSpawnGeneration,
		bool syncPolarity, bool syncDamage, bool syncTimeLeft, bool syncReflection, TerrariaProjectileState state)
	{
		if (Main.netMode != NetmodeID.Server || peer is not { Guard.Ready: true })
			return false;
		if (!TryBuildHostSyncPacket(p, oldOwner, oldIdentity, expectedSpawnGeneration,
			syncPolarity, syncDamage, syncTimeLeft, syncReflection, state, out HostProjectileSyncPacket msg))
			return false;
		NetworkSession.Send(peer, PacketKind.HostProjectileSync, msg.Write);
		return true;
	}

	private static void BroadcastHostSync(Projectile p, int oldOwner, int oldIdentity, byte expectedSpawnGeneration,
		bool syncPolarity, bool syncDamage, bool syncTimeLeft, bool syncReflection, TerrariaProjectileState state)
	{
		if (Main.netMode != NetmodeID.Server || NetworkSession.Peers.Count == 0)
			return;
		if (!TryBuildHostSyncPacket(p, oldOwner, oldIdentity, expectedSpawnGeneration,
			syncPolarity, syncDamage, syncTimeLeft, syncReflection, state, out HostProjectileSyncPacket msg))
			return;
		foreach (NetworkPeer peer in NetworkSession.Peers.Values) {
			if (peer is { Guard.Ready: true })
				NetworkSession.Send(peer, PacketKind.HostProjectileSync, msg.Write);
		}
	}

	private static Projectile FindProjectileByIdentity(int owner, int identity, int expectedType)
	{
		for (int i = 0; i < Main.maxProjectiles; i++) {
			Projectile p = Main.projectile[i];
			if (p != null && p.active && p.owner == owner && p.identity == identity && p.type == expectedType)
				return p;
		}
		return null;
	}

	internal static void ReceiveHostSync(BinaryReader reader)
	{
		HostProjectileSyncPacket msg = HostProjectileSyncPacket.Read(reader);
		if (Main.netMode != NetmodeID.MultiplayerClient || Main.gameMenu)
			return;
		bool ownershipChanged = msg.OldOwner != msg.NewOwner || msg.OldIdentity != msg.NewIdentity;
		bool isTransferredFromLocal = ownershipChanged && msg.OldOwner == Main.myPlayer;
		Projectile oldTarget = FindProjectileByIdentity(msg.OldOwner, msg.OldIdentity, msg.ProjectileType);
		if (oldTarget != null && isTransferredFromLocal && msg.ExpectedSpawnGeneration != 0 &&
			(!TerrariaProjectileState.TryGet(oldTarget, out var oldState) || oldState.SpawnGeneration != msg.ExpectedSpawnGeneration)) {
			// The old local slot already expired during RTT and was reused by a newer shot; never touch the new shot.
			oldTarget = null;
		}
		Projectile newTarget = ownershipChanged ? FindProjectileByIdentity(msg.NewOwner, msg.NewIdentity, msg.ProjectileType) : null;
		Projectile target;
		bool newTargetAlreadySpawned;
		if (ownershipChanged) {
			if (oldTarget != null && !ReferenceEquals(oldTarget, newTarget)) {
				// Retire the stale pre-transfer slot even when newTarget has already died on the server/client;
				// never migrate oldTarget into (NewOwner, NewIdentity) or resurrect an already-dead reflected shot.
				ClearProjectileIdentityEntry(oldTarget, oldTarget.owner, oldTarget.identity);
				oldTarget.active = false;
			}
			target = newTarget;
			newTargetAlreadySpawned = newTarget != null;
		}
		else {
			target = oldTarget;
			newTargetAlreadySpawned = false;
		}
		if (target != null) {
			Vector2 msgPos = new(msg.PosX, msg.PosY);
			Vector2 msgVel = new(msg.VelX, msg.VelY);
			bool alreadyAdvanced = newTargetAlreadySpawned &&
				Vector2.DistanceSquared(target.position, msgPos) > 0.25f &&
				Vector2.Dot(target.position - msgPos, msgVel) > 0f;
			if (!alreadyAdvanced) {
				target.position = msgPos;
				target.velocity = msgVel;
			}
			if ((msg.Flags & HostProjectileSyncPacket.FlagPolarityOverridden) != 0) {
				bool friendly = (msg.Flags & HostProjectileSyncPacket.FlagFriendly) != 0;
				bool hostile = (msg.Flags & HostProjectileSyncPacket.FlagHostile) != 0;
				target.friendly = friendly;
				target.hostile = hostile;
				if (friendly && !hostile)
					target.npcProj = false;
				if (TerrariaProjectileState.TryGet(target, out var polarityState))
					polarityState.RecordPolarityOverride(friendly, hostile);
			}
			if ((msg.Flags & HostProjectileSyncPacket.FlagSyncDamage) != 0)
				target.damage = msg.Damage;
			if ((msg.Flags & HostProjectileSyncPacket.FlagSyncTimeLeft) != 0)
				target.timeLeft = msg.TimeLeft;
			if ((msg.Flags & HostProjectileSyncPacket.FlagSyncReflection) != 0 &&
				TerrariaProjectileState.TryGet(target, out var reflectedState)) {
				reflectedState.ReflectedTeam = msg.ReflectedTeam;
				reflectedState.ReflectedCooldownTicks = msg.ReflectedCooldown;
			}
		}
		if (isTransferredFromLocal && NetworkSession.Ready && NetworkSession.Client is { } client) {
			var ack = new HostProjectileTransferAckPacket(msg.OldIdentity, msg.ProjectileType, msg.ExpectedSpawnGeneration);
			NetworkSession.Send(client, PacketKind.HostProjectileTransferAck, ack.Write);
		}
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
