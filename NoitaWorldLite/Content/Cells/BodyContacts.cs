using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

/// <summary>
/// Players against Noita's dynamic rigid bodies: Terraria only collides with tiles, so after the player moved this
/// resolves overlaps with the bodies' boxes. From above the player stands on the body (and is carried by it), from
/// the side the player is pushed out and pushes the body, from below the head bumps. A multiplayer client's own
/// player does the same against the bodies as the client shows them (<see cref="EntityReplica.SolidBoxesNear"/>:
/// each fixture's box where it is drawn this update), carried by how far the body moved since the update before.
/// The bodies are the server's: it pushes a body a client's player walks against, from where that client puts the
/// player (beside the body, the client having pushed its player out). As in Noita, only bodies of a material
/// characters stand on count (<see cref="Carries"/>): the player passes through chains, glass, items and the like.
/// </summary>
public sealed class BodyContacts : ModPlayer
{
	/// <summary>
	/// Characters stand on a body of this material (<see cref="BodyPlatform"/>, platform_type 1). A body without a known
	/// material (collapsed ground, a box made by a script without one) carries them.
	/// </summary>
	public static bool Carries(string material)
	{
		if (string.IsNullOrEmpty(material) || MatterSystem.Rules is not { } rules)
			return true;
		ushort id = Matter.Id(material);
		return id == 0 || id >= rules.Defs.Count || BodyPlatform.CarriesCharacters(rules.Defs[id]);
	}

	/// <summary>Updates the local client player stood on a shown body (tests).</summary>
	public static long ClientStands;

	private static readonly System.Collections.Generic.HashSet<Box2D.NetStandard.Dynamics.Bodies.Body> ObservedBodies = new();
	private System.Collections.Generic.HashSet<Box2D.NetStandard.Dynamics.Bodies.Body> _stoodBodies = new();
	private System.Collections.Generic.HashSet<Box2D.NetStandard.Dynamics.Bodies.Body> _prevStoodBodies = new();

	public override void OnEnterWorld()
	{
		_stoodBodies.Clear();
		_prevStoodBodies.Clear();
	}

