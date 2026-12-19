using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.World;

/// <summary>Terraria tile-count windows around fixed world positions, shared by simulation and spatial dust.</summary>
internal sealed class BiomeRegionScan
{
	private const int MaxScanSide = 256;
	private Rectangle _area;
	private int _scanWidth, _scanHeight, _stride;
	private Counts[] _prefix = [];

	internal static bool TryGetArea(Rectangle points, out Rectangle area)
	{
		area = default;
		int width = Main.buffScanAreaWidth, height = Main.buffScanAreaHeight;
		if (Main.remixWorld || width is < 1 or > MaxScanSide || height is < 1 or > MaxScanSide)
			return false;
		int left = points.Left - width / 2, top = points.Top - height / 2;
		area = Bounds(left, top, points.Right - 1 - width / 2 + width, points.Bottom - 1 - height / 2 + height);
		return Main.netMode != NetmodeID.MultiplayerClient || area.Width == 0 || area.Height == 0 ||
			Main.sectionManager?.TilesLoaded(area.Left, area.Top, area.Right - 1, area.Bottom - 1) == true;
	}

	internal void Scan(Rectangle area)
	{
		_area = area;
		_scanWidth = Main.buffScanAreaWidth;
		_scanHeight = Main.buffScanAreaHeight;
		_stride = area.Width + 1;
		int length = _stride * (area.Height + 1);
		if (_prefix.Length < length) _prefix = new Counts[length];
		Array.Clear(_prefix, 0, _stride);
		for (int y = area.Top; y < area.Bottom; y++) {
			int row = (y - area.Top + 1) * _stride;
			_prefix[row] = default;
			Counts sum = default;
			for (int x = area.Left; x < area.Right; x++) {
				Tile tile = Main.tile[x, y];
				if (tile.HasTile) {
					int id = tile.TileType;
					if (!TileID.Sets.isDesertBiomeSand[id] || !WorldGen.oceanDepths(x, y))
						sum += new Counts(TileID.Sets.SnowBiome[id], TileID.Sets.MushroomBiome[id], TileID.Sets.JungleBiome[id],
							TileID.Sets.SandBiome[id], TileID.Sets.DungeonBiome[id]);
				}
				int i = row + x - area.Left + 1;
				_prefix[i] = _prefix[i - _stride] + sum;
			}
		}
	}

	internal BiomeRegion At(int x, int y)
	{
		if ((uint)x >= (uint)Main.maxTilesX || (uint)y >= (uint)Main.maxTilesY) return BiomeRegion.None;
		int sx = x - _scanWidth / 2, sy = y - _scanHeight / 2;
		Rectangle scan = Bounds(sx, sy, sx + _scanWidth, sy + _scanHeight);
		int a = (scan.Top - _area.Top) * _stride + scan.Left - _area.Left;
		int b = a + scan.Height * _stride;
		Counts count = _prefix[b + scan.Width] - _prefix[b] - _prefix[a + scan.Width] + _prefix[a];
		bool surface = y < Main.worldSurface;
		return count.Dungeon >= 250 && !surface && Main.wallDungeon[Main.tile[x, y].WallType] ? BiomeRegion.Crypt
			: y >= Main.UnderworldLayer ? BiomeRegion.LavaLake
			: count.Snow >= SceneMetrics.SnowTileThreshold ? (surface ? BiomeRegion.Winter : BiomeRegion.WinterCaves)
			: count.Mushroom >= SceneMetrics.MushroomTileThreshold ? BiomeRegion.FungiCave
			: count.Jungle >= SceneMetrics.JungleTileThreshold ? BiomeRegion.Rainforest
			: count.Sand >= SceneMetrics.DesertTileThreshold ? BiomeRegion.Desert
			: y >= Main.rockLayer ? BiomeRegion.ExcavationSite
			: !surface ? BiomeRegion.CoalMine : BiomeRegion.None;
	}

	internal static BiomeRegion FromPlayer(Player player) => player switch {
		{ ZoneDungeon: true } => BiomeRegion.Crypt,
		{ ZoneUnderworldHeight: true } => BiomeRegion.LavaLake,
		{ ZoneSnow: true, ZoneOverworldHeight: true } => BiomeRegion.Winter,
		{ ZoneSnow: true } => BiomeRegion.WinterCaves,
		{ ZoneGlowshroom: true } => BiomeRegion.FungiCave,
		{ ZoneJungle: true } => BiomeRegion.Rainforest,
		{ ZoneDesert: true } or { ZoneUndergroundDesert: true } => BiomeRegion.Desert,
		{ ZoneRockLayerHeight: true } => BiomeRegion.ExcavationSite,
		{ ZoneDirtLayerHeight: true } => BiomeRegion.CoalMine,
		_ => BiomeRegion.None,
	};

	private static Rectangle Bounds(int left, int top, int right, int bottom)
	{
		left = Math.Clamp(left, 0, Main.maxTilesX);
		top = Math.Clamp(top, 0, Main.maxTilesY);
		return new Rectangle(left, top, Math.Clamp(right, left, Main.maxTilesX) - left,
			Math.Clamp(bottom, top, Main.maxTilesY) - top);
	}

	private readonly record struct Counts(int Snow, int Mushroom, int Jungle, int Sand, int Dungeon)
	{
		public static Counts operator +(Counts a, Counts b) => new(a.Snow + b.Snow, a.Mushroom + b.Mushroom,
			a.Jungle + b.Jungle, a.Sand + b.Sand, a.Dungeon + b.Dungeon);
		public static Counts operator -(Counts a, Counts b) => new(a.Snow - b.Snow, a.Mushroom - b.Mushroom,
			a.Jungle - b.Jungle, a.Sand - b.Sand, a.Dungeon - b.Dungeon);
	}
}
