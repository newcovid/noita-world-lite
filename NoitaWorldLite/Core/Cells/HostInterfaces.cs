using System;
using System.Numerics;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// The host's own liquids (Terraria water / lava / honey / shimmer, one amount 0-255 per tile). They stay the
/// host's: the matter layer only borrows them while Noita matter disturbs them (lifting them into cells) and hands
/// resting Noita water / lava back (point 3). Called on the thread that runs <see cref="CellWorld.Step"/>.
/// </summary>
public interface ILiquidHost
{
	/// <summary>Liquid kind in tile (tx, ty): 0 none, 1 water, 2 lava, 3 honey, 4 shimmer; and its amount (0-255).</summary>
	byte LiquidAt(int tx, int ty, out byte amount);

	/// <summary>Sets the tile's liquid (kind 0 or amount 0 = none) and lets the host's liquid simulation know.</summary>
	void SetLiquid(int tx, int ty, byte kind, byte amount);

	/// <summary>
	/// The tile is one of the host's blocks, which its liquid can't pass: the liquid kept in it stays there, and the host's
	/// liquid beside it can't enter as a tile-wide amount. Cells can move through the pixels its shape leaves open.
	/// </summary>
	bool Sealed(int tx, int ty) => false;

	/// <summary>Native terrain that exchanges water through open pixels and retains its tile-wide transfer rules.</summary>
	bool WaterPassage(int tx, int ty) => false;

	/// <summary>
	/// Whether native terrain openings at (<paramref name="tx"/>, <paramref name="ty"/>) participate in host-liquid
	/// passage for <paramref name="kind"/> (1 water, 2 lava, 3 honey, 4 shimmer). Defaults to
	/// <see cref="WaterPassage(int, int)"/> so test hosts and display copies retain uniform slope/aperture behavior.
	/// </summary>
	bool LiquidPassage(int tx, int ty, byte kind) => WaterPassage(tx, ty);
}

/// <summary>A private display copy of host liquids. A display-only cell world may advance this copy when it has
/// no real tile writer. Implementations must never forward writes to the authoritative host.</summary>
public interface IDisplayLiquidHost : ILiquidHost { }

internal readonly record struct BarrelLiquidChange(int X, int Y, byte BeforeKind, byte Before,
	byte Kind, byte After, ulong SolidMask, bool Sealed);

/// <summary>The host can commit every raw destination together before publishing the usual notifications.</summary>
internal interface IBarrelLiquidHost
{
	bool TryWriteBarrelLiquid(CellWorld owner, System.ReadOnlySpan<BarrelLiquidChange> moves);
	void PublishBarrelLiquid(System.ReadOnlySpan<BarrelLiquidChange> moves);
}

/// <summary>
/// The host's tiles, for crystallization: a resting, nearly full block of tile-bound matter asks the host to place its
/// tile. Synchronous so the cells are only removed once the tile really exists (conservation: nothing lost, nothing
/// minted). Called on the thread that runs <see cref="CellWorld.Step"/>.
/// </summary>
public interface ITileHost
{
	/// <summary>Places the tile <paramref name="material"/> becomes at tile (tx, ty); false keeps the cells.</summary>
	bool Crystallize(int tx, int ty, ushort material);
}

/// <summary>
/// Optional host-tile durability lookup for external solid cells, keeping blast rays aligned with host progression gates
/// when a tile's mapped Noita material has lower durability than the host block itself.
/// </summary>
public interface ISolidDurabilityProvider
{
	/// <summary>Host durability of solid tile (tx, ty), or null to fall back to the mapped Noita material's durability.</summary>
	int? SolidDurability(int tx, int ty);
}

/// <summary>
/// Transfers sub-pixel (&lt; <see cref="WorldScale.LiquidPerPixel"/>) host liquid remainders out of a tile so resting
/// full 16/16 solid blocks can crystallize without losing liquid volume when open neighbors exist.
/// </summary>
public static class HostLiquidTransfer
{
	private static readonly (int DX, int DY)[] MergeOrder = { (0, -1), (-1, 0), (1, 0), (0, 1) };
	private static readonly (int DX, int DY)[] SpillOrder = { (0, 1), (-1, 0), (1, 0), (0, -1) };

