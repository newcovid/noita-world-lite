using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// TeleportComponent: a player who steps into the portal's hitbox is sent to its target. Noita's targets are
/// points on its own map (absolute) or offsets from the portal, per axis; map points go through <see cref="NoitaMap"/>,
/// so a portal leads to wherever its room or layer was put in this world. The player lands on the nearest free spot and
/// is not sent again for a second (a target beside another portal would bounce them straight back). Its portal's
/// script_portal_teleport_used runs after, as in Noita.
/// </summary>
public sealed class TeleportBehaviour() : NoitaComponent("TeleportComponent")
{
	private static readonly Dictionary<int, long> NextUse = new();

	/// <summary>Teleports so far, and the last one (tests read them).</summary>
	public static int Count;
	public static (Vector2 from, Vector2 to, string piece, bool exact) Last;

	private static bool CanTeleportPlayer(Player player) =>
		player is { active: true, dead: false, ghost: false } &&
		!PlayerCessation.IsAbsent(player) &&
		PlayerPolymorph.ShapeOf(player) < 0;

	private static (float X, float Y) ClampPlayerDestinationNoita(Player player, float noitaX, float noitaY)
	{
		var clampedCenter = TeleportDestinationRules.ClampCenter(
			new(noitaX * NoitaScale.Px, noitaY * NoitaScale.Px),
			player.width,
			player.height,
			Main.maxTilesX,
			Main.maxTilesY);
		return (clampedCenter.X / NoitaScale.Px, clampedCenter.Y / NoitaScale.Px);
	}

	internal static void SwapPositions(SpellWorld world, NoitaEntity shooter, NoitaEntity target)
	{
		if (HostBossClassifier.IsTeleportBlocked(shooter) || HostBossClassifier.IsTeleportBlocked(target))
			return;
		if (shooter is PlayerProxy || target is PlayerProxy) {
			if (world.IsPrivateCast || !Core.Multiplayer.Authority.Write())
				return;
			if (shooter is PlayerProxy sp && !CanTeleportPlayer(sp.Player))
				return;
			if (target is PlayerProxy tp && !CanTeleportPlayer(tp.Player))
				return;
		}
		var from = world.ReadLuaTransform(shooter);
		var to = world.ReadLuaTransform(target);
		(float shooterToX, float shooterToY) = shooter is PlayerProxy shooterPlayer
			? ClampPlayerDestinationNoita(shooterPlayer.Player, to.X, to.Y)
			: (to.X, to.Y);
		(float targetToX, float targetToY) = target is PlayerProxy targetPlayer
			? ClampPlayerDestinationNoita(targetPlayer.Player, from.X, from.Y)
			: (from.X, from.Y);
		// The native passes move each actor to the other's saved origin and retain motion.
		world.SetLuaTransform(shooter, shooterToX, shooterToY, null, null, null, apply: true);
		world.SetLuaTransform(target, targetToX, targetToY, null, null, null, apply: true);
		if (shooter is PlayerProxy movedShooter)
			movedShooter.Player.fallStart = (int)(movedShooter.Player.position.Y / Core.WorldScale.TileWorldPixels);
		if (target is PlayerProxy movedTarget)
			movedTarget.Player.fallStart = (int)(movedTarget.Player.position.Y / Core.WorldScale.TileWorldPixels);
		if (world is TWorld && Main.netMode == NetmodeID.Server) {
			PublishActorPosition(shooter);
			PublishActorPosition(target);
		}
		const string cue = "player_projectiles/swapper/swap";
		world.AccountVoiceStart(cue, new Vector2(shooterToX, shooterToY));
		NativeAudioSystem.TryPlay("data/audio/Desktop/projectiles.bank", cue, shooterToX, shooterToY, null);
	}

