using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NoitaWorld.Core.Cells;

/// <summary>Fire state belongs to source pixels, independent of a body's changing grid position or fragment.</summary>
public sealed class BodyFirePixels
{
	private RigidCell[] _cells = Array.Empty<RigidCell>();
	private int _count;
	private byte[] _appearanceScratch;
	private Core.Physics.NormalBodyFire _appearance;

	public bool HasBurning
	{
		get {
			if (_count == 0)
				return false;
			RigidCell[] cells = _cells;
			for (int i = 0; i < cells.Length; i++) {
				RigidCell cell = cells[i];
				if (cell != null && cell.Fire.Burning && !cell.Removed)
					return true;
			}
			return false;
		}
	}

	public bool IsBurning(int index) => (uint)index < (uint)_cells.Length && _cells[index] is { Removed: false, Fire.Burning: true };

	private void EnsureCapacity(int index)
	{
		if ((uint)index < (uint)_cells.Length)
			return;
		int newSize = _cells.Length == 0 ? 64 : _cells.Length;
		while (newSize <= index)
			newSize <<= 1;
		Array.Resize(ref _cells, newSize);
	}

	public Core.Physics.NormalBodyFire Appearance(bool[,] mask, Func<int, int> rowAt)
	{
		if (_appearanceScratch?.Length != mask.Length) _appearanceScratch = new byte[mask.Length];
		Array.Clear(_appearanceScratch);
		int width = mask.GetLength(0); bool any = false;
		int limit = Math.Min(_cells.Length, mask.Length);
		RigidCell[] cells = _cells;
		for (int index = 0; index < limit; index++) {
			RigidCell cell = cells[index];
			if (cell == null || cell.Removed || !cell.Fire.Burning || !mask[index % width, index / width]) continue;
			int row = rowAt(index);
			if (row is < 0 or > 254) throw new InvalidDataException("body fire colour row");
			_appearanceScratch[index] = (byte)(row + 1); any = true;
		}
		if (!any) return _appearance = null;
		if (_appearance != null && _appearance.Bytes.SequenceEqual(_appearanceScratch)) return _appearance;
		return _appearance = new(_appearanceScratch);
	}

	public void CopyPixelFrom(BodyFirePixels source, int from, int to)
	{
		if (source == null || (uint)from >= (uint)source._cells.Length || to < 0)
			return;
		RigidCell cell = source._cells[from];
		if (cell == null || cell.Removed)
			return;
		EnsureCapacity(to);
		if (_cells[to] == null)
			_count++;
		_cells[to] = new(cell.Material, cell.Colour, cell.Origin) { Fire = cell.Fire, FireByDefault = cell.FireByDefault };
	}

	public RigidCell Cell(int index, ushort material, uint colour, byte origin, NoitaMaterials rules)
	{
		if (index < 0)
			throw new ArgumentOutOfRangeException(nameof(index));
		EnsureCapacity(index);
		RigidCell cell = _cells[index];
		if (cell == null) {
			cell = new(material, colour, origin);
			if (rules?.AlwaysIgnitesDamageModel[material] == true) cell.Fire.Heat = rules.TemperatureOfFire[material];
			if (rules?.OnFireByDefault[material] == true) cell.Fire.Ignite(rules.TemperatureOfFire[material]);
			_cells[index] = cell;
			_count++;
		}
		cell.Material = material;
		cell.Colour = colour;
		cell.Origin = origin;
		cell.FireByDefault |= rules?.OnFireByDefault[material] == true;
		return cell;
	}

	public BodyFirePixels Copy(bool[,] mask)
	{
		var copy = new BodyFirePixels();
		if (_count == 0)
			return copy;
		int width = mask.GetLength(0);
		int limit = Math.Min(_cells.Length, mask.Length);
		RigidCell[] cells = _cells;
		for (int index = 0; index < limit; index++) {
			RigidCell cell = cells[index];
			if (cell != null && !cell.Removed && mask[index % width, index / width]) {
				copy.EnsureCapacity(index);
				copy._cells[index] = new(cell.Material, cell.Colour, cell.Origin) { Fire = cell.Fire, FireByDefault = cell.FireByDefault };
				copy._count++;
			}
		}
		return copy;
	}

	/// <summary>Only non-default counters are written; image colours and materials have their own current records.</summary>
	public byte[] Pack(bool[,] mask)
	{
		int width = mask.GetLength(0);
		int limit = Math.Min(_cells.Length, mask.Length);
		var kept = new List<(int Index, RigidCell Cell)>();
		RigidCell[] cells = _cells;
		for (int index = 0; index < limit; index++) {
			RigidCell cell = cells[index];
			if (cell != null && !cell.Removed && mask[index % width, index / width] &&
				(cell.FireByDefault || cell.Fire.Burning || cell.Fire.Age != 0 || cell.Fire.Heat != 0))
				kept.Add((index, cell));
		}
		using var bytes = new MemoryStream(4 + 8 * kept.Count); using var writer = new BinaryWriter(bytes);
		writer.Write(kept.Count);
		for (int i = 0; i < kept.Count; i++) {
			var (index, cell) = kept[i];
			writer.Write(index); writer.Write(cell.Fire.Burning); writer.Write(cell.Fire.Heat); writer.Write(cell.Fire.Age);
		}
		return bytes.ToArray();
	}

	public static BodyFirePixels Unpack(byte[] data, bool[,] mask)
	{
		using var bytes = new MemoryStream(data); using var reader = new BinaryReader(bytes);
		int count = reader.ReadInt32(), width = mask.GetLength(0);
		if (count < 0 || count > mask.Length || data.Length != 4L + 8L * count) throw new InvalidDataException("body fire count");
		var result = new BodyFirePixels();
		if (count > 0)
			result._cells = new RigidCell[mask.Length];
		for (int n = 0; n < count; n++) {
			int index = reader.ReadInt32(); byte burning = reader.ReadByte(); sbyte heat = reader.ReadSByte(); ushort age = reader.ReadUInt16();
			if ((uint)index >= (uint)mask.Length || !mask[index % width, index / width] || burning > 1 ||
				result._cells[index] != null)
				throw new InvalidDataException("body fire pixel");
			result._cells[index] = new(0, 0) { FireByDefault = true, Fire = new() { Burning = burning != 0, Heat = heat, Age = age } };
			result._count++;
		}
		return result;
	}
}