	/// <summary>
	/// Clears a sub-pixel (&lt; <see cref="WorldScale.LiquidPerPixel"/>) host liquid remainder at (<paramref name="tx"/>, <paramref name="ty"/>).
	/// Returns false without modifying anything if the tile still holds at least one full cell of host liquid.
	/// When <paramref name="world"/> is supplied, candidate neighbors are also checked for foreign matter occupancy and
	/// remaining pixel capacity, and <see cref="CellWorld.HostChanged"/> is refreshed for every touched tile.
	/// </summary>
	public static bool TryEvictSubPixelRemainder(
		ILiquidHost liquids,
		int tx,
		int ty,
		Func<int, int, byte, bool> canReceive,
		CellWorld world = null,
		Action<int, int> beforeNeighborWrite = null,
		Action<int, int> afterNeighborWrite = null)
	{
		if (liquids == null)
			return true;
		byte kind = liquids.LiquidAt(tx, ty, out byte amount);
		if (amount == 0)
			return true;
		if (amount >= WorldScale.LiquidPerPixel)
			return false;
		if (kind != 0 && canReceive != null) {
			int remaining = amount;
			foreach (var (dx, dy) in MergeOrder) {
				if (remaining <= 0)
					break;
				int nx = tx + dx, ny = ty + dy;
				if (!canReceive(nx, ny, kind))
					continue;
				byte nKind = liquids.LiquidAt(nx, ny, out byte nAmt);
				if (nKind != kind || nAmt == 0 || nAmt >= byte.MaxValue)
					continue;
				int room = AvailableSubPixelRoom(world, nx, ny, kind, nAmt);
				if (room <= 0)
					continue;
				int give = Math.Min(remaining, room);
				beforeNeighborWrite?.Invoke(nx, ny);
				liquids.SetLiquid(nx, ny, kind, (byte)(nAmt + give));
				world?.HostChanged(nx, ny);
				afterNeighborWrite?.Invoke(nx, ny);
				remaining -= give;
			}
			if (remaining > 0) {
				foreach (var (dx, dy) in SpillOrder) {
					int nx = tx + dx, ny = ty + dy;
					if (!canReceive(nx, ny, kind))
						continue;
					liquids.LiquidAt(nx, ny, out byte nAmt);
					if (nAmt != 0)
						continue;
					int room = AvailableSubPixelRoom(world, nx, ny, kind, 0);
					if (room <= 0)
						continue;
					int give = Math.Min(remaining, room);
					beforeNeighborWrite?.Invoke(nx, ny);
					liquids.SetLiquid(nx, ny, kind, (byte)give);
					world?.HostChanged(nx, ny);
					afterNeighborWrite?.Invoke(nx, ny);
					remaining -= give;
					if (remaining <= 0)
						break;
				}
			}
		}
		liquids.SetLiquid(tx, ty, 0, 0);
		world?.HostChanged(tx, ty);
		return true;
	}

	/// <summary>
	/// Remaining liquid units (0..255) tile (<paramref name="tx"/>, <paramref name="ty"/>) can accept for
	/// <paramref name="liquidKind"/> in <paramref name="world"/>: returns 0 if any non-matching CellWorld material
	/// occupies the 4×4 block, otherwise subtracts solid pixels, current host liquid, and same-kind loose liquid cells.
	/// </summary>
	public static int AvailableSubPixelRoom(CellWorld world, int tx, int ty, byte liquidKind, int currentAmount)
	{
		if (world == null)
			return Math.Max(0, byte.MaxValue - currentAmount);
		int x0 = tx << WorldScale.TileBits, y0 = ty << WorldScale.TileBits;
		CellChunk c = world.GetChunk(x0 >> CellChunk.Bits, y0 >> CellChunk.Bits);
		ushort liquidMat = world.Rules != null && liquidKind < world.Rules.LiquidMaterial.Length
			? world.Rules.LiquidMaterial[liquidKind] : (ushort)0;
		int solidPixels = 0, ownLiquidCells = 0;
		if (c != null) {
			int bx = x0 & CellChunk.Mask, by = y0 & CellChunk.Mask;
			for (int ly = by; ly < by + WorldScale.NoitaPixelsPerTile; ly++) {
				int row = ly << CellChunk.Bits;
				for (int lx = bx; lx < bx + WorldScale.NoitaPixelsPerTile; lx++) {
					if (c.IsSolidAt(lx, ly))
						solidPixels++;
					if (c.Population == 0)
						continue;
					ushort m = c.ReadMaterial(row | lx);
					if (m == 0)
						continue;
					bool sameLiquid = m == liquidMat || (world.Rules != null && world.Rules.LiquidKind[m] == liquidKind);
					if (!sameLiquid)
						return 0;
					ownLiquidCells++;
				}
			}
		}
		else if (world.Solids?.SolidCells(tx, ty) is ulong solidMask) {
			solidPixels = BitOperations.PopCount(solidMask & WorldScale.FullTileMask);
		}
		int capacity = Math.Min(byte.MaxValue, (WorldScale.TileArea - solidPixels) * WorldScale.LiquidPerPixel);
		return Math.Max(0, capacity - currentAmount - ownLiquidCells * WorldScale.LiquidPerPixel);
	}
}