	internal static void PublishActorPosition(NoitaEntity entity)
	{
		if (entity is PlayerProxy { Player: { } player }) {
			if (!Core.Multiplayer.Authority.Write() || !CanTeleportPlayer(player))
				return;
			var clamped = TeleportDestinationRules.ClampTopLeft(
				new(player.position.X, player.position.Y),
				player.width,
				player.height,
				Main.maxTilesX,
				Main.maxTilesY);
			Vector2 at = new(clamped.X, clamped.Y);
			if (player.position != at)
				player.position = at;
			player.fallStart = (int)(player.position.Y / Core.WorldScale.TileWorldPixels);
			if (Main.netMode == NetmodeID.Server) {
				RemoteClient.CheckSection(player.whoAmI, at);
				NetMessage.SendData(MessageID.TeleportEntity, -1, -1, null, 0, player.whoAmI, at.X, at.Y, TeleportationStyleID.DebugTeleport);
			}
		}
		else if (entity is NpcProxy { Npc: { active: true } npc }) {
			npc.netUpdate = true;
		}
	}

	internal static void ClearWorld()
	{
		NextUse.Clear();
		Count = 0;
		Last = default;
	}

	public override void Update()
	{
		if (World.IsPrivateCast || !Core.Multiplayer.Authority.Write())
			return;
		if ((World.Frame + Entity.Id) % 3 != 0)
			return;
		Rectangle box = Hitbox();
		foreach (Player p in Main.ActivePlayers) {
			// the world's owner moves whoever steps in (a server tells the client where its player went)
			if (!CanTeleportPlayer(p) || !p.Hitbox.Intersects(box))
				continue;
			if (NextUse.TryGetValue(p.whoAmI, out long next) && World.Frame < next)
				continue;
			Send(p);
			if (!Entity.Alive) break;
		}
	}

	/// <summary>The portal's HitboxComponent in world px (one that is switched off, as a dry portal's, closes it).</summary>
	private Rectangle Hitbox()
	{
		NoitaComponent h = Entity.Components.FirstOrDefault(c => c.TypeName == "HitboxComponent");
		if (h is { Enabled: false })
			return Rectangle.Empty;
		float x0 = h?.F("aabb_min_x", -15) ?? -15, x1 = h?.F("aabb_max_x", 15) ?? 15;
		float y0 = h?.F("aabb_min_y", -15) ?? -15, y1 = h?.F("aabb_max_y", 15) ?? 15;
		Vector2 a = NoitaScale.ToWorld(Entity.X + x0, Entity.Y + y0), b = NoitaScale.ToWorld(Entity.X + x1, Entity.Y + y1);
		return new Rectangle((int)a.X, (int)a.Y, Math.Max(1, (int)(b.X - a.X)), Math.Max(1, (int)(b.Y - a.Y)));
	}

	/// <summary>Where the portal leads, in this world's Noita px; null when it leads onto Noita's map and there is none.</summary>
	public (Vector2 at, bool exact, string piece)? Target()
	{
		if (Entity.FilePath is LiteSpellAdaptations.Portal or LiteSpellAdaptations.InstrumentPortal)
			return (new Vector2(Main.spawnTileX * 16 + 8, Main.spawnTileY * 16 - 16) / NoitaScale.Px, true, "world_spawn");
		if (NativeTarget() is { } target)
			return NoitaMap.ToWorld(target.X, target.Y);
		Vec2 t = V("target");
		return !B("target_x_is_absolute_position") && !B("target_y_is_absolute_position")
			? (new Vector2(Entity.X + t.X, Entity.Y + t.Y), true, "") : null;
	}

	/// <summary>
	/// A portal file put at (x, y) and resolved without a running world (the generation's walk): its hitbox and where
	/// it sends a player, both in world px, as <see cref="Send"/> takes them; null when it leads to another world or
	/// nowhere.
	/// </summary>
	public static (Rectangle box, Vector2 to)? Resolve(string file, float x, float y)
	{
		if (NoitaRuntime.Factory?.Create(new EntityWorld(), file, x, y)?.First<TeleportBehaviour>() is not { } portal)
			return null;
		return portal.Target() is var (to, _, _) ? (portal.Hitbox(), NoitaScale.ToWorld(to.X, to.Y)) : null;
	}

