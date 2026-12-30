using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

/// <summary>
/// Players on loose matter (<see cref="LooseFooting"/>): Terraria collides only with tiles, so after the player moved
/// this stands it on the powders and solids under its feet, steps it up onto ledges of up to four cells, stops it at
/// matter higher than that and bumps its head on matter above. The owner moves against the displayed world.
/// </summary>
public sealed class LooseFootingPlayer : ModPlayer
{
	private bool _awaitingPostMovement;
	private Vector2 _preMovePos;
	private int _preMoveHeight;

	public override void OnEnterWorld() => _awaitingPostMovement = false;

	public override void UpdateDead() => _awaitingPostMovement = false;

	public override void PreUpdateMovement()
	{
		if (Main.netMode != NetmodeID.Server && Player.whoAmI == Main.myPlayer) {
			_awaitingPostMovement = true;
			_preMovePos = Player.position;
			_preMoveHeight = Player.height;
		}
	}

	public override void PostUpdate() => ResolveAfterMovement();

	internal void ResolveAfterMovement()
	{
		if (!_awaitingPostMovement)
			return;
		_awaitingPostMovement = false;
		if (Main.netMode == NetmodeID.Server || Player.whoAmI != Main.myPlayer ||
			Player.dead || Player.ghost || Player.shimmering || Player.mount.Cart ||
			Player.pulley || Player.grappling[0] >= 0 || LooseFootingContacts.World is not { } w)
			return;
		Vector2 pos = Player.position, vel = Player.velocity;
		using var contact = PredictedPlayerCollision.Contact();
		bool privateView = Main.netMode == NetmodeID.MultiplayerClient && TerrainPrediction.PlayerMatterAt != null;
		Func<int, int, CellWorld> viewAt = privateView ? TerrainPrediction.PlayerCellWorld : null;
		bool moved = Player.height == _preMoveHeight
			? LooseFootingContacts.ResolveSwept(w, _preMovePos, ref pos, ref vel, Player.width, Player.height, out bool stands, viewAt)
			: LooseFootingContacts.Resolve(w, ref pos, ref vel, Player.width, Player.height, out stands, viewAt);
		if (moved) {
			if (privateView && RuntimeDiagnostics.Observer != null && (pos != Player.position || vel != Player.velocity))
				ObserveContact(w, pos, vel, privateView);
			if (stands) {
				// A loose surface can lift the player back up after Terraria stepped down to the tile below.
				// Cancel that part of the downward smoothing before it accumulates on consecutive frames.
				float lift = Player.position.Y - pos.Y;
				if (lift > 0 && Player.gfxOffY < 0)
					Player.gfxOffY = Math.Min(0, Player.gfxOffY + lift);
				Player.fallStart = (int)(pos.Y / WorldScale.TileWorldPixels);
			}
			Player.position = pos;
			Player.velocity = vel;
		}
	}

	private readonly record struct FootingSample(int X, int Y, ushort Material, long Frame, CastEventKey? FirstSource);
	private void ObserveContact(CellWorld world, Vector2 resolved, Vector2 velocity, bool privateView)
	{
		Vector2 before = Player.position, prior = Player.velocity;
		int firstX = 0, firstY = 0, supports = 0;
		ushort firstMaterial = 0;
		var samples = new List<FootingSample>();
		CellWorld Read(int x, int y) {
			var view = privateView ? TerrainPrediction.PlayerCellWorld(x,y) ?? world : world;
			ushort material = view.Get(x,y);
			if (LooseFooting.CharacterContact(view, x, y)) {
				if (supports++ == 0) { firstX = x; firstY = y; firstMaterial = material; }
				samples.Add(new(x,y,material,view.Frame,view.CastSourceAt(x,y)));
			}
			return view;
		}
		LooseFootingContacts.Resolve(world, ref before, ref prior, Player.width, Player.height, out _, Read);
		RuntimeDiagnostics.Observer?.Event("cast_chain_walk_material_contact", new { player = Player.whoAmI, world.Frame,
			x = Player.position.X, y = Player.position.Y, appliedX = resolved.X, appliedY = resolved.Y,
			vx = Player.velocity.X, vy = Player.velocity.Y, appliedVX = velocity.X, appliedVY = velocity.Y,
			firstX, firstY, firstMaterial, supportReads = supports, privateView, samples });
	}
}