	public override void PostUpdate()
	{
		if (Player.dead || Player.shimmering) {
			_prevStoodBodies.Clear();
			return;
		}
		if (Main.netMode == NetmodeID.MultiplayerClient) {
			_prevStoodBodies.Clear();
			if (!Player.mount.Active && Player.whoAmI == Main.myPlayer)
				Shown();
			return;
		}
		if (PhysicsSystem.World is not { } pw) {
			_prevStoodBodies.Clear();
			return;
		}
		const float px = NoitaScale.Px;
		Rectangle r = Player.Hitbox;
		if (Player.mount.Active) {
			_prevStoodBodies.Clear();
			var mountNear = pw.BoxesNear(r.Left / px - 1, r.Top / px - 1, r.Right / px + 1, r.Bottom / px + 1);
			if (mountNear.Count == 0)
				return;
			ObservedBodies.Clear();
			foreach (var (body, nx0, ny0, nx1, ny1) in mountNear) {
				float x0 = nx0 * px, y0 = ny0 * px, x1 = nx1 * px, y1 = ny1 * px;
				if (r.Right > x0 && r.Left < x1 && r.Bottom > y0 && r.Top < y1 && ObservedBodies.Add(body))
					BodyCharacterContacts.ObservePlayerCollision(Player, body);
			}
			ObservedBodies.Clear();
			return;
		}
		// a client's player walking against a body stops beside it on its client: the server looks as far as its step
		bool remote = Main.netMode == NetmodeID.Server;
		int reach = remote && Player.velocity.X != 0 ? (int)Math.Ceiling(Math.Abs(Player.velocity.X)) + 2 : 0;
		var near = pw.BoxesNear((r.Left - reach) / px - 1, r.Top / px - 1, (r.Right + reach) / px + 1, r.Bottom / px + 1);
		var pushed = reach > 0 ? new System.Collections.Generic.HashSet<Box2D.NetStandard.Dynamics.Bodies.Body>() : null;
		ObservedBodies.Clear();
		_stoodBodies.Clear();
		foreach (var (body, nx0, ny0, nx1, ny1) in near) {
			System.Numerics.Vector2 bv = body.GetLinearVelocity() * PhysicsWorld.PxPerMeter * px / NoitaScale.TicksPerSecondF; // world px / frame
			float x0 = nx0 * px, y0 = ny0 * px, x1 = nx1 * px, y1 = ny1 * px;
			Rectangle current = Player.Hitbox;
			if (current.Right > x0 && current.Left < x1 && current.Bottom > y0 && current.Top < y1 && ObservedBodies.Add(body))
				BodyCharacterContacts.ObservePlayerCollision(Player, body);
			float preVy = Player.velocity.Y;
			switch (Resolve(Player, Player.direction, x0, y0, x1, y1, new Vector2(bv.X, bv.Y))) {
				case Contact.Standing:
					Player.fallStart = (int)(Player.position.Y / WorldScale.TileWorldPixels);
					_stoodBodies.Add(body);
					// Wake on landing or first contact; while standing still on a settled body, keep applying weight only
					// if Box2D still considers it awake so resting rubble piles are not re-awakened every frame.
					body.ApplyForceToCenter(new System.Numerics.Vector2(0, 2f), wake: preVy > 0.5f || !_prevStoodBodies.Contains(body));
					break;
				case Contact.Pushing:
					pushed?.Add(body);
					Push(body, slow: true);
					break;
				case Contact.None when reach > 0: {
					// beside it, walking into it, the body between knees and head
					r = Player.Hitbox;
					float gap = Player.velocity.X > 0 ? x0 - r.Right : r.Left - x1;
					if (gap >= -1 && gap <= reach && r.Bottom - 2 > y0 && r.Top < y1 && pushed.Add(body))
						Push(body, slow: false);
					break;
				}
			}
		}
		ObservedBodies.Clear();
		(_prevStoodBodies, _stoodBodies) = (_stoodBodies, _prevStoodBodies);
		_stoodBodies.Clear();
	}

	/// <summary>Walking into it: the body is pushed up to the player's pace (heavier bodies slow the player more).</summary>
	private void Push(Box2D.NetStandard.Dynamics.Bodies.Body body, bool slow)
	{
		const float px = NoitaScale.Px;
		float target = Player.velocity.X * NoitaScale.TicksPerSecondF / px / PhysicsWorld.PxPerMeter; // m/s
		float now = body.GetLinearVelocity().X;
		if (Math.Abs(target) > Math.Abs(now) || Math.Sign(target) != Math.Sign(now))
			body.ApplyLinearImpulseToCenter(new System.Numerics.Vector2((target - now) * body.GetMass() * 0.6f, 0), true);
		if (slow)
			Player.velocity.X *= Math.Clamp(1f - body.GetMass() * 0.15f, 0.3f, 0.9f);
	}

	/// <summary>How far above (or into) a body's top the feet still rest on it (world px): the player is carried every update.</summary>
	private const float Rest = 2f, Sunk = 4f;