	public Vector2? NativeTarget()
	{
		Vec2 t = V("target");
		bool absX = B("target_x_is_absolute_position"), absY = B("target_y_is_absolute_position");
		Vector2? mine = NoitaMap.ToMap(Entity.X, Entity.Y, true);
		if (mine == null && !(absX && absY))
			return null;
		return new Vector2(absX ? t.X : mine.Value.X + t.X, absY ? t.Y : mine.Value.Y + t.Y);
	}

	private void Send(Player p)
	{
		if (Target() is not var (to, exact, piece))
			return;
		Vector2? spot = FreeSpot(NoitaScale.ToWorld(to.X, to.Y), p.width, p.height);
		if (spot is not { } topLeft)
			return;
		var from = new Vector2(Entity.X, Entity.Y);
		World.Load(S("source_particle_fx_file", "data/entities/particles/teleportation_source.xml"), from.X, from.Y);
		Vector2 velocity = p.velocity;
		bool summoned = Entity.FilePath == LiteSpellAdaptations.Portal;
		if (Main.netMode == NetmodeID.Server)
			RemoteClient.CheckSection(p.whoAmI, topLeft);
		if (summoned && Main.netMode == NetmodeID.SinglePlayer)
			TeleportFlash.ThroughPortal(p, topLeft);
		else
			p.Teleport(topLeft, TeleportationStyleID.Portal);
		p.velocity = velocity;
		if (Main.netMode == NetmodeID.Server) {
			if (summoned)
				NetworkSession.SendPortalFlash(p.whoAmI, topLeft);
			NetMessage.SendData(MessageID.TeleportEntity, -1, -1, null, 0, p.whoAmI, topLeft.X, topLeft.Y, TeleportationStyleID.Portal);
		}
		Vector2 landed = p.Center / NoitaScale.Px;
		World.Load(S("target_particle_fx_file", "data/entities/particles/teleportation_target.xml"), landed.X, landed.Y);
		// Noita shakes the camera by 20 where the teleported one lands
		Cosmetics.Shake(p.Center, 20);
		Used(p, from, landed, piece, exact);
	}

	private void Used(Player p, Vector2 from, Vector2 landed, string piece, bool exact)
	{
		NextUse[p.whoAmI] = World.Frame + 60;
		Count++;
		Last = (from, landed, piece, exact);
		int who = TWorld.Instance?.PlayerEntity(p)?.Id ?? 0;
		foreach (LuaScriptComponent l in Entity.Components.OfType<LuaScriptComponent>().ToList())
			l.PortalTeleportUsed(who, from.X, from.Y, landed.X, landed.Y);
	}

	/// <summary>
	/// The nearest spot to a world point where a body this size stands clear of tiles and lava, searched in rings out to
	/// 40 tiles (centre tiles <paramref name="allowed"/> accepts, when given); its top-left, or null.
	/// </summary>
	public static Vector2? FreeSpot(Vector2 world, int width, int height, Func<int, int, bool> allowed = null)
	{
		int cx = (int)(world.X / 16), cy = (int)(world.Y / 16);
		for (int r = 0; r <= 40; r++)
			for (int dy = -r; dy <= r; dy++)
				for (int dx = -r; dx <= r; dx++) {
					if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r)
						continue;
					int tx = cx + dx, ty = cy + dy;
					if (tx < 42 || ty < 42 || tx > Main.maxTilesX - 42 || ty > Main.maxTilesY - 42 || allowed != null && !allowed(tx, ty))
						continue;
					var pos = new Vector2(tx * 16 + 8 - width / 2f, ty * 16 + 8 - height / 2f);
					if (!Collision.SolidCollision(pos, width, height) && !Collision.LavaCollision(pos, width, height))
						return pos;
				}
		return null;
	}
}
