using System;
using System.Numerics;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// Where a host tile's resting liquid sits among the tile's native cells (point 3): its amount (0-255) fills about
/// as many cells as that much matter (<see cref="WorldScale.LiquidPerPixel"/> a cell), bottom-up over the cells the
/// tile's solid shape leaves free, a row at a time (<see cref="Occupied"/>). Lifting into cells, flowing out and
/// the cells it holds others out of use this; the displayed surface uses fractional coverage (<see
/// cref="Surface"/>).
/// </summary>
public static class HostLiquid
{
	/// <summary>How many fixed shuffles of a row <see cref="RowOrderAt"/> picks from.</summary>
	public const int OrderCount = 64;

	private static readonly byte[][] Orders = BuildOrders();

	private static byte[][] BuildOrders()
	{
		var orders = new byte[OrderCount][];
		for (int k = 0; k < OrderCount; k++) {
			var order = new byte[WorldScale.NoitaPixelsPerTile];
			for (int i = 0; i < order.Length; i++)
				order[i] = (byte)i;
			for (int i = order.Length - 1; i > 0; i--) {
				int j = (int)(Mix(k, i, 0x0D3E) % (uint)(i + 1));
				(order[i], order[j]) = (order[j], order[i]);
			}
			orders[k] = order;
		}
		return orders;
	}

	private static uint Mix(int a, int b, int c)
	{
		uint h = (uint)a * 0x9E3779B1u ^ (uint)b * 0x85EBCA77u ^ (uint)c * 0xC2B2AE3Du;
		h ^= h >> 15;
		h *= 0x2C1B3C6Du;
		h ^= h >> 12;
		return h;
	}

	/// <summary>
	/// The order tile (tx, ty)'s liquid fills a row it only partly fills: one of <see cref="OrderCount"/> fixed shuffles,
	/// picked by the tile's place. The cells over a level surface lie scattered along it, as Noita's last row of a pool does.
	/// </summary>
	public static ReadOnlySpan<byte> RowOrderAt(int tx, int ty) => Orders[Mix(tx, ty, 0x51A7) % OrderCount];

	/// <summary>The cells of a row a liquid fills first when it only partly fills the row: from the middle outwards.</summary>
	public static readonly int[] RowOrder = BuildRowOrder();

	private static int[] BuildRowOrder()
	{
		var order = new int[WorldScale.NoitaPixelsPerTile];
		for (int i = 0; i < order.Length; i++)
			order[i] = i;
		float mid = (WorldScale.NoitaPixelsPerTile - 1) / 2f;
		Array.Sort(order, (a, b) => Math.Abs(a - mid) != Math.Abs(b - mid) ? Math.Abs(a - mid).CompareTo(Math.Abs(b - mid)) : a.CompareTo(b));
		return order;
	}

	/// <summary>
	/// Cells a tile's liquid amount fills, to the nearest cell. A tile with no room for a cell's worth more (from 240) fills
	/// them all: a cell left free there would take liquid the tile can't hold.
	/// </summary>
	public static int Cells(int amount) => amount > 255 - WorldScale.LiquidPerPixel ? WorldScale.TileArea : (amount * WorldScale.TileArea + 128) >> 8;

	/// <summary>
	/// The cells (bit ly × side + lx) a tile's liquid fills, given which of them are solid: bottom-up over the free ones, a
	/// row at a time. The top row is filled whole when the liquid fills half of it or more and left empty below that, so a
	/// level pool has a flat surface; filled from the middle out, it showed as teeth all along a pool's top, and changed
	/// shape with every few units the pool moved (2026-10-17). Less than half of the lowest free row is a film, shown as
	/// those cells from the middle out, so a little liquid is never out of sight. More liquid than free cells fills them all.
	/// </summary>
	public static ulong Occupied(ulong solid, int amount)
	{
		int left = Cells(amount);
		ulong mask = 0;
		const int side = WorldScale.NoitaPixelsPerTile;
		bool any = false;
		for (int ly = side - 1; ly >= 0 && left > 0; ly--) {
			ulong row = 0;
			int free = 0;
			for (int lx = 0; lx < side; lx++)
				if ((solid >> (ly * side + lx) & 1) == 0) {
					row |= 1UL << (ly * side + lx);
					free++;
				}
			if (free == 0)
				continue;
			if (left >= free) {
				mask |= row;
				left -= free;
				any = true;
				continue;
			}
			if (any || left * 2 >= free) {
				if (left * 2 >= free)
					mask |= row;
				break;
			}
			// a film on the lowest free row
			foreach (int lx in RowOrder) {
				int bit = ly * side + lx;
				if ((solid >> bit & 1) != 0)
					continue;
				mask |= 1UL << bit;
				if (--left == 0)
					break;
			}
			break;
		}
		return mask;
	}

	/// <summary>Display coverage only: fill open rows from the bottom, with even fractional coverage of the last row.</summary>
	public static (ulong Full, ulong Edge, float Coverage) Surface(ulong solid, int amount)
	{
		ulong open = WorldScale.FullTileMask & ~solid;
		// The bridge counts 240–255 as full. Reach full coverage at the same threshold so stacked tiles join.
		if (amount > 255 - WorldScale.LiquidPerPixel)
			return (open, 0, 0f);
		ulong full = 0;
		for (int y = WorldScale.NoitaPixelsPerTile - 1; y >= 0 && amount > 0; y--) {
			ulong row = open & (WorldScale.TileRowMask << (y * WorldScale.NoitaPixelsPerTile));
			int capacity = BitOperations.PopCount(row) * WorldScale.LiquidPerPixel;
			if (y == 0 && open == WorldScale.FullTileMask)
				capacity -= WorldScale.LiquidPerPixel;
			if (amount < capacity)
				return (full, row, amount / (float)capacity);
			full |= row;
			amount -= capacity;
		}
		return (full, 0, 0f);
	}

	/// <summary>
	/// The discrete Noita-style surface used to compare the layout of a settled pool: as many cells as the amount is worth
	/// (<see cref="Cells"/>), bottom-up over the free ones, a row it only partly fills in the tile's own order
	/// (<see cref="RowOrderAt"/>), so the cells over a level pool's whole rows show scattered along it as Noita's do.
	/// <see cref="Occupied"/> rounds that row for flowing; the two differ only in a tile's top row.
	/// </summary>
	public static ulong Drawn(ulong solid, int amount, int tx, int ty)
	{
		int left = Cells(amount);
		ulong mask = 0;
		const int side = WorldScale.NoitaPixelsPerTile;
		for (int ly = side - 1; ly >= 0 && left > 0; ly--) {
			ulong row = 0;
			int free = 0;
			for (int lx = 0; lx < side; lx++)
				if ((solid >> (ly * side + lx) & 1) == 0) {
					row |= 1UL << (ly * side + lx);
					free++;
				}
			if (free == 0)
				continue;
			if (left >= free) {
				mask |= row;
				left -= free;
				continue;
			}
			foreach (byte lx in RowOrderAt(tx, ty)) {
				int bit = ly * side + lx;
				if ((solid >> bit & 1) != 0)
					continue;
				mask |= 1UL << bit;
				if (--left == 0)
					break;
			}
			break;
		}
		return mask;
	}
}
