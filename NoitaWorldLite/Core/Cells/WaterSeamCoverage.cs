using System;
using System.Numerics;

namespace NoitaWorld.Core.Cells;

/// <summary>Subcell coverage and source-liquid propagation used only by the shoreline renderer.</summary>
internal static class WaterSeamCoverage
{
	internal const int Side = WorldScale.TileWorldPixels;
	private const int Step = WorldScale.WorldPixelsPerNoitaPixel;
	private const int Grid = WorldScale.NoitaPixelsPerTile;

	[Flags]
	internal enum SeamFlags : byte
	{
		None = 0,
		/// <summary>Self-lit / emissive liquid (glowing material or burning cell); drawn unlit in fallback mode.</summary>
		Emissive = 1 << 0,
		/// <summary>Non-emissive Terraria host liquid (Water, Honey, non-glowing Shimmer); writes B=255 in the scene liquid mask.</summary>
		HostOwned = 1 << 1,
		/// <summary>Resting host lava; writes to the resting-lava glow pass instead of the ordinary emission pass.</summary>
		RestingLava = 1 << 2,
		/// <summary>Terraria shimmer; applies the per-cell shimmer glitter tint.</summary>
		Shimmer = 1 << 3,
		/// <summary>Burning liquid cell; emits burning flame glow instead of material gfx_glow.</summary>
		Burning = 1 << 4,
		/// <summary>Carries an explicit straight RGBA color (stained, burning, sea-flash, or made color) instead of sampling by Material.</summary>
		ExplicitColor = 1 << 5,
	}

	internal enum SeamRenderKind : byte
	{
		None = 0,
		/// <summary>Non-emissive host liquid: lit pass, Magenta (R+B) mask, no emission.</summary>
		LitHostLiquid = 1,
		/// <summary>Non-emissive moving/Noita pixel liquid: lit pass, Red (R) mask, no emission.</summary>
		LitPixelLiquid = 2,
		/// <summary>Resting host lava: unlit glow pass, Red (R) mask, resting-lava emission pass.</summary>
		RestingLava = 3,
		/// <summary>Emissive liquid (moving lava, radioactive_liquid, magic liquids, burning liquid, glowing shimmer): unlit glow pass, Red (R) mask, ordinary emission pass.</summary>
		EmissiveLiquid = 4,
	}

	internal readonly record struct LiquidSource(ushort Material, SeamFlags Flags = SeamFlags.None, uint Color = 0)
	{
		internal bool IsEmpty => Material == 0 && Color == 0;
		internal bool Emissive => (Flags & SeamFlags.Emissive) != 0;
		internal bool HostOwned => (Flags & SeamFlags.HostOwned) != 0;
		internal bool RestingLava => (Flags & SeamFlags.RestingLava) != 0;
		internal bool Shimmer => (Flags & SeamFlags.Shimmer) != 0;
		internal bool Burning => (Flags & SeamFlags.Burning) != 0;
		internal bool ExplicitColor => (Flags & SeamFlags.ExplicitColor) != 0;
	}

	internal static bool IsSeamLiquid(ushort material, NoitaMaterials rules) =>
		material != 0 && rules != null && material < rules.Table.Count &&
		(rules.Table.Kind[material] == CellKind.Liquid || rules.LiquidKind[material] > 0);

	internal static LiquidSource SourceForCell(ushort material, NoitaMaterials rules, bool hostLiquid,
		bool isLavaHost = false, bool isShimmer = false, bool burning = false,
		bool useExplicitColor = false, uint explicitColor = 0)
	{
		if (material == 0) return default;
		bool glows = burning || (rules != null && material < rules.Glow.Length && rules.Glow[material] > 0);
		SeamFlags flags = SeamFlags.None;
		if (glows) flags |= SeamFlags.Emissive;
		else if (hostLiquid) flags |= SeamFlags.HostOwned;
		if (hostLiquid && isLavaHost && glows) flags |= SeamFlags.RestingLava;
		if (isShimmer) flags |= SeamFlags.Shimmer;
		if (burning) flags |= SeamFlags.Burning;
		if (useExplicitColor) flags |= SeamFlags.ExplicitColor;
		return new LiquidSource(material, flags, useExplicitColor ? explicitColor : 0);
	}