	/// <summary>
	/// A client's own player against the bodies it shows: stands, is pushed out, bumps its head; pushes nothing. Feet within
	/// <see cref="Rest"/> px above the highest top under them (or sunk up to <see cref="Sunk"/> px into it, a frame's fall)
	/// rest on it: put on the top and moved with the body, so the player stays on a body that moves.
	/// </summary>
	private void Shown()
	{
		Rectangle r = Player.Hitbox;
		r.Inflate((int)NoitaScale.Px, (int)(NoitaScale.Px + Rest));
		using var contact = PredictedPlayerCollision.Contact();
		var boxes = TerrainPrediction.PlayerBodiesAt?.Invoke(r) ?? EntityReplica.SolidBoxesNear(r);
		float left = Player.position.X, right = left + Player.width, feet = Player.position.Y + Player.height;
		int top = -1;
		if (Player.velocity.Y >= -0.5f)
			for (int i = 0; i < boxes.Count; i++) {
				var (x0, y0, x1, _, _) = boxes[i];
				if (x1 > left && x0 < right && feet >= y0 - Rest && feet <= y0 + Sunk && (top < 0 || y0 < boxes[top].Y0))
					top = i;
			}
		bool stood = false;
		if (top >= 0) {
			var (_, y0, _, _, moved) = boxes[top];
			if (TryStand(ref Player.position, Player.width, Player.height, y0, moved.X)) {
				Player.velocity.Y = 0;
				Player.fallStart = (int)(Player.position.Y / WorldScale.TileWorldPixels);
				stood = true;
			}
		}
		for (int i = 0; i < boxes.Count; i++)
			if (i != top) {
				var (x0, y0, x1, y1, moved) = boxes[i];
				if (Resolve(Player, Player.direction, x0, y0, x1, y1, moved) == Contact.Standing) {
					Player.fallStart = (int)(Player.position.Y / WorldScale.TileWorldPixels);
					stood = true;
				}
			}
		if (stood)
			ClientStands++;
	}

	internal enum Contact { None, Standing, Pushing, Side, Head }

	/// <summary>
	/// One body box (world px) and how far it moves a frame (world px): a character's overlap with it resolved, after the
	/// character moved this update. Standing on it, the character is put on its top and carried; from the side pushed
	/// out (pushing it when walking into it); from below its head bumps.
	/// </summary>
	internal static Contact Resolve(Entity e, int direction, float x0, float y0, float x1, float y1, Vector2 moving)
	{
		return ResolveAt(ref e.position, ref e.velocity, e.width, e.height, direction, x0, y0, x1, y1, moving);
	}

	internal static Contact ResolveAt(ref Vector2 position, ref Vector2 velocity, int width, int height, int direction,
		float x0, float y0, float x1, float y1, Vector2 moving)
	{
		var r = new Rectangle((int)position.X, (int)position.Y, width, height);
		float overlapX = Math.Min(r.Right - x0, x1 - r.Left), overlapY = Math.Min(r.Bottom - y0, y1 - r.Top);
		if (overlapX <= 0 || overlapY <= 0)
			return Contact.None;
		float cx = (x0 + x1) / 2, cy = (y0 + y1) / 2;
		if (overlapY <= overlapX + 2 && r.Center.Y < cy && velocity.Y >= -0.5f) {
			if (!TryStand(ref position, width, height, y0, moving.X)) return Contact.None;
			velocity.Y = 0;
			return Contact.Standing;
		}
		// pushed out of the body only as far as the tiles let the character go: a body over a character on the ground would
		// push it into the ground and, an update at a time, through it
		if (overlapX < overlapY) {
			int dir = Math.Sign(r.Center.X - cx) is var s && s != 0 ? s : -direction;
			position.X += Collision.TileCollision(position, new Vector2(dir * overlapX, 0), width, height).X;
			return velocity.X * -dir > 0 ? Contact.Pushing : Contact.Side;
		}
		if (r.Center.Y > cy) {
			position.Y += Collision.TileCollision(position, new Vector2(0, overlapY), width, height).Y;
			if (velocity.Y < 0)
				velocity.Y = 0;
			return Contact.Head;
		}
		return Contact.None;
	}

	// A body can overlap a tile or move underneath one. Reach its top and carry the
	// character through the same foreground collision reads used by the rest of this contact.
	internal static bool TryStand(ref Vector2 position, int width, int height, float top, float carryX)
	{
		float heightDelta = top - height - position.Y;
		var flags = (Collision.up, Collision.down);
		try {
			if (heightDelta != 0 &&
				Collision.TileCollision(position, new Vector2(0, heightDelta), width, height).Y != heightDelta)
				return false;
			position.Y = top - height;
			if (carryX != 0)
				position.X += Collision.TileCollision(position, new Vector2(carryX, 0), width, height).X;
			return true;
		}
		finally { (Collision.up, Collision.down) = flags; }
	}
}