/// <summary>
/// Resolves the local player's loose footing before <see cref="Player.PlayerFrame"/> runs so walking on Noita powders
/// and solids sees zero vertical velocity and advances grounded walking leg animations instead of freezing mid-air.
/// </summary>
public sealed class LooseFootingFrameHook : ModSystem
{
	public override void Load() => On_Player.PlayerFrame += BeforePlayerFrame;

	public override void Unload() => On_Player.PlayerFrame -= BeforePlayerFrame;

	private static void BeforePlayerFrame(On_Player.orig_PlayerFrame orig, Player player)
	{
		if (!Main.gameMenu && player.active && Main.netMode != NetmodeID.Server && player.whoAmI == Main.myPlayer)
			player.GetModPlayer<LooseFootingPlayer>().ResolveAfterMovement();
		orig(player);
	}
}

/// <summary>Walking creatures on loose matter, as players (<see cref="LooseFootingPlayer"/>): where their next move takes them.</summary>
public sealed class LooseFootingNPC : GlobalNPC
{
	public override bool AppliesToEntity(NPC entity, bool lateInstantiation) => !Runtime.TWorld.IsTargetProxy(entity);

	public override void PostAI(NPC npc)
	{
		if (npc.noGravity || npc.noTileCollide || Runtime.TWorld.IsTargetProxy(npc) || LooseFootingContacts.World is not { } w)
			return;
		// after its AI set this frame's velocity, before it moves: where it would be
		Vector2 pos = npc.position + npc.velocity, vel = npc.velocity;
		if (LooseFootingContacts.Resolve(w, ref pos, ref vel, npc.width, npc.height, out bool stands)) {
			// Terraria applies gravity after PostAI. Its grounded AI and walking frames need zero vertical velocity on a powder surface.
			if (stands) npc.GravityMultiplier *= 0f;
			npc.position = pos - vel;
			npc.velocity = vel;
		}
	}
}

/// <summary>The resolution both use, in world pixels.</summary>
public static class LooseFootingContacts
{
	/// <summary>The matter this side runs: the world's, or a client's display copy.</summary>
	public static CellWorld World => MatterSystem.World ?? ClientMatter.World;

	private static Vector2 TileMove(Vector2 pos, Vector2 delta, int width, int height)
	{
		if (delta == Vector2.Zero) return Vector2.Zero;
		var flags = (Collision.up, Collision.down);
		try {
			return Collision.TileCollision(pos, delta, width, height);
		}
		finally { (Collision.up, Collision.down) = flags; }
	}