	internal static SeamRenderKind Classify(LiquidSource source)
	{
		if (source.IsEmpty) return SeamRenderKind.None;
		if (source.RestingLava) return SeamRenderKind.RestingLava;
		if (source.Emissive) return SeamRenderKind.EmissiveLiquid;
		return source.HostOwned ? SeamRenderKind.LitHostLiquid : SeamRenderKind.LitPixelLiquid;
	}

	internal readonly record struct Water(ushort Above, ushort Left, ushort Right, ushort Below, TileWater Inside);

	internal readonly ref struct LiquidInputs
	{
		internal readonly ushort AboveMask, LeftMask, RightMask, BelowMask;
		internal readonly ReadOnlySpan<LiquidSource> Above, Left, Right, Below;
		internal readonly TileWater Inside;
		internal readonly ReadOnlySpan<LiquidSource> InsideCells;

		internal LiquidInputs(
			ushort aboveMask, ReadOnlySpan<LiquidSource> above,
			ushort leftMask, ReadOnlySpan<LiquidSource> left,
			ushort rightMask, ReadOnlySpan<LiquidSource> right,
			ushort belowMask, ReadOnlySpan<LiquidSource> below,
			TileWater inside, ReadOnlySpan<LiquidSource> insideCells)
		{
			AboveMask = aboveMask; Above = above;
			LeftMask = leftMask; Left = left;
			RightMask = rightMask; Right = right;
			BelowMask = belowMask; Below = below;
			Inside = inside; InsideCells = insideCells;
		}
	}

	// The real liquid cells and the actual height of a fractional host surface, in world pixels.
	internal readonly record struct TileWater(ushort Full, ushort Surface = 0, byte SurfaceHeight = 0)
	{
		internal bool Any => (Full | Surface) != 0;

		internal ushort Row(int y)
		{
			ushort cells = y % Step >= Step - SurfaceHeight ? (ushort)(Full | Surface) : Full;
			return Expand(cells >> (y / Step * Grid));
		}

		internal ushort SidePixels(int x)
		{
			int col = x / Step;
			int surfaceMask = SurfaceHeight == 0 ? 0 : SurfaceHeight >= Step ? 0xF : (0xF << (Step - SurfaceHeight)) & 0xF;
			int bits = 0;
			for (int cellRow = 0; cellRow < Grid; cellRow++) {
				int cellBit = cellRow * Grid + col;
				int rowBits = ((Full >> cellBit) & 1) != 0 ? 0xF
					: ((Surface >> cellBit) & 1) != 0 ? surfaceMask : 0;
				bits |= rowBits << (cellRow * Step);
			}
			return (ushort)bits;
		}
	}

	internal static bool Fill(ReadOnlySpan<ushort> transparency, ushort solids, Water water, Span<ushort> seam)
	{
		Span<LiquidSource> above = stackalloc LiquidSource[Side];
		Span<LiquidSource> left = stackalloc LiquidSource[Side];
		Span<LiquidSource> right = stackalloc LiquidSource[Side];
		Span<LiquidSource> below = stackalloc LiquidSource[Side];
		Span<LiquidSource> inside = stackalloc LiquidSource[WorldScale.TileArea];
		Span<LiquidSource> sources = stackalloc LiquidSource[Side * Side];
		var unit = new LiquidSource(1, SeamFlags.HostOwned);
		if (water.Above != 0) above.Fill(unit);
		if (water.Left != 0) left.Fill(unit);
		if (water.Right != 0) right.Fill(unit);
		if (water.Below != 0) below.Fill(unit);
		if (water.Inside.Any) inside.Fill(unit);
		return Fill(transparency, solids, new LiquidInputs(water.Above, above, water.Left, left, water.Right, right,
			water.Below, below, water.Inside, inside), seam, sources);
	}

