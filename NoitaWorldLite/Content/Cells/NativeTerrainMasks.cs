using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

/// <summary>Connected openings measured in the stock terrain atlas, in the same units as the matter grid.</summary>
internal static class NativeTerrainMasks
{
	private static FrozenDictionary<(short X, short Y, byte Variant), ushort>[] _openings;

	internal static void Load(byte[] data)
	{
		using var reader = new BinaryReader(new MemoryStream(data, writable: false));
		var byType = new Dictionary<(short X, short Y, byte Variant), ushort>[TileID.Count];
		while (reader.BaseStream.Position < reader.BaseStream.Length) {
			ushort type = reader.ReadUInt16();
			short x = reader.ReadInt16(), y = reader.ReadInt16();
			byte variant = reader.ReadByte();
			ushort open = reader.ReadUInt16();
			ulong solid = PixelMasks.Shape(System.Math.Min(variant, (byte)PixelMasks.Half));
			if (type >= byType.Length || variant > 6 || open == 0 || (open & ~solid) != 0 || open == solid || x < 0 || y < 0)
				throw new InvalidDataException("Native terrain aperture");
			(byType[type] ??= new()).Add((x, y, variant), open);
		}
		_openings = System.Array.ConvertAll(byType, frames => frames?.ToFrozenDictionary());
	}

	internal static bool UsesFrame(ushort type) => type < TileID.Count && _openings?[type] != null;

	internal static ulong Open(int x, int y, ushort type, short frameX, short frameY, int shape)
	{
		if (!UsesFrame(type) || shape is > PixelMasks.Solid and < PixelMasks.Half && TileID.Sets.HasSlopeFrames[type]) return 0;
		int variant = shape;
		if (shape == PixelMasks.Half) {
			if (!WorldGen.InWorld(x, y + 1)) variant = 6;
			else {
				Tile support = Main.tile[x, y + 1];
				if (!support.HasTile || !Main.tileSolid[support.TileType] || support.IsHalfBlock) variant = 6;
			}
		}
		return _openings[type].GetValueOrDefault((frameX, frameY, (byte)variant));
	}

	internal static ulong Open(int x, int y, Tile tile) => tile.HasUnactuatedTile ?
		Open(x, y, tile.TileType, tile.TileFrameX, tile.TileFrameY, tile.IsHalfBlock ? PixelMasks.Half : (int)tile.Slope) : 0;

	internal static ulong ForMatter(int x, int y, Tile tile)
	{
		if (!tile.HasUnactuatedTile || !UsesFrame(tile.TileType)) return 0;
		return Main.netMode == NetmodeID.MultiplayerClient ? WorldReplication.WaterAperture(x, y, tile) : Open(x, y, tile);
	}

	internal static bool HasBankFrame(int x, int y, Tile tile) => tile.HasUnactuatedTile && UsesFrame(tile.TileType) &&
		tile.TileFrameX >= 0 && tile.TileFrameY >= 0 && WorldGen.InWorld(x, y, 1) &&
		(HasLiquid(x, y, tile) || HasLiquid(x, y - 1, Main.tile[x, y - 1]) || HasLiquid(x - 1, y, Main.tile[x - 1, y]) ||
			HasLiquid(x + 1, y, Main.tile[x + 1, y]) || HasLiquid(x, y + 1, Main.tile[x, y + 1]));

	private static bool HasLiquid(int tx, int ty, Tile tile) => tile.LiquidAmount != 0 || HasPixelLiquid(tx, ty);

	private static bool HasPixelLiquid(int tx, int ty)
	{
		if (MatterSystem.World is not { Rules: { } rules } world) return false;
		CellChunk chunk = world.GetChunk(tx >> CellChunk.TileSideBits, ty >> CellChunk.TileSideBits);
		if (chunk == null || chunk.Population <= 0) return false;
		bool compact = chunk.IsCompacted;
		try {
			System.ReadOnlySpan<ushort> mat = chunk.ReadMaterials();
			if (mat.IsEmpty) return false;
			int bx = (tx & CellChunk.TileSideMask) << WorldScale.TileBits;
			int by = (ty & CellChunk.TileSideMask) << WorldScale.TileBits;
			CellKind[] kinds = rules.Table.Kind;
			byte[] liquidKinds = rules.LiquidKind;
			for (int ly = by; ly < by + WorldScale.NoitaPixelsPerTile; ly++) {
				int row = ly << CellChunk.Bits;
				for (int lx = bx; lx < bx + WorldScale.NoitaPixelsPerTile; lx++) {
					ushort m = mat[row | lx];
					if (m != 0 && (kinds[m] == CellKind.Liquid || liquidKinds[m] > 0))
						return true;
				}
			}
			return false;
		}
		finally {
			if (compact) chunk.CompactCells();
		}
	}

	// Headless world loading leaves ordinary frames unset; only initialize banks reached by the live liquid scan.
	internal static void FrameWaterBank(int x, int y)
	{
		EnsureFrame(x, y);
		EnsureFrame(x - 1, y);
		EnsureFrame(x + 1, y);
		EnsureFrame(x, y + 1);
		EnsureFrame(x, y - 1);

		static void EnsureFrame(int tx, int ty)
		{
			if (!WorldGen.InWorld(tx, ty, 1)) return;
			Tile tile = Main.tile[tx, ty];
			if (!tile.HasUnactuatedTile || !UsesFrame(tile.TileType) || tile.TileFrameX >= 0 && tile.TileFrameY >= 0) return;
			WorldGen.TileFrame(tx, ty, resetFrame: true);
			if (tile.TileFrameX < 0 || tile.TileFrameY < 0) return;
			if (Open(tx, ty, tile) != 0) MatterSystem.TileChanged(tx, ty);
			WorldReplication.TileChanged(tx, ty);
		}
	}
}

public sealed class NativeWaterBankFraming : GlobalTile
{
	public override bool TileFrame(int i, int j, int type, ref bool resetFrame, ref bool noBreak)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient && NativeTerrainMasks.UsesFrame((ushort)type)) {
			Tile tile = Main.tile[i, j];
			if (WorldReplication.TryWaterBankTile(i, j, tile, out var projected) &&
				(projected.Native & TileProjection.NativeWaterBankFrame) != 0) {
				tile.TileFrameNumber = projected.NativeWaterFrameVariation;
				resetFrame = false;
			}
		}
		return true;
	}
}
