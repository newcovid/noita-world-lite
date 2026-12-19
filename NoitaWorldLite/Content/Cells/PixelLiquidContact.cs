using System;
using Microsoft.Xna.Framework;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Cells;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

/// <summary>Feeds moving pixel liquids into Terraria's own swimming, lava, honey and shimmer paths.</summary>
public sealed class PixelLiquidContact : ModSystem
{
	public override void Load()
	{
		On_Collision.WetCollision += WetCollision;
		On_Collision.LavaCollision += LavaCollision;
		On_Collision.DrownCollision += DrownCollision;
		IL_Player.UpdateBuffs += ShimmerSolidCheck;
	}
	public override void Unload()
	{
		On_Collision.WetCollision -= WetCollision;
		On_Collision.LavaCollision -= LavaCollision;
		On_Collision.DrownCollision -= DrownCollision;
		IL_Player.UpdateBuffs -= ShimmerSolidCheck;
	}
	internal static CellWorld View => MatterSystem.World ?? ClientMatter.World;
	public static LiquidContact.Sample Read(Rectangle area, bool includeHost = false, bool localPlayer = false)
	{
		bool localView = Main.netMode == NetmodeID.MultiplayerClient && (localPlayer || PredictedPlayerCollision.ReadingOwner) &&
			TerrainPrediction.PlayerMatterAt != null;
		return LiquidContact.Read(View,
		(int)Math.Floor(area.Left / (double)WorldScale.WorldPixelsPerNoitaPixel), (int)Math.Floor(area.Top / (double)WorldScale.WorldPixelsPerNoitaPixel),
		(int)Math.Floor((area.Right - 1) / (double)WorldScale.WorldPixelsPerNoitaPixel), (int)Math.Floor((area.Bottom - 1) / (double)WorldScale.WorldPixelsPerNoitaPixel),
		includeHost, !localView ? null : includeHost ? TerrainPrediction.PlayerCellWorld : TerrainPrediction.PlayerCellWorld);
	}

	private static bool WetCollision(On_Collision.orig_WetCollision orig, Vector2 position, int width, int height)
	{
		bool native = orig(position, width, height);
		// Terraria tests the central ten pixels and the middle half-height, rather than the feet alone.
		int w = Math.Min(10, width), h = height / 2;
		var sample = Read(new Rectangle((int)(position.X + width / 2f - w / 2f),
			(int)(position.Y + height / 2f - h / 2f), w, h));
		Collision.honey |= sample.Honey;
		Collision.shimmer |= sample.Shimmer;
		return native || sample.Cells > 0;
	}
	private static bool LavaCollision(On_Collision.orig_LavaCollision orig, Vector2 position, int width, int height) =>
		orig(position, width, height) || Read(new Rectangle((int)position.X, (int)position.Y, width, height)).Lava;

	private static bool DrownCollision(On_Collision.orig_DrownCollision orig, Vector2 position, int width, int height,
		float gravity, bool includeSlopes)
	{
		if (orig(position, width, height, gravity, includeSlopes))
			return true;
		// Match the native head rectangle, including reversed gravity. Terraria handles the oxygen
		// timer, water breathing, and the distinct rules for lava and shimmer after this check.
		int headWidth = Math.Min(10, width);
		var liquid = Read(new Rectangle((int)(position.X + width / 2 - headWidth / 2),
			(int)(position.Y - 2 + (gravity == -1f ? height / 2 - 6 : 0)), headWidth, Math.Min(12, height)));
		return liquid.Water || liquid.Honey;
	}

	private static void ShimmerSolidCheck(ILContext il)
	{
		// Terraria keeps the shimmer buff while the local player is still inside foreground after leaving the liquid.
		var cursor = new ILCursor(il);
		if (!cursor.TryGotoNext(i => i.MatchCall<WorldGen>(nameof(WorldGen.SolidTile3)))) {
			NoitaWorldMod.Instance.Logger.Warn("Could not extend the host shimmer exit check to loose matter.");
			return;
		}
		cursor.Remove();
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.EmitDelegate<Func<int, int, Player, bool>>(ShimmerOverlapsSolid);
	}

