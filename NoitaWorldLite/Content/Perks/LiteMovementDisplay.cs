using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.UI;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.UI;

namespace NoitaWorld.Content.Perks;

/// <summary>Personal vision, based on the original radar.lua, radar_wand.lua and radar_item.lua bands.</summary>
public sealed class LiteMovementDisplay : ModSystem
{
	internal readonly record struct RadarPing(string Kind, string Band, Vector2 At);
	private static readonly List<RadarPing> DisplayPings = new();

	internal static bool ClearsCameraFog(Player player) => player is { active: true, dead: false, ghost: false } &&
		player.GetModPlayer<LitePerkPlayer>().Has("REMOVE_FOG_OF_WAR");

	public override void PostUpdatePlayers()
	{
		if (!Main.dedServ && ClearsCameraFog(Main.LocalPlayer))
			XRayVision.SubmitPlayerView();
	}

	public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
	{
		int index = layers.FindIndex(layer => layer.Name == "Vanilla: Resource Bars");
		if (index < 0) return;
		layers.Insert(index, new LegacyGameInterfaceLayer("Noita World Lite: Perk movement", Draw, InterfaceScaleType.Game));
	}

	private static bool Draw()
	{
		if (Main.mapFullscreen || Main.LocalPlayer is not { active: true, dead: false, ghost: false } player) return true;
		var flight = player.GetModPlayer<LitePerkMovement>();
		if (ModContent.GetInstance<NoitaWorldClientConfig>().EnableLevitation &&
			(flight.Flying || flight.Flight < flight.FlightMaximum))
			DrawFlightBar(player, flight);
		GatherPings(player, DisplayPings);
		if (DisplayPings.Count > 0) {
			var batch = Main.spriteBatch;
			ResourceGauge.Begin(batch);
			try {
				foreach (var ping in DisplayPings) {
					var asset = NoitaRuntime.Texture1x($"data/particles/radar_{ping.Kind}_{ping.Band}.png");
					if (asset is { IsLoaded: false }) asset.Wait?.Invoke();
					if (asset is not { IsLoaded: true }) continue;
					var texture = asset.Value;
					batch.Draw(texture, (ping.At - Main.screenPosition).Floor(), null, Color.White, 0,
						new Vector2(texture.Width, texture.Height) * .5f, NoitaScale.Px, SpriteEffects.None, 0);
				}
			}
			finally {
				ResourceGauge.End(batch);
			}
		}
		return true;
	}

	private static void DrawFlightBar(Player player, LitePerkMovement flight)
	{
		var batch = Main.spriteBatch;
		ResourceGauge.Begin(batch);
		try {
			// Keep the bottom of the frame at the same distance above the player.
			Vector2 at = new(ResourceGauge.Left(player),
				player.Top.Y - Main.screenPosition.Y - (7.9f + ResourceGauge.Height));
			float fraction = (float)Math.Clamp(flight.FlightFuel / flight.FlightMaximum, 0, 1);
			ResourceGauge.Draw(batch, at, WandUiFiles.HudFlightIcon, WandUiFiles.HudFlight, fraction);
		}
		finally {
			ResourceGauge.End(batch);
		}
	}

	internal static void GatherPings(Player player, List<RadarPing> pings)
	{
		pings.Clear();
		var perks = player.GetModPlayer<LitePerkPlayer>();
		Vector2 origin = (InheritTransformBehaviour.NativePlayerPosition(player) - new Vector2(0, 4)) * NoitaScale.Px;
		if (perks.Has("RADAR_ENEMY")) {
			const float range = 400 * NoitaScale.Px;
			Vector2 screen = new(Main.screenWidth, Main.screenHeight);
			Vector2 center = Main.screenPosition + screen * .5f;
			Vector2 half = screen / Main.GameViewMatrix.Zoom * .5f - new Vector2(4 * NoitaScale.Px);
			foreach (NPC npc in Main.ActiveNPCs) {
				if (TWorld.IsTargetProxy(npc) || npc.friendly || npc.townNPC || npc.CountsAsACritter || npc.life <= 0) continue;
				NpcProxy proxy = npc.ModNPC switch {
					NoitaCreature creature => creature.Proxy,
					PhysicsCreature creature => creature.Proxy,
					_ => null,
				};
				Vector2 entityAt = proxy is { Alive: true } ? NoitaScale.ToWorld(proxy) : npc.Center;
				if (Vector2.DistanceSquared(entityAt, origin) > range * range) continue;
				Vector2 hitbox = npc.Center;
				if (proxy?.First("HitboxComponent") is { } hb)
					hitbox = entityAt + new Vector2((hb.F("aabb_min_x") + hb.F("aabb_max_x")) / 2 + hb.V("offset").X,
						(hb.F("aabb_min_y") + hb.F("aabb_max_y")) / 2 + hb.V("offset").Y) * NoitaScale.Px;
				Vector2 d = hitbox - origin;
				float distance = d.Length() / NoitaScale.Px;
				Vector2 at = Math.Abs(hitbox.X - center.X) <= half.X && Math.Abs(hitbox.Y - center.Y) <= half.Y
					? hitbox - new Vector2(0, 3 * NoitaScale.Px) : distance > 0 ? origin + d / distance * 20 : origin;
				pings.Add(new("enemy", distance > 320 ? "faint" : distance > 200 ? "medium" : "strong", at));
			}
		}
		bool wand = perks.Has("WAND_RADAR"), item = perks.Has("ITEM_RADAR");
		if (!wand && !item) return;
		foreach (Item dropped in Main.ActiveItems) {
			if (dropped.IsAir || dropped.playerIndexTheItemIsReservedFor is >= 0 and < 255 &&
				dropped.playerIndexTheItemIsReservedFor != player.whoAmI) continue;
			bool wandPing = wand && dropped.ModItem is NoitaWand;
			if (!wandPing && (!item || !DiscoveryItem(dropped))) continue;
			AddPickupPing(pings, origin, dropped.Center, wandPing);
		}
		if (TWorld.Instance is not { } world) return;
		foreach (var entity in world.Live) {
			if (!entity.Alive || entity.Root is PlayerProxy) continue;
			if (wand && entity.Tags.Contains("wand")) AddPickupPing(pings, origin, NoitaScale.ToWorld(entity), true);
			if (item && entity.Tags.Contains("item_pickup")) AddPickupPing(pings, origin, NoitaScale.ToWorld(entity), false);
		}
	}

	private static void AddPickupPing(List<RadarPing> pings, Vector2 origin, Vector2 target, bool wand)
	{
		int range = wand ? 500 : 400;
		Vector2 offset = target - origin;
		float distance = offset.Length() / NoitaScale.Px;
		if (!(distance > 10 && distance <= range)) return;
		pings.Add(new(wand ? "wand" : "item", distance > range * .5f ? "faint" :
			distance > range * .25f ? "medium" : "strong", origin + offset / distance * (wand ? 24 : 22)));
	}

	private static bool DiscoveryItem(Item item) => item.ModItem is SpellItem or NoitaThing || item.type is
		ItemID.LifeCrystal or ItemID.LifeFruit or ItemID.ManaCrystal or ItemID.Heart or ItemID.Star;
}