	internal static bool Fill(ReadOnlySpan<ushort> transparency, ushort solids, LiquidInputs liquid,
		Span<ushort> seam, Span<LiquidSource> sources)
	{
		Span<ushort> candidates = stackalloc ushort[Side], wet = stackalloc ushort[Side], work = stackalloc ushort[Side];
		ushort top = liquid.AboveMask, bottom = liquid.BelowMask, left = liquid.LeftMask, right = liquid.RightMask;
		int level = top != 0 ? 0 : BitOperations.TrailingZeroCount((uint)(left | right));
		seam.Clear();
		sources.Clear();
		for (int row = 0; row < Side; row++) {
			wet[row] = liquid.Inside.Row(row);
			if (wet[row] != 0) level = Math.Min(level, row);
			work[row] = wet[row];
		}

		// A fully transparent cell is large enough for real liquid cells. Leave these to the simulation.
		const int tileRow = (1 << Step) - 1;
		for (int row = 0; row < Side; row += Step) {
			ushort fullOpening = ushort.MaxValue;
			for (int p = 0; p < Step; p++) fullOpening &= transparency[row + p];
			int usable = 0;
			for (int col = 0; col < Grid; col++) {
				int bits = tileRow << (col * Step);
				if ((fullOpening & bits) != bits) usable |= bits;
			}
			usable &= Expand(solids >> (row / Step * Grid));
			for (int p = 0; p < Step; p++)
				candidates[row + p] = (ushort)(row + p < level ? 0 : transparency[row + p] & usable & ~wet[row + p]);
		}

		bool any = false;
		Span<ushort> next = stackalloc ushort[Side];
		for (int dist = 1; dist < Step; dist++) {
			for (int row = 0; row < Side; row++) {
				int adjacent = (row == 0 ? top : work[row - 1]) | (row == Side - 1 ? bottom : work[row + 1]);
				adjacent |= work[row] << 1 | work[row] >> 1 | (left >> row & 1) | ((right >> row & 1) << (Side - 1));
				ushort added = (ushort)(adjacent & candidates[row] & ~seam[row]);
				if (added != 0) {
					any = true;
					int bits = added;
					while (bits != 0) {
						int col = BitOperations.TrailingZeroCount((uint)bits);
						bits &= bits - 1;
						sources[row * Side + col] = PickNeighbor(col, row, top, left, right, bottom,
							work, wet, sources, liquid);
					}
					seam[row] |= added;
				}
				next[row] = (ushort)(seam[row] | wet[row]);
			}
			next.CopyTo(work);
		}
		return any;
	}

	private static LiquidSource PickNeighbor(int col, int row, ushort top, ushort left, ushort right, ushort bottom,
		ReadOnlySpan<ushort> work, ReadOnlySpan<ushort> wet, ReadOnlySpan<LiquidSource> sources, LiquidInputs liquid)
	{
		if (row == 0) {
			if ((top >> col & 1) != 0) return liquid.Above[col];
		}
		else if ((work[row - 1] >> col & 1) != 0)
			return SourceAt(col, row - 1, wet, sources, liquid.InsideCells);

		if (col == 0) {
			if ((left >> row & 1) != 0) return liquid.Left[row];
		}
		else if ((work[row] >> (col - 1) & 1) != 0)
			return SourceAt(col - 1, row, wet, sources, liquid.InsideCells);

		if (col == Side - 1) {
			if ((right >> row & 1) != 0) return liquid.Right[row];
		}
		else if ((work[row] >> (col + 1) & 1) != 0)
			return SourceAt(col + 1, row, wet, sources, liquid.InsideCells);

		if (row == Side - 1) {
			if ((bottom >> col & 1) != 0) return liquid.Below[col];
		}
		else if ((work[row + 1] >> col & 1) != 0)
			return SourceAt(col, row + 1, wet, sources, liquid.InsideCells);

		return default;
	}

	private static LiquidSource SourceAt(int col, int row, ReadOnlySpan<ushort> wet,
		ReadOnlySpan<LiquidSource> sources, ReadOnlySpan<LiquidSource> insideCells) =>
		(wet[row] >> col & 1) != 0
			? insideCells[row / Step * Grid + col / Step]
			: sources[row * Side + col];

	private static ushort Expand(int bits)
	{
		int result = 0;
		for (int cell = 0; cell < Grid; cell++)
			if ((bits >> cell & 1) != 0) result |= ((1 << Step) - 1) << (cell * Step);
		return (ushort)result;
	}
}
