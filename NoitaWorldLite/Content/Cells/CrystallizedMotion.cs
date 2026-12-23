using System;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

/// <summary>Host carriers retain native static/movable behavior and release movable matter when support changes.</summary>
internal static class CrystallizedMotion
{
	private readonly record struct Pending(int X, int Y, ushort Material);
	[ThreadStatic] private static Pending _placing;
	internal readonly struct Placement : IDisposable
	{
		private readonly Pending _before;
		internal Placement(int x, int y, ushort material) { _before = _placing; _placing = new(x, y, material); }
		public void Dispose() => _placing = _before;
	}
	internal static Placement BeginPlacement(int x, int y, ushort material) => new(x, y, material);
	private static bool Supported(int x, int y)
	{
		ulong below = TileSolids.SolidMask(x, y + 1, out _);
		const ulong top = (1UL << WorldScale.NoitaPixelsPerTile) - 1;
		return (below & top) == top;
	}
	internal static bool Frame(int x, int y, int type, ref bool noBreak)
	{
		if (MatterSystem.ReplacingTile) return true;
		bool placing = _placing.Material != 0 && _placing.X == x && _placing.Y == y;
		ushort material = placing ? _placing.Material : CrystallizedAppearance.MaterialOf(x, y, (ushort)type);
		if (material == 0 || !Main.tile[x, y].HasTile) return true;
		var rules = MatterSystem.Rules.Table;
		if (rules.Rigid[material] || rules.Static[material] || rules.Kind[material] == CellKind.Solid) {
			if (TileID.Sets.Falling[type] || Main.tileSand[type]) { noBreak = true; return false; }
			return true;
		}
		if (placing || Supported(x, y) || Main.tile[x, y].IsActuated) return true;
		if (Authority.IsOwner) Wake(x, y, material);
		return false;
	}
	private static void Wake(int x, int y, ushort material)
	{
		if (MatterSystem.World is not { } world) return;
		Tile tile = Main.tile[x, y];
		ushort type = tile.TileType;
		ulong mask = GroundBites.MaskOf(x, y, tile);
		uint[] colours = NoitaWorld.Content.World.NoitaTileData.VisualAt(x, y)?.AsSpan().ToArray();
		uint[] stains = NoitaWorld.Content.World.NoitaTileData.StainsAt(x, y)?.AsSpan().ToArray();
		var fragments = NoitaWorld.Content.World.NoitaTileData.FragmentsAt(x, y);
		uint skin = tile.TileColor != PaintID.None || tile.IsTileFullbright || tile.IsTileInvisible ?
			CellSkin.EncodeNative(type, tile.TileColor, tile.IsTileFullbright, tile.IsTileInvisible) : 0;
		tile.HasTile = false;
		tile.ClearBlockPaintAndCoating();
		GroundBites.Forget(x, y);
		CrystallizedAppearance.Forget(x, y);
		GroundClears.Mark(x, y, type);
		MatterSystem.TileChanged(x, y);
		for (int b = 0; b < WorldScale.TileArea; b++) {
			if ((mask >> b & 1) == 0) continue;
			int px = x * WorldScale.NoitaPixelsPerTile + (b & WorldScale.TileMask);
			int py = y * WorldScale.NoitaPixelsPerTile + (b >> WorldScale.TileBits);
			if (!world.Set(px, py, material)) throw new InvalidOperationException("native carrier release overlap");
			var chunk = world.GetChunk(px >> CellChunk.Bits, py >> CellChunk.Bits);
			int index = (py & CellChunk.Mask) * CellChunk.Size + (px & CellChunk.Mask);
			chunk.SetMade(index, colours?[b] ?? 0);
			chunk.SetFragment(index, fragments?[b] ?? default);
			chunk.SetStain(index, skin != 0 ? skin : stains?[b] ?? 0);
		}
		WorldGen.SquareTileFrame(x, y);
		if (Main.netMode == NetmodeID.Server) WorldReplication.TileChanged(x, y);
	}
}

public sealed class CrystallizedMotionTile : GlobalTile
{
	public override bool TileFrame(int i, int j, int type, ref bool resetFrame, ref bool noBreak) => CrystallizedMotion.Frame(i, j, type, ref noBreak);
}
