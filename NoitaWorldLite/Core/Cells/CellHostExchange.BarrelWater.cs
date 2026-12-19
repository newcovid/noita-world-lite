using System;
using System.Collections.Generic;
using System.Numerics;
using static NoitaWorld.Core.Cells.CellWorld;

namespace NoitaWorld.Core.Cells;

internal sealed partial class CellHostExchange
{
	private bool HasBarrelCandidate(CellChunk chunk, int bx, int by, byte kind)
	{
		if (!chunk.MayHaveBarrelWater) return false;
		for (int y = by; y < by + WorldScale.NoitaPixelsPerTile; y++)
			for (int x = bx; x < bx + WorldScale.NoitaPixelsPerTile; x++) {
				int index = y << CellChunk.Bits | x;
				if (chunk.BarrelGeneration(index) != 0 && CanJoinHostLiquid(chunk, x, y, index, kind))
					return true;
			}
		return false;
	}

	private void JoinBarrelPool(CellChunk chunk, int bx, int by, int tx, int ty, byte kind, int amount, int capacity)
	{
		var plan = new BarrelLiquidPlan(this, chunk, bx, by, tx, ty, planPoolWithRetiredCells: true);
		ulong overflow = 0;
		int accepted = amount;
		for (int y = by; y < by + WorldScale.NoitaPixelsPerTile; y++) {
			for (int x = bx; x < bx + WorldScale.NoitaPixelsPerTile; x++) {
				int index = y << CellChunk.Bits | x;
				if (!CanJoinHostLiquid(chunk, x, y, index, kind))
					continue;
				int bit = (y - by) * WorldScale.NoitaPixelsPerTile + x - bx;
				if (accepted > capacity - WorldScale.LiquidPerPixel) {
					overflow |= 1UL << bit;
					continue;
				}
				accepted += WorldScale.LiquidPerPixel;
				plan.Select(bit);
			}
		}
		if (accepted != amount) plan.Write(tx, ty, kind, (byte)accepted);
		if (overflow != 0 && RaiseHostPool(tx, ty, kind,
			BitOperations.PopCount(overflow) * WorldScale.LiquidPerPixel, plan))
			plan.SelectMask(overflow);
		plan.Commit();
	}

	private bool SettleBarrelBlock(CellChunk chunk, int bx, int by, int tx, int ty, byte kind, int amount)
	{
		var plan = new BarrelLiquidPlan(this, chunk, bx, by, tx, ty, planPoolWithRetiredCells: false);
		for (int bit = 0; bit < WorldScale.TileArea; bit++)
			if (chunk.Mat[plan.Index(bit)] != 0)
				plan.Select(bit);
		return SettleBlock(tx, ty, kind, amount, plan) && plan.Commit();
	}

	private byte ReadAmount(BarrelLiquidPlan plan, int tx, int ty, out byte amount) =>
		plan != null ? plan.Read(tx, ty, out amount) : _world.Liquids.LiquidAt(tx, ty, out amount);

	private void Deposit(BarrelLiquidPlan plan, int tx, int ty, byte kind, byte amount)
	{
		if (plan != null) plan.Write(tx, ty, kind, amount);
		else SetHostLiquid(tx, ty, kind, amount);
	}

