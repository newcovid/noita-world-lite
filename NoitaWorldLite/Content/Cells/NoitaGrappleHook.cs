using System;
using System.IO;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.Audio;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Cells;

/// <summary>
/// Enables Terraria grappling hooks (<see cref="ProjAIStyleID.Hook"/>) — vanilla and modded — to latch onto
/// Noita matter cells (solids and grappleable powders matching <see cref="LooseFooting.Holds(CellWorld, int, int)"/>)
/// and Noita rigid bodies (dynamic and static) while preserving full vanilla hook lifecycle, multi-hook limits,
/// special hook mechanics (Dual, Web Slinger, Anti-Gravity, Static, Squirrel, Queen Slime, Track Hook exclusion),
/// and multiplayer synchronization.
/// </summary>
public sealed class NoitaGrappleHook : GlobalProjectile
{
	private const uint RemoteAnchorGraceTicks = 15;
	private const uint BodySyncIntervalTicks = 6;

	public override bool InstancePerEntity => true;

	private GrappleAnchorKind _anchorKind;
	private int _cellX, _cellY;
	private Body _body;
	private int _entityId, _ownerBodyId, _partIndex;
	private float _localX, _localY;
	private bool _hasPrevCenter;
	private Vector2 _prevCenter;
	private bool _holdValidThisTick;
	private uint _lastTugFrame = uint.MaxValue;
	private uint _lastBodySyncFrame;
	private uint _remoteGraceUntil;

	/// <summary>Current Noita anchor kind for this grappling hook (diagnostics and test assertions).</summary>
	internal GrappleAnchorKind AnchorKind => _anchorKind;
	internal (int X, int Y) AnchoredCell => (_cellX, _cellY);
	internal int AnchoredEntityId => _entityId;

	public override bool AppliesToEntity(Projectile projectile, bool lateInstantiation) =>
		lateInstantiation && projectile.aiStyle == ProjAIStyleID.Hook;

	public override void Load()
	{
		On_Projectile.AI_007_GrapplingHooks += HandleGrapplingHook;
		On_Projectile.AI_007_GrapplingHooks_CanTileBeLatchedOnTo += CanTileBeLatchedOnTo;
	}

	public override void Unload()
	{
		On_Projectile.AI_007_GrapplingHooks -= HandleGrapplingHook;
		On_Projectile.AI_007_GrapplingHooks_CanTileBeLatchedOnTo -= CanTileBeLatchedOnTo;
	}

	public override void OnSpawn(Projectile projectile, IEntitySource source)
	{
		ClearAnchor();
		_hasPrevCenter = false;
	}

	public override void OnKill(Projectile projectile, int timeLeft)
	{
		ClearAnchor();
		_hasPrevCenter = false;
	}

	public override void SendExtraAI(Projectile projectile, BitWriter bitWriter, BinaryWriter binaryWriter)
	{
		bool anchored = projectile.ai[0] == 2f && _anchorKind != GrappleAnchorKind.None;
		bitWriter.WriteBit(anchored);
		if (!anchored)
			return;
		bool rigid = _anchorKind == GrappleAnchorKind.RigidBody;
		bitWriter.WriteBit(rigid);
		if (!rigid) {
			binaryWriter.Write(_cellX);
			binaryWriter.Write(_cellY);
		}
		else {
			binaryWriter.Write(_entityId);
			binaryWriter.Write(_partIndex);
			binaryWriter.Write(_localX);
			binaryWriter.Write(_localY);
		}
	}

