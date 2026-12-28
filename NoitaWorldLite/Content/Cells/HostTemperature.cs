using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

/// <summary>The native pass on pixels owned by host ground, liquid or image bodies, between matter steps.</summary>
internal static class HostTemperature
{
	internal sealed class Batch
	{
		internal readonly HashSet<Point> Tiles = new();
		internal readonly List<GroundBites.Bite> Debris = new(1);
		internal int Detailed;
	}
	[ThreadStatic] private static Batch _batch;

	internal readonly struct Scope(Batch owner) : IDisposable
	{
		public void Dispose()
		{
			if (owner == null) return;
			_batch = null;
			GroundBites.SettleTiles(owner.Tiles);
		}
	}

	internal static Scope Begin()
	{
		if (_batch != null) return default;
		return new(_batch = new Batch());
	}

	internal static bool AllowsLiquid(int x, int y)
	{
		int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
		return SpellTerrain.CanWrite && WorldGen.InWorld(tx, ty, 2) &&
			MatterSystem.ChemistryAllowed(tx, ty) && TerrainProtection.CanDamageTile(tx, ty);
	}

	internal static bool React(int x, int y, int temperature, uint random)
	{
		if (!SpellTerrain.CanWrite || MatterSystem.World is not { } world || !TerrainProtection.AllowsSource()) return false;
		// A body's own material has priority even when that material does not react to this temperature.
		if (Multiplayer.TerrainPrediction.Simulating ? world.RigidAt(x, y) != null : BodyCells.TryCell(x, y, out _, out _))
			return BodyTemperature.React(x, y, temperature);
		int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
		if (!WorldGen.InWorld(tx, ty, 2)) return false;
		if (SpellTerrain.Liquids.LiquidAt(tx, ty, out byte amount) != 0 && amount >= WorldScale.LiquidPerPixel &&
			AllowsLiquid(x, y)) {
			ushort liquid = MatterSystem.LiquidMaterial(tx, ty);
			ushort product = world.TemperatureTarget(liquid, temperature, random);
			if (product != 0) {
				using var resource = CellCastOrigin.Enter(world.ActiveSources(CellCastOrigin.Current));
				if (world.TryConvertHostLiquidPixel(x, y, liquid, product)) return true;
			}
		}
		var foreground = new SpellTerrain.Foreground(tx, ty);
		if (!MatterSystem.ChemistryAllowed(tx, ty) ||
			(TerrainProtection.FromEnvironment && !TerrainProtection.CanDamageTile(tx, ty)) ||
			!foreground.Bitable(out ushort material) ||
			!WorldGen.CanKillTile(tx, ty) || !TileLoader.CanExplode(tx, ty)) return false;
		ulong bit = 1UL << ((y & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (x & WorldScale.TileMask));
		if ((foreground.Pixels & bit) == 0) return false;
		ushort target = world.TemperatureTarget(material, temperature, random);
		if (target == 0) return false;
		using var settle = SpellTerrain.Settle(world.ActiveSources(CellCastOrigin.Current), x, y, SpellTerrain.SettlementKind.Temperature);
		using var scope = Begin();
		GroundBites.Bite bite = GroundBites.Take(tx, ty, bit, ref _batch.Detailed);
		if (bite.Taken == 0) return false;
		bite.Material = material;
		_batch.Tiles.Add(new Point(tx, ty));
		// Only remove occupancy here. Re-reading the whole 64x64 chunk on every repeated ring visit is unnecessary.
		// Full framing, chunk refresh and tile replication happen once at the end of this conversion batch.
		if (world.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits) is { } chunk) {
			ulong remaining = TileSolids.SolidMask(tx, ty, out ushort current);
			int lx = tx * WorldScale.NoitaPixelsPerTile & CellChunk.Mask, ly = ty * WorldScale.NoitaPixelsPerTile & CellChunk.Mask;
			for (int b = 0; b < WorldScale.TileArea; b++)
				chunk.SetHostSolid(lx + (b & WorldScale.TileMask), ly + (b >> WorldScale.TileBits), (remaining >> b & 1) != 0, current);
			chunk.SolidVersion++;
			world.WakeAround(x, y, WorldScale.NoitaPixelsPerTile);
		}
		world.HostChanged(tx, ty);
		if (bite.Leftover != 0) {
			_batch.Debris.Clear();
			_batch.Debris.Add(bite);
			GroundBites.Scatter(_batch.Debris, blasted: false);
		}
		// Repeated visits in this very ring must see the liquid product, including a subsequent water -> steam step.
		return world.Set(x, y, target);
	}
}
