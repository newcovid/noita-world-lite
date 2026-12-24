using System;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// What a converter does to fire and temperature in its ring before converting, in Noita's order: fan_the_flames
/// burning updates on a burning cell, temperature_reaction_temp (a cell that freezes or melts is done with),
/// ignite_materials (the cell's ignition virtual at that heat), then extinguish_fire after the stain operations.
/// </summary>
public readonly record struct ConverterFire(int Fan, int Ignite, bool Extinguish, int Temperature = 0)
{
	public bool Any => Fan > 0 || Ignite > 0 || Extinguish || Temperature != 0;
}

/// <summary>
/// A converter's clean_stains and stain_frozen (<see cref="CellWorld.Restain"/>): <see cref="FrostAt"/> gives the frost
/// image's pixel at a cell (null: no stain_frozen); a cell at distance d is frosted by 1 − d / <see cref="Radius"/>.
/// </summary>
public readonly record struct ConverterStains(bool Clean, Func<int, int, uint> FrostAt, float Radius)
{
	public bool Any => Clean || FrostAt != null;
}

/// <summary>Native converter material selection and its expanding circle or square.</summary>
public static class MaterialConversion
{
	public static ushort[] Map(NoitaComponent component, NoitaMaterials rules) => Map(component, rules, out _);

	internal static ushort[] Map(NoitaComponent component, NoitaMaterials rules, out bool[] replaceSame) =>
		Map(component, rules, component.S("from_material"), component.S("to_material"), out replaceSame);

	internal static ushort[] Map(NoitaComponent component, NoitaMaterials rules, string scalarSource, string scalarTarget,
		out bool[] replaceSame)
	{
		var map = new ushort[rules.Table.Count];
		// Guard against recreating the same material when convert_same_material is false.
		replaceSame = component.B("convert_same_material", true) ? null : new bool[map.Length];
		string[] froms = component.S("from_material_array").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		string[] tos = component.S("to_material_array").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		string target = scalarTarget?.Trim() ?? "";
		ushort scalar = rules.Id(target);
		bool hasScalar = scalar != 0 || target == "air";
		string tag = component.S("from_material_tag");
		bool any = component.B("from_any_material");
		for (ushort m = 1; m < map.Length; m++) {
			map[m] = m;
			if (rules.IsProtectedLiquid(m))
				continue;
			string name = rules.Table.Name(m);
			ushort to;
			if (any || name == scalarSource || tag.Length > 0 && rules.HasTag(m, tag)) {
				if (!hasScalar) continue;
				to = scalar;
			} else {
				int k = Array.IndexOf(froms, name);
				if (k < 0 || k >= tos.Length) continue;
				to = rules.Id(tos[k]);
			}
			map[m] = to;
			if (replaceSame != null && to == m) replaceSame[m] = true;
		}
		return map;
	}

	private struct ConversionVisitor : ConverterCircle.IPointVisitor
	{
		public CellWorld World;
		public Func<ushort, ushort> Target;
		public int Max;
		public ConverterFire Fire;
		public ConverterStains Stains;
		public bool[] ReplaceSame;
		public bool CheckRigid;
		public uint Random;
		public float Frost;
		public int Changed;
		public int LastCX, LastCY;
		public CellChunk LastChunk;

		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
		private uint Draw() => Random = NoitaRandom.EngineAdvance(Random);

		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
		private ushort GetMaterial(int x, int y)
		{
			int cx = x >> CellChunk.Bits, cy = y >> CellChunk.Bits;
			CellChunk c;
			if (cx == LastCX && cy == LastCY)
				c = LastChunk;
			else {
				LastCX = cx;
				LastCY = cy;
				c = LastChunk = World.GetChunk(cx, cy);
			}
			return c == null || c.Population == 0
				? (ushort)0
				: c.ReadMaterial((y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask));
		}

		public void Visit(int x, int y)
		{
			if (Changed >= Max) return;
			ushort material = GetMaterial(x, y);
			if (material == 0) {
				if (CheckRigid && World.RigidAt(x, y) != null) {
					if (Fire.Fan > 0 && !World.FanFlames(x, y, Fire.Fan)) return;
					if (Fire.Temperature != 0 && World.TemperatureReact(x, y, Fire.Temperature, Draw())) return;
					if (Fire.Ignite > 0) World.ApplyGridIgnition(x, y, Fire.Ignite);
					if (Fire.Extinguish) World.Extinguish(x, y);
				}
				else if (Fire.Temperature != 0) World.TemperatureReact(x, y, Fire.Temperature, Draw());
				return;
			}
			if (Fire.Any) {
				if (Fire.Fan > 0 && !World.FanFlames(x, y, Fire.Fan)) return;
				if (Fire.Temperature != 0 && World.TemperatureReact(x, y, Fire.Temperature, Draw())) return;
				if (Fire.Ignite > 0) World.ApplyGridIgnition(x, y, Fire.Ignite);
				material = GetMaterial(x, y);
				if (material == 0) return;
			}
			if (Stains.Any)
				World.Restain(x, y, Stains.Clean, Stains.FrostAt, Frost);
			if (Fire.Extinguish) World.Extinguish(x, y);
			ushort to = Target(material);
			if ((to != material || ReplaceSame?[material] == true) && World.ConvertFieldCell(x, y, to)) Changed++;
		}
	}

	public static int Convert(CellWorld world, int cx, int cy, float previous, float radius, bool circle, Func<ushort, ushort> target, int max,
		ConverterFire fire = default, ConverterStains stains = default, bool[] replaceSame = null)
	{
		var visitor = new ConversionVisitor {
			World = world,
			Target = target,
			Max = max,
			Fire = fire,
			Stains = stains,
			ReplaceSame = replaceSame,
			CheckRigid = (fire.Any || fire.Extinguish || fire.Temperature != 0) &&
				(world.HasRigidIndex || world.RigidCells is { Count: > 0 } || world.BeforeRigidRead != null),
			Random = CellWorld.Hash(cx, cy, (int)world.Frame ^ 0x7e3b) | 1,
			LastCX = int.MinValue,
			LastCY = int.MinValue,
		};
		for (int ring = Math.Max(0, (int)previous); ring < radius && visitor.Changed < max; ring++) {
			if (circle) {
				visitor.Frost = stains.Radius > 0 ? 1f - ring / stains.Radius : 1f;
				ConverterCircle.Visit(cx, cy, ring, ref visitor);
			} else {
				VisitSquare(cx, cy, ring, ref visitor);
			}
		}
		return visitor.Changed;
	}

	// The native pass calls for two rows, then the native pass for two columns. The upper-left point is repeated and
	// the right edge includes the bottom corner.
	internal static void VisitSquare(int cx, int cy, int radius, Action<int, int> visit)
	{
		int left = cx - radius, right = cx + radius, top = cy - radius, bottom = cy + radius;
		for (int x = left; x < right; x++) visit(x, top);
		for (int x = left; x < right; x++) visit(x, bottom);
		for (int y = top; y < bottom; y++) visit(left, y);
		for (int y = top; y <= bottom; y++) visit(right, y);
	}

	private static void VisitSquare<TVisitor>(int cx, int cy, int radius, ref TVisitor visit) where TVisitor : struct, ConverterCircle.IPointVisitor
	{
		int left = cx - radius, right = cx + radius, top = cy - radius, bottom = cy + radius;
		for (int x = left; x < right; x++) visit.Visit(x, top);
		for (int x = left; x < right; x++) visit.Visit(x, bottom);
		for (int y = top; y < bottom; y++) visit.Visit(left, y);
		for (int y = top; y <= bottom; y++) visit.Visit(right, y);
	}
}
