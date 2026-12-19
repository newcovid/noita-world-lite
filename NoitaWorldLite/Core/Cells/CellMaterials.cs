using System;
using System.Collections.Generic;
using System.Threading;

namespace NoitaWorld.Core.Cells;

/// <summary>How a material moves. Noita's cell_type plus liquid_sand / liquid_static refinements.</summary>
public enum CellKind : byte
{
	Empty,
	/// <summary>Does not move (rock, wood, ice, static liquids).</summary>
	Solid,
	/// <summary>Falls and piles up (sand, gunpowder, snow): cell_type liquid + liquid_sand.</summary>
	Powder,
	Liquid,
	Gas,
	Fire,
}

/// <summary>
/// Per-material simulation data, struct-of-arrays indexed by material id (0 = empty air). Filled from materials.xml
/// (see <see cref="MaterialsXml"/>) or by tests.
/// </summary>
public sealed class CellMaterialTable
{
	private readonly List<string> _names = new() { "air" };
	private readonly Dictionary<string, ushort> _ids = new(StringComparer.Ordinal) { ["air"] = 0 };
	private sealed class FallTable
	{
		internal readonly float Gravity;
		internal readonly float[] Speed = new float[256];
		internal FallTable(float gravity)
		{
			Gravity = gravity;
			float increment = gravity * 0.25f;
			for (int n = 1; n < Speed.Length; n++) Speed[n] = Speed[n - 1] + increment;
		}
	}
	private FallTable[] _fallTables = new FallTable[1];
	/// <summary>Noita adds gravity/4 to the stored float on each fall. Multiplication by the count rounds differently
	/// at step boundaries (e.g. gravity 0.6 after 20 updates). Tables preserve those additions without per-cell loops.</summary>
	internal float FallSpeed(ushort material, int updates)
	{
		FallTable table = Volatile.Read(ref _fallTables[material]);
		if (table == null || table.Gravity != Gravity[material]) {
			table = new FallTable(Gravity[material]);
			Volatile.Write(ref _fallTables[material], table);
		}
		return table.Speed[updates];
	}

	internal bool KeepsPausedFall(ushort material) => Sand[material] || Slime[material];
	internal float SpeedFromFall(ushort material, byte fall) => fall == 0 ? 0 : FallSpeed(material, fall - (KeepsPausedFall(material) ? 1 : 0));

	// Liquid material change retains its current vertical speed. A powder or slime's first fall moves one cell before
	// acceleration; the ordinary liquid accelerates immediately.
	internal byte ReboundFall(ushort from, ushort to, byte fall, float speed, bool explicitSpeed)
	{
		if (fall == 0) return 0;
		int sourceLag = KeepsPausedFall(from) ? 1 : 0;
		int targetLag = KeepsPausedFall(to) ? 1 : 0;
		if (!explicitSpeed && Gravity[from] == Gravity[to]) return (byte)Math.Clamp(fall - sourceLag + targetLag, 0, 254);
		if (Gravity[to] <= 0) return (byte)targetLag;
		return (byte)Math.Clamp((int)MathF.Round(speed / (Gravity[to] * 0.25f)) + targetLag, 0, 254);
	}