	private static bool ShimmerOverlapsSolid(int tileX, int tileY, Player player)
	{
		if (WorldGen.SolidTile3(tileX, tileY)) return true;
		if (!player.shimmering || LooseFootingContacts.World is not { } world) return false;
		const int tile = WorldScale.TileWorldPixels, pixel = WorldScale.WorldPixelsPerNoitaPixel;
		Rectangle overlap = Rectangle.Intersect(player.Hitbox, new(tileX * tile, tileY * tile, tile, tile));
		if (overlap.Width == 0 || overlap.Height == 0) return false;
		bool privateView = Main.netMode == NetmodeID.MultiplayerClient && TerrainPrediction.PlayerMatterAt != null;
		for (int y = overlap.Top / pixel; y <= (overlap.Bottom - 1) / pixel; y++)
			for (int x = overlap.Left / pixel; x <= (overlap.Right - 1) / pixel; x++)
				if (LooseFooting.CharacterContact(world, x, y, privateView ? TerrainPrediction.PlayerCellWorld : null)) return true;
		return false;
	}
}

public sealed class PixelLiquidPlayer : ModPlayer
{
	private PlayerLiquidMotion _motion;
	private Vector2 _entryVelocity;
	public int LastSplashCells { get; private set; }
	public override void OnEnterWorld() => ResetMotion();
	public override void OnRespawn() => ResetMotion();
	private void ResetMotion() { _motion = new((uint)Main.rand.Next()); LastSplashCells = 0; }
	public override void PreUpdate()
	{
		_entryVelocity = Player.velocity;
		// Fall damage runs before Terraria's wet check. Clear its accumulated distance as soon as liquid is touched.
		if (!Player.dead && PixelLiquidContact.Read(Player.Hitbox, includeHost: true, localPlayer: Player.whoAmI == Main.myPlayer).Cells > 0)
			Player.fallStart = Player.fallStart2 = (int)(Player.position.Y / WorldScale.TileWorldPixels);
	}
	public override void PostUpdate()
	{
		LastSplashCells = 0;
		if (Player.dead || Player.ghost) { _motion = default; return; }
		var sample = PixelLiquidContact.Read(Player.Hitbox, includeHost: true, localPlayer: Player.whoAmI == Main.myPlayer);
		if (sample.Cells > 0) {
			Player.fallStart = Player.fallStart2 = (int)(Player.position.Y / WorldScale.TileWorldPixels);
			// Terraria's shimmer buff additionally reads a tile at the head. Moving shimmer has no tile yet.
			if (sample.Shimmer && Player.whoAmI == Main.myPlayer && !Player.shimmerImmune &&
				Player.position.Y / WorldScale.TileWorldPixels < Main.maxTilesY - 200 &&
				PixelLiquidContact.Read(new Rectangle((int)Player.Center.X - 2, (int)Player.position.Y, 4, 4), localPlayer: true).Shimmer)
				Player.AddBuff(BuffID.Shimmer, 60);
		}
		if (MatterSystem.World is { } world) {
			const int scale = WorldScale.WorldPixelsPerNoitaPixel;
			bool grounded = sample.Cells > 0 && Player.velocity.Y == 0 && Supported(world);
			LastSplashCells = _motion.Step(world, Player.Center.X / scale, Player.Center.Y / scale,
				_entryVelocity.X * (WorldScale.TicksPerSecondF / scale), _entryVelocity.Y * (WorldScale.TicksPerSecondF / scale), grounded,
				buoyancyOffsetY: Player.gravDir < 0 ? 7 : -7);
		}
	}

	private bool Supported(CellWorld world)
	{
		int y = Player.gravDir < 0 ? Player.Hitbox.Top - 1 : Player.Hitbox.Bottom;
		if (Collision.SolidCollision(new Vector2(Player.position.X, y), Player.width, 1,
			acceptTopSurfaces: Player.gravDir > 0 && !Player.controlDown)) return true;
		const int scale = WorldScale.WorldPixelsPerNoitaPixel;
		for (int x = Player.Hitbox.Left / scale; x <= (Player.Hitbox.Right - 1) / scale; x++)
			if (LooseFooting.Holds(world, x, y / scale)) return true;
		return false;
	}
}