	/// <summary>
	/// Substeps fast character or mount motion (more than 1 Noita cell per tick, e.g. jumping, flying mounts, sprinting
	/// mounts, or rapid drops) against loose matter so high-speed movement cannot tunnel through thin powder crusts,
	/// phase upward through ceilings, or trigger buried-body skips. Ordinary slow walking and teleports take the
	/// single-step <see cref="Resolve"/> path unchanged.
	/// </summary>
	public static bool ResolveSwept(CellWorld w, Vector2 prevPos, ref Vector2 pos, ref Vector2 vel, int width, int height,
		out bool stands, Func<int, int, CellWorld> viewAt = null)
	{
		const int c = WorldScale.WorldPixelsPerNoitaPixel;
		const float stepLimit = c;
		Vector2 delta = pos - prevPos;
		if (!float.IsFinite(delta.X) || !float.IsFinite(delta.Y) ||
			delta.LengthSquared() > 128f * 128f ||
			(MathF.Abs(delta.X) <= stepLimit && MathF.Abs(delta.Y) <= stepLimit))
			return Resolve(w, ref pos, ref vel, width, height, out stands, viewAt);

		// Terraria's StepUp/slope climbing can raise pos.Y while vel.Y >= 0; sweep horizontally at the raised height
		// instead of fabricating a negative vertical step velocity or dragging the box back through the lower step.
		bool steppedUp = vel.Y >= 0f && delta.Y < 0f;
		Vector2 start = steppedUp ? new Vector2(prevPos.X, pos.Y) : prevPos;
		Vector2 sweepDelta = pos - start;
		if (MathF.Abs(sweepDelta.X) <= stepLimit && MathF.Abs(sweepDelta.Y) <= stepLimit)
			return Resolve(w, ref pos, ref vel, width, height, out stands, viewAt);

		int minX = (int)Math.Floor(MathF.Min(start.X, pos.X) / c);
		int maxX = (int)Math.Floor((MathF.Max(start.X, pos.X) + width - 1) / c);
		int minY = (int)Math.Floor(MathF.Min(start.Y, pos.Y) / c);
		int maxY = (int)Math.Floor((MathF.Max(start.Y, pos.Y) + height - 1) / c);
		if (viewAt == null && !LooseFooting.HasPopulatedChunk(w, minX, maxX, minY, maxY + 1)) {
			stands = false;
			return false;
		}

		int steps = Math.Clamp((int)MathF.Ceiling(MathF.Max(MathF.Abs(sweepDelta.X), MathF.Abs(sweepDelta.Y)) / stepLimit), 2, 32);
		float stepX = sweepDelta.X / steps, stepY = sweepDelta.Y / steps;
		Vector2 cur = start;
		bool blockedX = false, blockedY = false, anyMoved = false;
		stands = false;
		for (int s = 0; s < steps; s++) {
			Vector2 next = new(cur.X + (blockedX ? 0f : stepX), cur.Y + (blockedY ? 0f : stepY));
			Vector2 stepVel = new(
				blockedX ? 0f : (vel.X != 0f ? vel.X : stepX),
				blockedY ? 0f : (vel.Y != 0f ? vel.Y : stepY));
			bool stepMoved = Resolve(w, ref next, ref stepVel, width, height, out bool stepStands, viewAt);
			stands |= stepStands;
			if (stepMoved) {
				anyMoved = true;
				if (!blockedX && stepX != 0f && (stepVel.X == 0f || (next.X - cur.X) * stepX < stepX * stepX * 0.5f)) {
					blockedX = true;
					vel.X = 0f;
				}
				if (stepStands) {
					blockedY = true;
					vel.Y = 0f;
				}
				else if (!blockedY && stepY < 0f && stepVel.Y == 0f) {
					blockedY = true;
					vel.Y = 0f;
				}
			}
			cur = next;
			if ((blockedX || stepX == 0f) && (blockedY || stepY == 0f)) break;
		}
		if (anyMoved) {
			pos = cur;
			return true;
		}
		return false;
	}