	public override void ReceiveExtraAI(Projectile projectile, BitReader bitReader, BinaryReader binaryReader)
	{
		bool anchored = bitReader.ReadBit();
		if (!anchored) {
			if (projectile.ai[0] != 2f || _anchorKind != GrappleAnchorKind.None)
				ClearAnchor();
			return;
		}
		bool rigid = bitReader.ReadBit();
		if (!rigid) {
			int cellX = binaryReader.ReadInt32();
			int cellY = binaryReader.ReadInt32();
			_anchorKind = GrappleAnchorKind.Matter;
			_cellX = cellX;
			_cellY = cellY;
			_body = null;
			_entityId = _ownerBodyId = 0;
			_partIndex = -1;
			_remoteGraceUntil = Main.GameUpdateCount + RemoteAnchorGraceTicks;
		}
		else {
			int entityId = binaryReader.ReadInt32();
			int partIndex = binaryReader.ReadInt32();
			float localX = binaryReader.ReadSingle();
			float localY = binaryReader.ReadSingle();
			if (!float.IsFinite(localX) || !float.IsFinite(localY) ||
				MathF.Abs(localX) > 1e5f || MathF.Abs(localY) > 1e5f) {
				ClearAnchor();
				return;
			}
			if (_anchorKind != GrappleAnchorKind.RigidBody || _entityId != entityId || _partIndex != partIndex)
				_body = null;
			_anchorKind = GrappleAnchorKind.RigidBody;
			_entityId = entityId;
			_ownerBodyId = 0;
			_partIndex = partIndex;
			_localX = localX;
			_localY = localY;
			_remoteGraceUntil = Main.GameUpdateCount + RemoteAnchorGraceTicks;
		}
	}

	private void ClearAnchor()
	{
		_anchorKind = GrappleAnchorKind.None;
		_cellX = _cellY = 0;
		_body = null;
		_entityId = _ownerBodyId = 0;
		_partIndex = -1;
		_localX = _localY = 0f;
		_holdValidThisTick = false;
		_remoteGraceUntil = 0;
	}

	private static bool CanTileBeLatchedOnTo(On_Projectile.orig_AI_007_GrapplingHooks_CanTileBeLatchedOnTo orig,
		Projectile self, int x, int y)
	{
		if (self.ai[0] == 2f && self.TryGetGlobalProjectile<NoitaGrappleHook>(out var hook) && hook._holdValidThisTick)
			return true;
		return orig(self, x, y);
	}

	private static void HandleGrapplingHook(On_Projectile.orig_AI_007_GrapplingHooks orig, Projectile self)
	{
		if (!self.active || self.owner < 0 || self.owner >= Main.maxPlayers ||
			!self.TryGetGlobalProjectile<NoitaGrappleHook>(out var hook)) {
			orig(self);
			return;
		}

		// Track Hook (403) only latches onto minecart tracks; never divert it to Noita matter or rigid bodies.
		if (self.type == ProjectileID.TrackHook) {
			if (hook._anchorKind != GrappleAnchorKind.None)
				hook.ClearAnchor();
			orig(self);
			return;
		}

		float stateBefore = self.ai[0];
		Vector2 velocityBefore = self.velocity;

		if (stateBefore == 2f && hook._anchorKind != GrappleAnchorKind.None) {
			hook.PrepareLatchedTick(self);
			try {
				orig(self);
			}
			finally {
				hook._holdValidThisTick = false;
			}
			if (!self.active || self.ai[0] != 2f) {
				bool hadAnchor = hook._anchorKind != GrappleAnchorKind.None;
				hook.ClearAnchor();
				if (hadAnchor && self.active && Main.myPlayer == self.owner)
					self.netUpdate = true;
			}
			hook._prevCenter = self.Center;
			hook._hasPrevCenter = true;
			return;
		}

		if (stateBefore != 2f && hook._anchorKind != GrappleAnchorKind.None)
			hook.ClearAnchor();

		orig(self);

		// Vanilla already latched onto a Terraria tile, or killed the hook, or this peer is not the owner.
		if (!self.active || self.ai[0] == 2f || stateBefore != 0f || Main.myPlayer != self.owner) {
			hook._prevCenter = self.Center;
			hook._hasPrevCenter = true;
			return;
		}

		Vector2 fromWorld = hook._hasPrevCenter ? hook._prevCenter : self.Center;
		Vector2 toWorld = self.Center;
		hook.TryLatchNoita(self, fromWorld, toWorld, velocityBefore);
		hook._prevCenter = self.Center;
		hook._hasPrevCenter = true;
	}

	// ---- Latched hold & body tracking (ai[0] == 2f) --------------------------------------------------------------------