	public CellKind[] Kind = new CellKind[1];
	/// <summary>Heavier sinks below lighter (liquids, powders, gases all compare densities).</summary>
	public float[] Density = new float[1];
	/// <summary>
	/// liquid_sand: moves as a powder, and never pushes another sand aside (powders, and static ground such as rock_static
	/// and coal_static, which falls as a powder once it comes loose).
	/// </summary>
	public bool[] Sand = new bool[1];
	/// <summary>cell_type solid: a rigid body's cell; loose ones never move and nothing pushes them aside.</summary>
	public bool[] Rigid = new bool[1];
	/// <summary>liquid_static: the cell starts stuck in place (static ground, static liquids, static gases).</summary>
	public bool[] Static = new bool[1];
	/// <summary>
	/// Noita's liquid_viscosity (percent, default 50). A powder slides down a slope on that share of its blocked
	/// updates; a slime stays put on that share; plain liquids don't read it (motion).
	/// </summary>
	public byte[] Viscosity = new byte[1];
	/// <summary>liquid_gravity: a falling liquid or powder gains a quarter of it in speed (cells per frame) each frame.</summary>
	public float[] Gravity = new float[1];
	/// <summary>liquid_flow_speed (default 0.9): sideways speed a liquid with one open side gains per frame.</summary>
	public float[] FlowSpeed = new float[1];
	/// <summary>liquid_damping (default 0.8): sideways speed kept per sideways step.</summary>
	public float[] Damping = new float[1];
	/// <summary>liquid_slime: creeps diagonally along things, viscosity is its chance to stay.</summary>
	public bool[] Slime = new bool[1];
	/// <summary>liquid_sticks_to_ceiling (percent): a powder sticks under a ceiling or to a wall it rests against.</summary>
	public byte[] Sticks = new byte[1];
	/// <summary>gas_speed, gas_upwards_speed, gas_horizontal_speed, gas_downwards_speed (percent; 50, 100, 100, 90).</summary>
	public byte[] GasSpeed = new byte[1], GasUp = new byte[1], GasSide = new byte[1], GasDown = new byte[1];
	/// <summary>
	/// lifetime: frames a liquid lives, moves a gas makes (0 = forever), each cell jittered by ±30% (fire cells don't read it).
	/// </summary>
	public ushort[] Lifetime = new ushort[1];
	/// <summary>Liquid-class cells whose expiration or reaction reads their absolute birth frame.</summary>
	internal bool[] UsesBirthFrame = new bool[1];
	/// <summary>Packed RGBA used by renderers when there is no texture.</summary>
	public uint[] Color = new uint[1];

	public int Count => _names.Count;

	public string Name(int id) => id >= 0 && id < _names.Count ? _names[id] : "?";

	public ushort Id(string name) => _ids.TryGetValue(name, out ushort id) ? id : (ushort)0;

	public bool Has(string name) => _ids.ContainsKey(name);

	internal ushort AddCopy(string name, ushort source)
	{
		ushort id = Add(name, Kind[source], Density[source], Viscosity[source], Gravity[source], Lifetime[source],
			Color[source], FlowSpeed[source], Damping[source]);
		UsesBirthFrame[id] = UsesBirthFrame[source];
		Sand[id] = Sand[source];
		Rigid[id] = Rigid[source];
		Static[id] = Static[source];
		Slime[id] = Slime[source];
		Sticks[id] = Sticks[source];
		GasSpeed[id] = GasSpeed[source];
		GasUp[id] = GasUp[source];
		GasSide[id] = GasSide[source];
		GasDown[id] = GasDown[source];
		return id;
	}

	public ushort Add(string name, CellKind kind, float density = 1, byte viscosity = 50, float gravity = 0.5f, ushort lifetime = 0, uint color = 0xFFFFFFFF,
		float flowSpeed = 0.9f, float damping = 0.8f)
	{
		if (_ids.TryGetValue(name, out ushort existing))
			return existing;
		if (_names.Count >= ushort.MaxValue)
			throw new InvalidOperationException("too many materials");
		ushort id = (ushort)_names.Count;
		_names.Add(name);
		_ids[name] = id;
		int n = _names.Count;
		Array.Resize(ref _fallTables, n);
		Array.Resize(ref Kind, n);
		Array.Resize(ref Density, n);
		Array.Resize(ref Sand, n);
		Array.Resize(ref Rigid, n);
		Array.Resize(ref Static, n);
		Array.Resize(ref Viscosity, n);
		Array.Resize(ref Gravity, n);
		Array.Resize(ref FlowSpeed, n);
		Array.Resize(ref Damping, n);
		Array.Resize(ref Slime, n);
		Array.Resize(ref Sticks, n);
		Array.Resize(ref GasSpeed, n);
		Array.Resize(ref GasUp, n);
		Array.Resize(ref GasSide, n);
		Array.Resize(ref GasDown, n);
		Array.Resize(ref Lifetime, n);
		Array.Resize(ref UsesBirthFrame, n);
		Array.Resize(ref Color, n);
		Kind[id] = kind;
		Density[id] = density;
		Sand[id] = kind is CellKind.Powder or CellKind.Solid;
		Static[id] = kind == CellKind.Solid;
		Viscosity[id] = viscosity;
		Gravity[id] = gravity;
		FlowSpeed[id] = flowSpeed;
		Damping[id] = damping;
		GasSpeed[id] = 50;
		GasUp[id] = 100;
		GasSide[id] = 100;
		GasDown[id] = 90;
		Lifetime[id] = lifetime;
		UsesBirthFrame[id] = lifetime > 0 && kind is not (CellKind.Fire or CellKind.Gas);
		Color[id] = color;
		return id;
	}
}