	/// <summary>
	/// Moves a box (position, size) out of loose matter: sideways off a wall of it, up onto what is under its feet when it
	/// is not rising, down off what is over its head when it is — always clamped by host tile collision so rising powder
	/// or side walls never push a character into or through solid ceilings, walls, or floors. True when it moved;
	/// <paramref name="stands"/> when it now stands on matter.
	/// </summary>
	public static bool Resolve(CellWorld w, ref Vector2 pos, ref Vector2 vel, int width, int height, out bool stands,
		Func<int, int, CellWorld> viewAt = null)
	{
		const int c = WorldScale.WorldPixelsPerNoitaPixel;
		stands = false;
		bool moved = false;
		int x0 = (int)Math.Floor(pos.X / c), x1 = (int)Math.Floor((pos.X + width - 1) / c);
		int top = (int)Math.Floor(pos.Y / c), bottom = (int)Math.Floor((pos.Y + height - 1) / c);
		int push = LooseFooting.Push(w, x0, x1, top, bottom, Math.Sign(vel.X), viewAt);
		if (push != 0) {
			float targetX = push < 0 ? (x1 + push + 1) * c - width : (x0 + push) * c;
			float allowedX = TileMove(pos, new Vector2(targetX - pos.X, 0), width, height).X;
			if (allowedX != 0) {
				pos.X += allowedX;
				x0 = (int)Math.Floor(pos.X / c);
				x1 = (int)Math.Floor((pos.X + width - 1) / c);
				moved = true;
			}
			if (vel.X * push < 0) {
				vel.X = 0;
				moved = true;
			}
		}
		if (vel.Y >= 0) {
			int lift = LooseFooting.Lift(w, x0, x1, top, bottom, viewAt);
			if (lift >= 0) {
				float targetY = (bottom - lift + 1) * c - height;
				float deltaY = targetY - pos.Y;
				if (deltaY != 0)
					pos.Y += TileMove(pos, new Vector2(0, deltaY), width, height).Y;
				vel.Y = 0;
				stands = moved = true;
			}
		}
		else {
			for (int x = x0; x <= x1; x++)
				if (LooseFooting.CharacterContact(w, x, top, viewAt)) {
					float deltaY = (top + 1) * c - pos.Y;
					if (deltaY > 0)
						pos.Y += TileMove(pos, new Vector2(0, deltaY), width, height).Y;
					vel.Y = 0;
					moved = true;
					break;
				}
		}
		return moved;
	}
}

/// <summary>
/// Routes Terraria tile-colliding projectiles (arrows, bullets, bouncing spells, grenades, boomerangs, flails, enemy
/// shots, etc.) against settled Noita powders and solids during <see cref="Projectile.HandleMovement"/>, preserving every
/// vanilla and modded <see cref="ModProjectile.OnTileCollide"/>, bounce, impact sound, and kill path automatically.
/// Non-colliding projectiles (<c>tileCollide == false</c>), grappling hooks (<see cref="NoitaGrappleHook"/>), whips, and
/// kites are excluded.
/// </summary>
public sealed class LooseFootingProjectiles : ModSystem
{
	private readonly record struct Scope(Projectile Projectile, CellWorld World, Func<int, int, CellWorld> ViewAt);
	[ThreadStatic] private static Scope? t_active;
	[ThreadStatic] private static bool t_fallingBlockLanding;
	internal static bool FallingBlockLanding => t_fallingBlockLanding;

	internal readonly struct FallingLandingPause : IDisposable
	{
		private readonly bool _previous;
		internal FallingLandingPause(bool previous) => _previous = previous;
		public void Dispose() => t_fallingBlockLanding = _previous;
	}

	internal static FallingLandingPause PauseFallingLanding()
	{
		bool previous = t_fallingBlockLanding;
		t_fallingBlockLanding = false;
		return new FallingLandingPause(previous);
	}

	public override void Load()
	{
		On_Projectile.HandleMovement += HandleProjectileMovement;
		On_Projectile.Kill += SuspendDuringKill;
		On_Collision.TileCollision += CollideProjectileWithMatter;
	}

	public override void Unload()
	{
		On_Projectile.HandleMovement -= HandleProjectileMovement;
		On_Projectile.Kill -= SuspendDuringKill;
		On_Collision.TileCollision -= CollideProjectileWithMatter;
	}

	private static void SuspendDuringKill(On_Projectile.orig_Kill orig, Projectile projectile)
	{
		bool fallingLanding = TerrariaMatterCouplingProjectile.IsFallingBlockProjectile(projectile);
		if (!t_active.HasValue && !fallingLanding && !t_fallingBlockLanding) {
			orig(projectile);
			return;
		}
		Scope? previous = t_active;
		bool previousLanding = t_fallingBlockLanding;
		t_active = null;
		t_fallingBlockLanding = fallingLanding;
		try {
			orig(projectile);
		}
		finally {
			t_active = previous;
			t_fallingBlockLanding = previousLanding;
		}
	}