	private sealed class BarrelLiquidPlan(CellHostExchange flow, CellChunk chunk, int bx, int by, int tx, int ty,
		bool planPoolWithRetiredCells)
	{
		private readonly int _version = chunk.SolidVersion;
		private readonly List<Source> _sources = new(WorldScale.TileArea);
		private readonly List<Target> _targets = new(2);
		private ulong _selected;

		private sealed record Source(int Index, ushort Material, byte Flags, long Generation);
		private sealed record Target(BarrelLiquidChange Change, int SolidVersion, ushort[] Grid);

		internal int Index(int bit) => (by + (bit >> WorldScale.TileBits)) * CellChunk.Size + bx + (bit & WorldScale.TileMask);

		internal void Select(int bit)
		{
			int i = Index(bit);
			_sources.Add(new(i, chunk.Mat[i], chunk.Flags[i], chunk.BarrelGeneration(i)));
			_selected |= 1UL << bit;
		}

		internal void SelectMask(ulong mask)
		{
			while (mask != 0) {
				int bit = BitOperations.TrailingZeroCount(mask);
				mask &= mask - 1;
				Select(bit);
			}
		}

		internal bool TryReadRemainingBlock(int x, int y, ushort own, out bool matches, out int count)
		{
			count = 0;
			matches = false;
			if (!planPoolWithRetiredCells || x != tx || y != ty || _selected == 0)
				return false;
			if (flow.TileSolids(x, y) != 0)
				return true;
			for (int bit = 0; bit < WorldScale.TileArea; bit++) {
				if ((_selected & (1UL << bit)) != 0) continue;
				ushort material = chunk.Mat[Index(bit)];
				if (material == 0) continue;
				if (material != own) return true;
				count++;
			}
			matches = true;
			return true;
		}

		private Target Find(int x, int y) => _targets.Find(t => t.Change.X == x && t.Change.Y == y);

		internal byte Read(int x, int y, out byte amount)
		{
			if (Find(x, y) is { } target) {
				amount = target.Change.After;
				return target.Change.Kind;
			}
			return flow._world.Liquids.LiquidAt(x, y, out amount);
		}

		internal void Write(int x, int y, byte kind, byte after)
		{
			if (Find(x, y) is { } target) {
				_targets[_targets.IndexOf(target)] = target with { Change = target.Change with { Kind = kind, After = after } };
				return;
			}
			var world = flow._world;
			byte original = world.Liquids.LiquidAt(x, y, out byte before);
			ulong solid = flow.TileSolids(x, y);
			ulong native = world.Solids?.SolidCells(x, y) ?? solid;
			var change = new BarrelLiquidChange(x, y, original, before, kind, after, native, world.Liquids.Sealed(x, y));
			var other = ReadChunk(x, y);
			var grid = new ushort[WorldScale.TileArea];
			for (int bit = 0; bit < grid.Length; bit++)
				grid[bit] = ReadMaterial(other, x, y, bit);
			_targets.Add(new(change, other?.SolidVersion ?? 0, grid));
		}

		private CellChunk ReadChunk(int x, int y) => flow._world.GetChunk(
			x >> CellChunk.TileSideBits, y >> CellChunk.TileSideBits);

		private static ushort ReadMaterial(CellChunk c, int x, int y, int bit)
		{
			if (c == null) return 0;
			int atX = ((x & CellChunk.TileSideMask) << WorldScale.TileBits) + (bit & WorldScale.TileMask);
			int atY = ((y & CellChunk.TileSideMask) << WorldScale.TileBits) + (bit >> WorldScale.TileBits);
			return c.ReadMaterial(atY * CellChunk.Size + atX);
		}

		private bool TargetsCurrent()
		{
			foreach (var target in _targets) {
				var move = target.Change;
				var other = ReadChunk(move.X, move.Y);
				if ((other?.SolidVersion ?? 0) != target.SolidVersion || move.After > flow.HostCapacity(move.X, move.Y))
					return false;
				for (int bit = 0; bit < target.Grid.Length; bit++)
					if (target.Grid[bit] != ReadMaterial(other, move.X, move.Y, bit))
						return false;
			}
			return true;
		}

		internal bool Commit()
		{
			if (_sources.Count == 0) return false;
			int amount = 0;
			var moves = new BarrelLiquidChange[_targets.Count];
			for (int i = 0; i < moves.Length; i++) {
				moves[i] = _targets[i].Change;
				amount += moves[i].After - moves[i].Before;
			}
			if (amount != _sources.Count * WorldScale.LiquidPerPixel || _version != chunk.SolidVersion || !TargetsCurrent())
				return false;
			bool marked = false;
			foreach (var source in _sources) {
				if (source.Material != chunk.Mat[source.Index] || source.Flags != chunk.Flags[source.Index] ||
					source.Generation != chunk.BarrelGeneration(source.Index) ||
					chunk.IsSolidAt(source.Index & CellChunk.Mask, source.Index >> CellChunk.Bits))
					return false;
				marked |= source.Generation != 0;
			}

			// Even with a named unit in the block, a legal transfer may consist entirely of ordinary units.
			var world = flow._world;
			var batch = world.Liquids as IBarrelLiquidHost;
			if (marked && (batch == null || !batch.TryWriteBarrelLiquid(world, moves))) {
				chunk.RequestHostExchange(CellChunk.BlockOf(bx, by));
				return false;
			}

			foreach (var source in _sources) ClearCell(chunk, source.Index);
			foreach (var move in moves) {
				if (!marked) {
					flow.SetHostLiquid(move.X, move.Y, move.Kind, move.After);
					continue;
				}
				flow.FollowColumn(move.X, move.Y, move.Kind);
				flow.HostChanged(move.X, move.Y);
			}
			if (marked) batch.PublishBarrelLiquid(moves);
			return true;
		}
	}
}
