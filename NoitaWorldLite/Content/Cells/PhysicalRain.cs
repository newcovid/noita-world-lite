using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using Terraria;
using Terraria.GameContent.Events;
using Terraria.ID;

namespace NoitaWorld.Content.Cells;

/// <summary>Admits a bounded amount of collectable precipitation on the authoritative matter clock.</summary>
internal sealed class PhysicalRain
{
	private const int StormLimit = 512;
	private const int MinInterval = 8;
	private const int MaxInterval = 64;
	private const int ViewHalfWidth = 128;
	private const int SurfaceAllowance = 68;
	private const int SkyTile = 3;
	private const int Side = WorldScale.NoitaPixelsPerTile;
	private const ulong FirstColumn = WorldScale.FullTileMask / ((1UL << Side) - 1);
	private readonly List<Point> _regions = new();
	private readonly HashSet<int> _regionKeys = new();
	private readonly Dictionary<int, (Point Center, long Until, bool Snow)> _snowZones = new();
	private int _nextRegion;
	private long _nextAttempt;
	private bool _raining;
	internal int AcceptedThisStorm { get; private set; }
	internal int StormNumber { get; private set; }
	internal bool StormSlush => SnowParticle.Slush(Main.worldID, StormNumber);
	internal bool SnowStreaks { get; private set; }

	internal static string RareRainMaterial(int worldId, int storm) =>
		RareRainMaterial(worldId, storm, bloodMoon: false);

	internal static string RareRainMaterial(int worldId, int storm, bool bloodMoon)
	{
		// init.lua tests the rarest materials first, using a separate draw for each entry.
		if (CellWorld.Hash(worldId, storm, 0x341) % WeatherAndPowderPolicy.RareRainRollDenominator == 0)
			return "slime";
		if (CellWorld.Hash(worldId, storm, 0x342) % WeatherAndPowderPolicy.RareRainRollDenominator < 2)
			return "acid";
		return CellWorld.Hash(worldId, storm, 0x343) % WeatherAndPowderPolicy.RareRainRollDenominator < WeatherAndPowderPolicy.BloodRainPerTenThousand(bloodMoon) ? "blood" : null;
	}

	internal void Reset()
	{
		_regions.Clear();
		_regionKeys.Clear();
		_snowZones.Clear();
		_nextRegion = AcceptedThisStorm = StormNumber = 0;
		_nextAttempt = 0;
		_raining = false;
	}

	// Terraria snapshots its weather before tModLoader captures this data. Preserve the last wet budget
	// through a dry transition so a save made on that boundary can reopen the same capped storm.
	internal (int Accepted, int Wait, int Storm) Capture(long frame) =>
		(AcceptedThisStorm, (int)Math.Clamp(_nextAttempt - frame, 0, MaxInterval), StormNumber);

	internal void Restore(long frame, int accepted, int wait, int storm)
	{
		// The native weather is finalized after mod world data loads. Tick reconciles the restored budget.
		AcceptedThisStorm = Math.Clamp(accepted, 0, StormLimit);
		_nextAttempt = frame + Math.Clamp(wait, 0, MaxInterval);
		StormNumber = Math.Max(0, storm);
		SnowStreaks = SnowParticle.Streaks(Main.worldID);
		_raining = AcceptedThisStorm > 0 || wait > 0 || StormNumber > 0;
	}

	internal void Tick(CellWorld world)
	{
		if (!Main.raining) {
			_raining = false;
			return;
		}
		if (!_raining) {
			AcceptedThisStorm = _nextRegion = 0;
			_nextAttempt = world.Frame;
			StormNumber = StormNumber == int.MaxValue ? 1 : StormNumber + 1;
			SnowStreaks = SnowParticle.Streaks(Main.worldID);
			_snowZones.Clear();
			_raining = true;
		}
		bool rain = NoitaWorldConfig.PhysicalRain, snow = NoitaWorldConfig.PhysicalSnow;
		bool rare = NoitaWorldConfig.PhysicalRareRain;
		float strength = Main.maxRaining;
		if ((!rain && !snow && !rare) || !float.IsFinite(strength) || strength <= 0 || AcceptedThisStorm >= StormLimit || world.Frame < _nextAttempt ||
			world.Homeless >= CellWorld.MaxHomeless / 2)
			return;
		int interval = (int)MathF.Ceiling(MinInterval / Math.Clamp(strength, (float)MinInterval / MaxInterval, 1f));
		_nextAttempt = world.Frame + interval;
		string rareMaterial = rare ? RareRainMaterial(Main.worldID, StormNumber, Main.bloodMoon) : null;
		string rainMaterial = rareMaterial ?? (rain ? "water" : null);
		if (rainMaterial == null && !snow)
			return;
		bool checkSnow = snow || rareMaterial != null;
		_regions.Clear();
		_regionKeys.Clear();
		foreach (Player player in Main.ActivePlayers) {
			if (player.dead || (!checkSnow && player.ZoneSnow))
				continue;
			var (x, y) = Matter.Cell(player.Center);
			if (y <= (int)(Main.worldSurface * Side) + SurfaceAllowance && _regionKeys.Add(x >> CellChunk.Bits))
				_regions.Add(new(x, y));
		}
		if (_regions.Count == 0)
			return;
		int slot = _nextRegion % _regions.Count;
		_nextRegion = slot + 1;
		Point focus = _regions[slot];
		bool cold = checkSnow && SnowAt(focus, world.Frame);
		bool winter = snow && cold && !Main.remixWorld && focus.Y < Main.worldSurface * Side;
		string material = winter ? (StormSlush ? "slush" : "snow") : cold ? null : rainMaterial;
		if (material != null && TryEmit(world, focus, material, winter))
			AcceptedThisStorm++;
	}