	internal static bool ShouldCollideWithMatter(Projectile projectile) =>
		projectile.active && projectile.tileCollide &&
		projectile.aiStyle != ProjAIStyleID.Hook &&
		projectile.aiStyle != ProjAIStyleID.Kite &&
		!ProjectileID.Sets.IsAWhip[projectile.type];

	private static void HandleProjectileMovement(On_Projectile.orig_HandleMovement orig, Projectile projectile,
		Vector2 wetVelocity, out int overrideWidth, out int overrideHeight)
	{
		Scope? previous = t_active;
		bool fallingBlock = TerrariaMatterCouplingProjectile.IsFallingBlockProjectile(projectile);
		CellWorld world = LooseFootingContacts.World;
		if (Main.gameMenu || !ShouldCollideWithMatter(projectile) || (world == null && !fallingBlock)) {
			if (!previous.HasValue) {
				orig(projectile, wetVelocity, out overrideWidth, out overrideHeight);
				return;
			}
			t_active = null;
			try {
				orig(projectile, wetVelocity, out overrideWidth, out overrideHeight);
			}
			finally {
				t_active = previous;
			}
			return;
		}
		Func<int, int, CellWorld> viewAt = Main.netMode == NetmodeID.MultiplayerClient &&
			projectile.owner == Main.myPlayer && TerrainPrediction.PlayerMatterAt != null
			? TerrainPrediction.PlayerCellWorld
			: null;
		t_active = new Scope(projectile, world, viewAt);
		try {
			orig(projectile, wetVelocity, out overrideWidth, out overrideHeight);
		}
		finally {
			t_active = previous;
		}
	}

	private static bool IsPixelShapedTopSlope(int tx, int ty)
	{
		if (!WorldGen.InWorld(tx, ty))
			return false;
		Tile t = Main.tile[tx, ty];
		return t.HasUnactuatedTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType] &&
			(t.TopSlope || t.IsHalfBlock) && GroundBites.IsPixelShaped(tx, ty);
	}

	private static Vector2 CollideProjectileWithMatter(On_Collision.orig_TileCollision orig,
		Vector2 position, Vector2 velocity, int width, int height, bool fallThrough, bool fall2, int gravDir)
	{
		Vector2 allowed = orig(position, velocity, width, height, fallThrough, fall2, gravDir);
		if (t_active is not { Projectile: { active: true, tileCollide: true } } scope)
			return allowed;
		Projectile p = scope.Projectile;
		float maxDx = MathF.Max(p.width, width) + MathF.Abs(p.velocity.X) + 64f;
		float maxDy = MathF.Max(p.height, height) + MathF.Abs(p.velocity.Y) + 64f;
		if (MathF.Abs((position.X + width * 0.5f) - p.Center.X) > maxDx ||
			MathF.Abs((position.Y + height * 0.5f) - p.Center.Y) > maxDy)
			return allowed;
		// Falling blocks cannot flatten pixel-shaped topSlope tiles via WorldGen.SlopeTile; clamp them flush on the
		// tile top here so vanilla TileCollision slope skipping never traps them in AI_010's position.Y -= 16f loop.
		if (TerrariaMatterCouplingProjectile.IsFallingBlockProjectile(p) &&
			LooseFooting.CollideBoxWithFullTiles(position.X, position.Y, width, height,
				allowed.X, allowed.Y, IsPixelShapedTopSlope, out float tileVx, out float tileVy)) {
			allowed = new Vector2(tileVx, tileVy);
		}
		if (scope.World != null && LooseFooting.CollideProjectileBox(scope.World, position.X, position.Y, width, height,
			allowed.X, allowed.Y, out float outVx, out float outVy, scope.ViewAt))
			return new Vector2(outVx, outVy);
		return allowed;
	}
}