/// <summary>
/// Noita's creatures against its dynamic rigid bodies, as the player (<see cref="BodyContacts"/>): Noita's character
/// collision is the same for the player and its creatures (platform_type 1 bodies). After
/// all NPCs moved, a walking creature on the server (or in single player) stands on, is carried by and pushes out of the
/// bodies that carry characters; standing, it weighs on the body. Clients show it where the server puts it.
/// </summary>
public sealed class CreatureBodyContacts : ModSystem
{
	/// <summary>Updates a creature stood on a body (tests).</summary>
	public static long Stands;

	private static readonly System.Collections.Generic.HashSet<Box2D.NetStandard.Dynamics.Bodies.Body> ObservedBodies = new();
	private static System.Collections.Generic.HashSet<(int Npc, Box2D.NetStandard.Dynamics.Bodies.Body Body)> _stoodNpcBodies = new();
	private static System.Collections.Generic.HashSet<(int Npc, Box2D.NetStandard.Dynamics.Bodies.Body Body)> _prevStoodNpcBodies = new();

	public override void OnWorldUnload()
	{
		_stoodNpcBodies.Clear();
		_prevStoodNpcBodies.Clear();
	}

	public override void PostUpdateNPCs()
	{
		if (Main.netMode == NetmodeID.MultiplayerClient || PhysicsSystem.World is not { } pw) {
			_prevStoodNpcBodies.Clear();
			return;
		}
		const float px = NoitaScale.Px;
		_stoodNpcBodies.Clear();
		foreach (NPC npc in Main.ActiveNPCs) {
			if (npc.ModNPC is not Creatures.NoitaCreature || npc.noGravity || npc.noTileCollide)
				continue;
			Rectangle r = npc.Hitbox;
			ObservedBodies.Clear();
			foreach (var (body, nx0, ny0, nx1, ny1) in pw.BoxesNear(r.Left / px - 1, r.Top / px - 1, r.Right / px + 1, r.Bottom / px + 1)) {
				System.Numerics.Vector2 bv = body.GetLinearVelocity() * PhysicsWorld.PxPerMeter * px / NoitaScale.TicksPerSecondF;
				float x0 = nx0 * px, y0 = ny0 * px, x1 = nx1 * px, y1 = ny1 * px;
				Rectangle current = npc.Hitbox;
				if (current.Right > x0 && current.Left < x1 && current.Bottom > y0 && current.Top < y1 && ObservedBodies.Add(body))
					BodyCharacterContacts.ObserveNpcCollision(npc, body);
				float preVy = npc.velocity.Y;
				switch (BodyContacts.Resolve(npc, npc.direction, x0, y0, x1, y1, new Vector2(bv.X, bv.Y))) {
					case BodyContacts.Contact.Standing:
						Stands++;
						var stoodKey = (npc.whoAmI, body);
						_stoodNpcBodies.Add(stoodKey);
						body.ApplyForceToCenter(new System.Numerics.Vector2(0, 2f), wake: preVy > 0.5f || !_prevStoodNpcBodies.Contains(stoodKey));
						break;
					case BodyContacts.Contact.Pushing:
						float target = npc.velocity.X * NoitaScale.TicksPerSecondF / px / PhysicsWorld.PxPerMeter, now = body.GetLinearVelocity().X;
						if (Math.Abs(target) > Math.Abs(now) || Math.Sign(target) != Math.Sign(now))
							body.ApplyLinearImpulseToCenter(new System.Numerics.Vector2((target - now) * body.GetMass() * 0.6f, 0), true);
						break;
				}
			}
			ObservedBodies.Clear();
		}
		(_prevStoodNpcBodies, _stoodNpcBodies) = (_stoodNpcBodies, _prevStoodNpcBodies);
		_stoodNpcBodies.Clear();
	}
}
