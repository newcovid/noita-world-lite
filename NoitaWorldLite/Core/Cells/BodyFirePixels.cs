using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NoitaWorld.Core.Cells;

/// <summary>Fire state belongs to source pixels, independent of a body's changing grid position or fragment.</summary>
public sealed class BodyFirePixels
{
	private readonly Dictionary<int, RigidCell> _cells = new();
	private byte[] _appearanceScratch;
	private Core.Physics.NormalBodyFire _appearance;
	public bool HasBurning => _cells.Values.Any(c => c.Fire.Burning && !c.Removed);
	public bool IsBurning(int index) => _cells.TryGetValue(index, out var cell) && !cell.Removed && cell.Fire.Burning;

	public Core.Physics.NormalBodyFire Appearance(bool[,] mask, Func<int, int> rowAt)
	{
		if (_appearanceScratch?.Length != mask.Length) _appearanceScratch = new byte[mask.Length];
		Array.Clear(_appearanceScratch);
		int width = mask.GetLength(0); bool any = false;
		foreach (var (index, cell) in _cells) {
			if (cell.Removed || !cell.Fire.Burning || (uint)index >= (uint)mask.Length || !mask[index % width, index / width]) continue;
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
		if (source._cells.TryGetValue(from, out var cell) && !cell.Removed)
			_cells[to] = new(cell.Material, cell.Colour, cell.Origin) { Fire = cell.Fire, FireByDefault = cell.FireByDefault };
	}

	public RigidCell Cell(int index, ushort material, uint colour, byte origin, NoitaMaterials rules)
	{
		ref RigidCell cell = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_cells, index, out bool exists);
		if (!exists) {
			cell = new(material, colour, origin);
			if (rules?.AlwaysIgnitesDamageModel[material] == true) cell.Fire.Heat = rules.TemperatureOfFire[material];
			if (rules?.OnFireByDefault[material] == true) cell.Fire.Ignite(rules.TemperatureOfFire[material]);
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
		int width = mask.GetLength(0);
		foreach (var (index, cell) in _cells)
			if (!cell.Removed && index >= 0 && index < mask.Length && mask[index % width, index / width])
				copy._cells.Add(index, new(cell.Material, cell.Colour, cell.Origin) { Fire = cell.Fire, FireByDefault = cell.FireByDefault });
		return copy;
	}

	/// <summary>Only non-default counters are written; image colours and materials have their own current records.</summary>
	public byte[] Pack(bool[,] mask)
	{
		int width = mask.GetLength(0);
		var kept = _cells.Where(p => !p.Value.Removed && p.Key >= 0 && p.Key < mask.Length && mask[p.Key % width, p.Key / width] &&
			(p.Value.FireByDefault || p.Value.Fire.Burning || p.Value.Fire.Age != 0 || p.Value.Fire.Heat != 0)).OrderBy(p => p.Key).ToArray();
		using var bytes = new MemoryStream(); using var writer = new BinaryWriter(bytes);
		writer.Write(kept.Length);
		foreach (var (index, cell) in kept) {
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
		for (int n = 0; n < count; n++) {
			int index = reader.ReadInt32(); byte burning = reader.ReadByte(); sbyte heat = reader.ReadSByte(); ushort age = reader.ReadUInt16();
			if ((uint)index >= (uint)mask.Length || !mask[index % width, index / width] || burning > 1 ||
				!result._cells.TryAdd(index, new(0, 0) { FireByDefault = true, Fire = new() { Burning = burning != 0, Heat = heat, Age = age } }))
				throw new InvalidDataException("body fire pixel");
		}
		return result;
	}
}