	private void PrepareLatchedTick(Projectile self)
	{
		bool isOwner = Main.myPlayer == self.owner;
		bool inGrace = !isOwner && Main.GameUpdateCount <= _remoteGraceUntil;

		if (_anchorKind == GrappleAnchorKind.Matter) {
			if (CheckMatterHold(isOwner, inGrace)) {
				_holdValidThisTick = true;
				return;
			}
			// Matter disappeared: check if it crystallized into a solid Terraria tile at the anchor.
			if (HasVanillaTileSupport(self)) {
				ClearAnchor();
				return;
			}
			// Otherwise release cleanly immediately (on owner or confirmed-gone non-owner).
			self.ai[0] = 1f;
			ClearAnchor();
			if (isOwner)
				self.netUpdate = true;
			return;
		}

		if (_anchorKind == GrappleAnchorKind.RigidBody) {
			if (TryFollowRigidAnchor(self, isOwner, inGrace, out Vector2 nextCenter, out Body authoritativeBody)) {
				Vector2 oldCenter = self.Center;
				if (InSafeWorldBounds(nextCenter)) {
					self.Center = nextCenter;
					self.velocity = Vector2.Zero;
					_holdValidThisTick = true;
					if (Main.netMode != NetmodeID.MultiplayerClient && authoritativeBody != null)
						ApplyTugToDynamicBody(self, authoritativeBody, nextCenter);
					if (isOwner && Main.netMode == NetmodeID.MultiplayerClient &&
						Vector2.DistanceSquared(oldCenter, nextCenter) > 4f &&
						unchecked(Main.GameUpdateCount - _lastBodySyncFrame) >= BodySyncIntervalTicks) {
						_lastBodySyncFrame = Main.GameUpdateCount;
						self.netUpdate = true;
					}
					return;
				}
			}
			// Rigid body was destroyed, unloaded, left world bounds, or its anchored pixels were cut away: release.
			self.ai[0] = 1f;
			ClearAnchor();
			if (isOwner)
				self.netUpdate = true;
		}
	}