	private bool SnowAt(Point focus, long frame)
	{
		Point center = new(focus.X >> WorldScale.TileBits, focus.Y >> WorldScale.TileBits);
		int key = focus.X >> CellChunk.Bits;
		if (_snowZones.TryGetValue(key, out var cached) && frame < cached.Until &&
			Math.Abs(cached.Center.X - center.X) <= 4 && Math.Abs(cached.Center.Y - center.Y) <= 4)
			return cached.Snow;

		// The server owns the tiles. Player biome flags on a dedicated server arrive from clients.
		int left = center.X - Main.buffScanAreaWidth / 2, top = center.Y - Main.buffScanAreaHeight / 2;
		int right = Math.Min(Main.maxTilesX, left + Main.buffScanAreaWidth);
		int bottom = Math.Min(Main.maxTilesY, top + Main.buffScanAreaHeight);
		int threshold = SceneMetrics.SnowTileThreshold, score = 0;
		for (int x = Math.Max(0, left); x < right && score < threshold; x++)
			for (int y = Math.Max(0, top); y < bottom && score < threshold; y++) {
				Tile tile = Main.tile[x, y];
				if (tile.HasTile)
					score += TileID.Sets.SnowBiome[tile.TileType];
			}
		bool snowy = score >= threshold;
		_snowZones[key] = (center, frame + 60, snowy);
		return snowy;
	}

	private bool TryEmit(CellWorld world, Point focus, string name, bool winter)
	{
		ushort material = world.Rules.Id(name);
		CellKind kind = name == "snow" ? CellKind.Powder : CellKind.Liquid;
		if (material == 0 || world.M.Kind[material] != kind || !world.Particles.HasCapacity(material) ||
			(name == "water" && world.Rules.LiquidKind[material] != 1))
			return false;
		uint sample = CellWorld.Hash(focus.X, focus.Y, (int)world.Frame);
		if (!winter && name == "water" && NoitaWorldConfig.PhysicalRareRain &&
			WeatherAndPowderPolicy.ShouldUpgradeToBloodMoonDrop(sample >> 16, Main.bloodMoon)) {
			ushort bloodMat = world.Rules.Id("blood");
			if (bloodMat != 0 && world.M.Kind[bloodMat] == CellKind.Liquid && world.Particles.HasCapacity(bloodMat)) {
				name = "blood";
				material = bloodMat;
			}
		}
		int x = focus.X + (int)(sample % (2 * ViewHalfWidth)) - ViewHalfWidth;
		// Enter from near the top of the particle update rectangle, above the usual game view.
		int height = Math.Min(world.ParticleView.Height / 2 - 6, (MatterSystem.RangeY - 1) * Side);
		int y = Math.Max(SkyTile * Side, focus.Y - height);
		int tileX = x >> WorldScale.TileBits, tileY = y >> WorldScale.TileBits;
		if (!WorldGen.InWorld(tileX, tileY, SkyTile) || !MatterSystem.InRange(x >> CellChunk.Bits, y >> CellChunk.Bits) ||
			TerrainProtection.IsBuilding(tileX, tileY))
			return false;
		world.MaterialAt(x, y, out bool occupied);
		if (occupied || !SkyExposed(world, x, y, tileX, tileY))
			return false;

		float speedRoll = ((sample >> 8) & 0xFFFF) / 65535f;
		float vertical = (winter ? 30f + 30f * speedRoll : 200f + 20f * speedRoll) / NoitaScale.TicksPerSecondF;
		bool sandstorm = Sandstorm.Happening;
		float horizontal = WeatherAndPowderPolicy.RainHorizontalVelocity(Main.windSpeedCurrent, winter, sandstorm, NoitaScale.TicksPerSecondF);
		float windGravityX = WeatherAndPowderPolicy.RainWindGravityX(Main.windSpeedCurrent, winter, sandstorm);
		bool textured = winter || (name != "water" && world.Rules.Defs[world.Rules.EffectiveOf(material)].Graphics?.Attribute("texture_file") != null);
		ushort texel = textured ? SnowParticle.Sample(CellWorld.Hash(x, y, (int)world.Frame ^ 0x33f1)) : (ushort)0;
		bool onGrid = name == "water" ? (sample >> 24 & 3) == 0 : sample % 101 >= 75;
		world.Particles.Add(x + .5f, y + .5f, horizontal, vertical, material, NoitaScale.NoitaGravityToTick(winter ? 10f : 200f),
			bounces: !winter, drawLong: !winter || SnowStreaks, drawOnGrid: onGrid,
			useMaterialAlpha: true, weatherTexel: texel, gravityX: windGravityX);
		return true;
	}

	private static bool SkyExposed(CellWorld world, int x, int y, int tileX, int tileY)
	{
		ulong column = FirstColumn << (x & WorldScale.TileMask);
		ulong above = (1UL << (((y & WorldScale.TileMask) + 1) * Side)) - 1;
		if ((TileSolids.SolidMask(tileX, tileY, out _) & column & above) != 0)
			return false;
		for (int row = tileY - 1; row >= 0; row--)
			if ((TileSolids.SolidMask(tileX, row, out _) & column) != 0)
				return false;
		if (BodyCells.LastPixels > 0)
			for (int row = y - 1; row >= 0; row--)
				if (world.IsExternalSolid(x, row))
					return false;
		return world.RayCells(x + .5f, y + .5f, x + .5f, .5f) < 0;
	}
}
