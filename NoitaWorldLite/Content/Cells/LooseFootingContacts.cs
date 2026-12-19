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

	public override void OnEnterWorld() => _awaitingPostMovement = false;

	public override void UpdateDead() => _awaitingPostMovement = false;

	public override void PreUpdateMovement()
	{
		if (Main.netMode != NetmodeID.Server && Player.whoAmI == Main.myPlayer)
			_awaitingPostMovement = true;
	}

	public override void PostUpdate() => ResolveAfterMovement();

	internal void ResolveAfterMovement()
	{
		if (!_awaitingPostMovement)
			return;
		_awaitingPostMovement = false;
		if (Main.netMode == NetmodeID.Server || Player.whoAmI != Main.myPlayer ||
			Player.dead || Player.ghost || Player.shimmering || Player.mount.Active ||
			Player.pulley || Player.grappling[0] >= 0 || LooseFootingContacts.World is not { } w)
			return;
		Vector2 pos = Player.position, vel = Player.velocity;
		using var contact = PredictedPlayerCollision.Contact();
		bool privateView = Main.netMode == NetmodeID.MultiplayerClient && TerrainPrediction.PlayerMatterAt != null;
		if (LooseFootingContacts.Resolve(w, ref pos, ref vel, Player.width, Player.height, out bool stands,
			privateView ? TerrainPrediction.PlayerCellWorld : null)) {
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
	public override void PostAI(NPC npc)
	{
		if (npc.noGravity || npc.noTileCollide || LooseFootingContacts.World is not { } w)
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
