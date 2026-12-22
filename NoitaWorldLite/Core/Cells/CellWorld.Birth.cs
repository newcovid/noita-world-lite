using System;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

internal readonly record struct CellBirth(uint Born, ushort Life, sbyte Direction)
{
	internal void Apply(CellChunk chunk, int index)
	{
		chunk.Born[index] = Born;
		chunk.Life[index] = Life;
		chunk.Vx[index] = Direction;
	}
}

public sealed partial class CellWorld
{
	// Constructors read the creating world's stream. Deferred writes are committed serially. Particle and explosion
	// products share that world stream. A worker uses its own cell grid.
	internal uint FactoryRandom = 1;

	private static int FactoryDraw(ref uint state) => NoitaRandom.EngineRoll15(ref state);

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	internal bool HasConstantBirth(ushort material, out CellBirth birth)
	{
		CellKind kind = M.Kind[material];
		if (kind == CellKind.Fire || kind == CellKind.Gas) {
			birth = default;
			return false;
		}
		int limit = M.Lifetime[material];
		if (limit > 0 && (Rules?.LiquidCell[material] ?? kind is CellKind.Liquid or CellKind.Powder)) {
			birth = default;
			return false;
		}
		birth = new((uint)Frame, 0, 0);
		return true;
	}

	internal CellBirth RollCellBirth(ushort material, ref uint state)
	{
		uint frame = (uint)Frame;
		CellKind kind = M.Kind[material];
		if (kind == CellKind.Fire) // fire cell.
			return new(unchecked(frame - (uint)(FactoryDraw(ref state) % 21)), 0, 0);
		int limit = M.Lifetime[material];
		if (kind == CellKind.Gas) { // gas cell initializes direction before movement age.
			sbyte direction = (sbyte)(FactoryDraw(ref state) % 101 < 50 ? 1 : -1);
			int remaining = limit > 0 ? Math.Clamp(limit - LifetimeJitter(limit, ref state), 1, ushort.MaxValue) : 0;
			return new(frame, (ushort)remaining, direction);
		}
		if (limit > 0 && (Rules?.LiquidCell[material] ?? kind is CellKind.Liquid or CellKind.Powder))
			frame = unchecked(frame + (uint)LifetimeJitter(limit, ref state)); // liquid cell.
		return new(frame, 0, 0);
	}

	private static int LifetimeJitter(int limit, ref uint state)
	{
		int radius = Math.Max(1, (int)(.3f * limit));
		return FactoryDraw(ref state) % (2 * radius + 1) - radius;
	}
}