	private bool CheckMatterHold(bool isOwner, bool inGrace)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient) {
			CellWorld display = ClientMatter.World;
			Func<int, int, CellWorld> viewAt = isOwner && TerrainPrediction.PlayerMatterAt != null
				? TerrainPrediction.PlayerCellWorld
				: null;
			if (display != null && GrappleSupport.HasMatterAnchorSupport(display, _cellX, _cellY, viewAt))
				return true;
			if (!isOwner) {
				// Do not prematurely unlatch a remote player's hook if this observer hasn't streamed the chunk yet.
				if (inGrace || !IsClientMatterChunkKnown(_cellX, _cellY))
					return true;
			}
			return false;
		}

		CellWorld official = MatterSystem.World;
		if (official != null && GrappleSupport.HasMatterAnchorSupport(official, _cellX, _cellY))
			return true;
		return inGrace;
	}

	private bool TryFollowRigidAnchor(Projectile self, bool isOwner, bool inGrace, out Vector2 worldCenter, out Body authoritativeBody)
	{
		worldCenter = self.Center;
		authoritativeBody = null;

		if (Main.netMode != NetmodeID.MultiplayerClient) {
			PhysicsWorld pw = PhysicsSystem.World;
			if (pw == null)
				return inGrace;
			Body target = ResolveOfficialBody(pw, self.Center);
			if (target != null && GrappleSupport.TryFollowPhysicsBody(pw, target, _localX, _localY,
				IsEligibleOfficialBody, out float wx, out float wy, HasIntactOfficialBodyMask)) {
				_body = target;
				authoritativeBody = target;
				worldCenter = new Vector2(wx, wy);
				return true;
			}
			return inGrace && _entityId == 0;
		}

		// MP Client: prefer OwnerBodies while locally claimed by cast prediction, else EntityReplica.
		if (isOwner && OwnerCastRuntime.World?.Bodies is { } ownerBodies) {
			if (ownerBodies.TryFollowGrappleBody(ref _body, _ownerBodyId, _entityId, _localX, _localY,
				out Vector2 localWorld, out bool claimedLocally)) {
				worldCenter = localWorld;
				return true;
			}
			if (claimedLocally)
				return false;
		}

		if (EntityReplica.TryFollowGrapplePart(_entityId, _partIndex, _localX, _localY, out Vector2 replicaWorld, out bool entityPresent)) {
			worldCenter = replicaWorld;
			return true;
		}

		if (!isOwner && (!entityPresent || inGrace))
			return true;
		return false;
	}

	private Body ResolveOfficialBody(PhysicsWorld pw, Vector2 hintCenter)
	{
		if (_body != null && pw.Owns(_body) && IsEligibleOfficialBody(_body))
			return _body;
		if (_entityId == 0 || TWorld.Instance?.Get(_entityId) is not { Alive: true } entity)
			return null;

		Body best = null;
		float bestDistSq = float.PositiveInfinity;
		var owned = pw.OwnedBodies;
		for (int i = 0; i < owned.Count; i++) {
			Body candidate = owned[i];
			if (!ReferenceEquals(BodyDamage.OwnerOf(candidate), entity) || !IsEligibleOfficialBody(candidate))
				continue;
			GrapplePose pose = GrappleSupport.BodyPose(candidate);
			if (!pose.Valid)
				continue;
			var (wx, wy) = pose.ToWorldPoint(_localX, _localY);
			float dx = wx - hintCenter.X, dy = wy - hintCenter.Y;
			float distSq = dx * dx + dy * dy;
			if (distSq < bestDistSq) {
				bestDistSq = distSq;
				best = candidate;
			}
		}
		return best;
	}

	// ---- Outward flight latching (ai[0] == 0f -> 2f) -------------------------------------------------------------------

	private void TryLatchNoita(Projectile self, Vector2 fromWorld, Vector2 toWorld, Vector2 flightVelocity)
	{
		Player player = Main.player[self.owner];

		// 1. Query matter cells.
		bool matterHit = false;
		GrappleMatterHit matter = default;
		if (Main.netMode == NetmodeID.MultiplayerClient) {
			if (ClientMatter.World is { } display) {
				Func<int, int, CellWorld> viewAt = TerrainPrediction.PlayerMatterAt != null
					? TerrainPrediction.PlayerCellWorld
					: null;
				matterHit = GrappleSupport.TryFindMatterLatch(display, fromWorld.X, fromWorld.Y, toWorld.X, toWorld.Y, out matter, viewAt);
			}
		}
		else if (MatterSystem.World is { } official) {
			matterHit = GrappleSupport.TryFindMatterLatch(official, fromWorld.X, fromWorld.Y, toWorld.X, toWorld.Y, out matter);
		}

		// 2. Query rigid bodies (dynamic & static).
		bool bodyHit = false;
		Vector2 bodyAnchorWorld = default;
		float bodyDistSq = float.PositiveInfinity;
		Body hitBody = null;
		int hitEntityId = 0, hitOwnerBodyId = 0, hitPartIndex = -1;
		float hitLocalX = 0f, hitLocalY = 0f;
		ushort hitBodyMaterial = 0;

		if (Main.netMode != NetmodeID.MultiplayerClient) {
			if (PhysicsSystem.World is { OwnedBodies.Count: > 0 } pw &&
				GrappleSupport.TryFindPhysicsBodyLatch(pw, fromWorld.X, fromWorld.Y, toWorld.X, toWorld.Y,
					IsEligibleOfficialBody, out var hit)) {
				bodyHit = true;
				hitBody = hit.Body;
				bodyAnchorWorld = new Vector2(hit.AnchorWorldX, hit.AnchorWorldY);
				bodyDistSq = hit.DistanceSquared;
				hitEntityId = BodyDamage.OwnerOf(hitBody)?.Id ?? 0;
				hitLocalX = hit.LocalOffsetX;
				hitLocalY = hit.LocalOffsetY;
				hitBodyMaterial = MaterialOfOfficialBody(hitBody, bodyAnchorWorld);
			}
		}
		else {
			OwnerBodies ownerBodies = OwnerCastRuntime.World?.Bodies;
			if (ownerBodies != null && ownerBodies.TryFindGrappleBody(fromWorld, toWorld,
				out int reg, out int bid, out Body predBody, out var predHit)) {
				bodyHit = true;
				hitBody = predBody;
				hitEntityId = reg;
				hitOwnerBodyId = bid;
				bodyAnchorWorld = new Vector2(predHit.AnchorWorldX, predHit.AnchorWorldY);
				bodyDistSq = predHit.DistanceSquared;
				hitLocalX = predHit.LocalOffsetX;
				hitLocalY = predHit.LocalOffsetY;
			}
			Func<int, bool> includeReplica = ownerBodies != null ? id => !ownerBodies.OwnsGrappleEntity(id) : null;
			if (EntityReplica.TryFindGrapplePart(fromWorld, toWorld, includeReplica,
				out int repEntityId, out int repPartIdx, out var repHit) &&
				(!bodyHit || repHit.DistanceSquared < bodyDistSq)) {
				bodyHit = true;
				hitBody = null;
				hitEntityId = repEntityId;
				hitOwnerBodyId = 0;
				hitPartIndex = repPartIdx;
				bodyAnchorWorld = new Vector2(repHit.AnchorWorldX, repHit.AnchorWorldY);
				bodyDistSq = repHit.DistanceSquared;
				hitLocalX = repHit.LocalOffsetX;
				hitLocalY = repHit.LocalOffsetY;
			}
		}

		if (!matterHit && !bodyHit)
			return;

		// Prefer the closer hit along the flight sweep; tie-break in favor of rigid bodies (drawn in front of matter).
		bool useBody = bodyHit && (!matterHit || bodyDistSq <= matter.DistanceSquared);
		Vector2 anchorWorld = useBody ? bodyAnchorWorld : new Vector2(matter.AnchorWorldX, matter.AnchorWorldY);
		if (!InSafeWorldBounds(anchorWorld))
			return;

		// Respect modded hooks that explicitly disallow latching at this tile coordinate.
		int tileX = (int)MathF.Floor(anchorWorld.X / WorldScale.TileWorldPixels);
		int tileY = (int)MathF.Floor(anchorWorld.Y / WorldScale.TileWorldPixels);
		if (ProjectileLoader.GrappleCanLatchOnTo(self, player, tileX, tileY) == false)
			return;

		// Commit latch with full vanilla parity.
		if (player.grapCount < 10) {
			player.grappling[player.grapCount] = self.whoAmI;
			player.grapCount++;
		}
		EnforceHookLimit(self, player);

		ushort effectMaterial = useBody ? hitBodyMaterial : matter.Material;
		SpawnLatchEffects(anchorWorld, effectMaterial);
		SoundEngine.PlaySound(SoundID.Dig, anchorWorld);

		self.velocity = Vector2.Zero;
		self.ai[0] = 2f;
		self.Center = anchorWorld;
		self.damage = 0;
		self.netUpdate = true;
		UpdateLatchedRotation(self, player);

		if (useBody) {
			_anchorKind = GrappleAnchorKind.RigidBody;
			_body = hitBody;
			_entityId = hitEntityId;
			_ownerBodyId = hitOwnerBodyId;
			_partIndex = hitPartIndex;
			_localX = hitLocalX;
			_localY = hitLocalY;
			_lastBodySyncFrame = Main.GameUpdateCount;
			if (Main.netMode != NetmodeID.MultiplayerClient && hitBody != null)
				ApplyImpactToDynamicBody(hitBody, anchorWorld, flightVelocity);
		}
		else {
			_anchorKind = GrappleAnchorKind.Matter;
			_cellX = matter.CellX;
			_cellY = matter.CellY;
			_body = null;
			_entityId = _ownerBodyId = 0;
			_partIndex = -1;
		}

		if (self.type == ProjectileID.QueenSlimeHook)
			player.DoQueenSlimeHookTeleport(self.Center);
		if (Main.netMode != NetmodeID.SinglePlayer)
			NetMessage.SendData(MessageID.PlayerControls, -1, -1, null, self.owner);
	}

	// ---- Vanilla hook parity helpers -----------------------------------------------------------------------------------

	private static void EnforceHookLimit(Projectile self, Player player)
	{
		if (self.type is ProjectileID.DualHookBlue or ProjectileID.DualHookRed) {
			for (int i = 0; i < Main.maxProjectiles; i++) {
				Projectile other = Main.projectile[i];
				if (i != self.whoAmI && other.active && other.owner == self.owner &&
					other.aiStyle == ProjAIStyleID.Hook && other.ai[0] == 2f)
					other.Kill();
			}
			return;
		}

		int numHooks = 3;
		if (self.type == ProjectileID.Web) numHooks = 8;
		if (self.type == ProjectileID.SkeletronHand) numHooks = 2;
		if (self.type == ProjectileID.FishHook) numHooks = 2;
		if (self.type == ProjectileID.StaticHook) numHooks = 1;
		if (self.type is >= ProjectileID.LunarHookSolar and <= ProjectileID.LunarHookStardust) numHooks = 4;
		ProjectileLoader.NumGrappleHooks(self, player, ref numHooks);

		int count = 0;
		int oldestIndex = -1;
		int oldestTimeLeft = 100000;
		for (int i = 0; i < Main.maxProjectiles; i++) {
			Projectile other = Main.projectile[i];
			if (other.active && other.owner == self.owner && other.aiStyle == ProjAIStyleID.Hook) {
				if (other.timeLeft < oldestTimeLeft) {
					oldestIndex = i;
					oldestTimeLeft = other.timeLeft;
				}
				count++;
			}
		}
		if (count > numHooks && oldestIndex >= 0)
			Main.projectile[oldestIndex].Kill();
	}

	private static void UpdateLatchedRotation(Projectile self, Player player)
	{
		Vector2 toPlayer = player.MountedCenter - self.Center;
		self.rotation = MathF.Atan2(toPlayer.Y, toPlayer.X) - 1.57f;
		if (self.type == ProjectileID.SquirrelHook) {
			const float quarterTurn = MathF.PI / 2f;
			self.rotation = MathF.Round(self.rotation / quarterTurn) * quarterTurn;
		}
		else if (self.type == ProjectileID.SkeletronHand) {
			self.rotation = MathF.Atan2(toPlayer.Y, toPlayer.X) + 3.9250002f;
		}
	}

	private static void SpawnLatchEffects(Vector2 anchorWorld, ushort material)
	{
		if (Main.dedServ)
			return;
		Vector2 pos = anchorWorld - new Vector2(4f);
		if (material != 0) {
			Color color = new() { PackedValue = MatterRenderer.AverageColor(material) | 0xFF000000 };
			for (int i = 0; i < 4; i++)
				Dust.NewDust(pos, 8, 8, DustID.TintableDust, 0f, 0f, 0, color, 0.9f);
		}
		else {
			for (int i = 0; i < 4; i++)
				Dust.NewDust(pos, 8, 8, DustID.Stone, 0f, 0f, 0, default, 0.9f);
		}
	}

	// ---- Reaction impulses & eligibility helpers -----------------------------------------------------------------------

	private static void ApplyImpactToDynamicBody(Body body, Vector2 anchorWorld, Vector2 flightVelocity)
	{
		if (PhysicsSystem.World is not { } pw || !pw.Owns(body) || body.Type() != BodyType.Dynamic)
			return;
		var (ix, iy) = GrappleSupport.ComputeImpactImpulse(flightVelocity.X, flightVelocity.Y, body.GetMass());
		if (ix == 0f && iy == 0f)
			return;
		var atMeters = PhysicsWorld.ToMeters(anchorWorld.X / NoitaScale.Px, anchorWorld.Y / NoitaScale.Px);
		pw.ApplyImpulse(body, new System.Numerics.Vector2(ix, iy), atMeters);
	}

	private void ApplyTugToDynamicBody(Projectile self, Body body, Vector2 anchorWorld)
	{
		if (_lastTugFrame == Main.GameUpdateCount || PhysicsSystem.World is not { } pw ||
			!pw.Owns(body) || body.Type() != BodyType.Dynamic)
			return;
		_lastTugFrame = Main.GameUpdateCount;
		Vector2 playerCenter = Main.player[self.owner].MountedCenter;
		System.Numerics.Vector2 bv = body.GetLinearVelocity();
		var (ix, iy) = GrappleSupport.ComputeTugImpulse(anchorWorld.X, anchorWorld.Y,
			playerCenter.X, playerCenter.Y, bv.X, bv.Y, body.GetMass());
		if (ix == 0f && iy == 0f)
			return;
		var atMeters = PhysicsWorld.ToMeters(anchorWorld.X / NoitaScale.Px, anchorWorld.Y / NoitaScale.Px);
		pw.ApplyImpulse(body, new System.Numerics.Vector2(ix, iy), atMeters);
	}

	private static bool IsEligibleOfficialBody(Body body) =>
		RigidBodyInteractionRules.CanGrappleBody(BodyDamage.Describe(body));

	private static bool HasIntactOfficialBodyMask(Body body, float noitaX, float noitaY)
	{
		if (BodyDamage.OwnerOf(body) is not { Alive: true } owner)
			return false;
		GrapplePose pose = GrappleSupport.BodyPose(body);
		float wx = noitaX * NoitaScale.Px, wy = noitaY * NoitaScale.Px;
		if (owner.First<FallingGround>() is { Mask: not null } loose && loose.Body == body)
			return GrappleSupport.HasMaskPixelNear(loose.Mask, loose.Pivot.X, loose.Pivot.Y, pose, wx, wy);

		bool anyMask = false;
		foreach (var (_, mask, pivot, _) in BodyDamage.Shapes(owner, body)) {
			if (mask == null)
				continue;
			anyMask = true;
			if (GrappleSupport.HasMaskPixelNear(mask, pivot.X, pivot.Y, pose, wx, wy))
				return true;
		}
		if (anyMask)
			return false;
		return GrappleSupport.HasFixtureNearNoitaPoint(body, noitaX, noitaY);
	}

	private static ushort MaterialOfOfficialBody(Body body, Vector2 anchorWorld)
	{
		int cx = (int)MathF.Floor(anchorWorld.X / NoitaScale.Px);
		int cy = (int)MathF.Floor(anchorWorld.Y / NoitaScale.Px);
		if (BodyCells.TryCell(cx, cy, out Body cellBody, out ushort cellMat) && cellBody == body && cellMat != 0)
			return cellMat;
		if (BodyDamage.OwnerOf(body) is { Alive: true } owner) {
			if (owner.First<FallingGround>() is { } loose && loose.Body == body)
				return Matter.Id(loose.Material);
			foreach (var (_, _, _, matName) in BodyDamage.Shapes(owner, body)) {
				ushort id = Matter.Id(matName);
				if (id != 0)
					return id;
			}
		}
		return 0;
	}

	private static bool HasVanillaTileSupport(Projectile self)
	{
		int tx = (int)MathF.Floor(self.Center.X / WorldScale.TileWorldPixels);
		int ty = (int)MathF.Floor(self.Center.Y / WorldScale.TileWorldPixels);
		if (!WorldGen.InWorld(tx, ty, 1))
			return false;
		Tile tile = Main.tile[tx, ty];
		bool solid = Main.tileSolid[tile.TileType] || tile.TileType == TileID.MinecartTrack ||
			(self.type == ProjectileID.SquirrelHook && (TileID.Sets.IsATreeTrunk[tile.TileType] || tile.TileType == TileID.PalmTree));
		solid &= tile.HasUnactuatedTile;
		return ProjectileLoader.GrappleCanLatchOnTo(self, Main.player[self.owner], tx, ty) ?? solid;
	}

	private static bool IsClientMatterChunkKnown(int cellX, int cellY)
	{
		int cx = cellX >> CellChunk.Bits, cy = cellY >> CellChunk.Bits;
		if (cx is < 0 or > ushort.MaxValue || cy is < 0 or > ushort.MaxValue)
			return false;
		return NetworkSession.Replica?.Get(new ChunkKey((ushort)cx, (ushort)cy)) is { Revision: > 0 };
	}

	private static bool InSafeWorldBounds(Vector2 world)
	{
		if (!float.IsFinite(world.X) || !float.IsFinite(world.Y))
			return false;
		int tx = (int)MathF.Floor(world.X / WorldScale.TileWorldPixels);
		int ty = (int)MathF.Floor(world.Y / WorldScale.TileWorldPixels);
		return WorldGen.InWorld(tx, ty, 2);
	}
}
