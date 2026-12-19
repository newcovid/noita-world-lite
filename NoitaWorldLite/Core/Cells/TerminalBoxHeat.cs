namespace NoitaWorld.Core.Cells;

public sealed partial class CellWorld
{
	internal readonly record struct PreparedTerminalHeat(int X, int Y, CellChunk Chunk, int Index, ushort Material, int Heat);

	// The owner has finished all CellWorld workers before preparing a host position for a local transfer.
	internal bool TryPrepareTerminalHeat(int x, int y, ushort material, int heat, long version, out PreparedTerminalHeat ready)
	{
		ready = default;
		if (DisplayOnly || !InBounds(x, y) || Rules == null || material != Rules.Id("wood_static") ||
			heat is < sbyte.MinValue or > sbyte.MaxValue || !Rules.Burnable[material] || Rules.OnFireByDefault[material] ||
			Rules.OnFireConvertTo[material] != 0 || RigidAt(x, y) != null ||
			GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits) is not { } c || c.SolidVersion != version)
			return false;
		int lx = x & CellChunk.Mask, ly = y & CellChunk.Mask, i = ly * CellChunk.Size + lx;
		int block = CellChunk.BlockOf(lx, ly);
		if (!c.IsSolidAt(lx, ly) || c.SolidMatAt(i) != material || c.Mat[i] != 0 ||
			c.HostCells[block] != 0 || c.HostMat[block] != 0)
			return false;
		c.EnsureTerminalBoxHeat();
		ready = new(x, y, c, i, material, heat);
		return true;
	}

	internal void CommitTerminalHeat(PreparedTerminalHeat heat)
	{
		var c = heat.Chunk;
		c.SetSolid(heat.X & CellChunk.Mask, heat.Y & CellChunk.Mask, false);
		c.SolidVersion++;
		c.Population++;
		InitCell(c, heat.Index, heat.Material, RollCellBirth(heat.Material, ref FactoryRandom));
		c.SetCast(heat.Index, CellCastOrigin.Current);
		c.NotifyCast(heat.Index);
		c.Flags[heat.Index] |= (byte)(CellChunk.Burning | CellOrigin.Flags);
		c.Heat[heat.Index] = (sbyte)heat.Heat;
		c.SetTerminalBoxHeat(heat.Index, true);
	}

	internal void PublishTerminalHeat(PreparedTerminalHeat heat)
	{
		_host.MatterChangedAt(heat.X);
		heat.Chunk.MarkBlock(heat.X & CellChunk.Mask, heat.Y & CellChunk.Mask, (int)Frame, Liquids != null);
		WakeAround(heat.X, heat.Y);
		MarkForced(heat.X - 1, heat.Y - 1, heat.X + 1, heat.Y + 1);
	}
}
