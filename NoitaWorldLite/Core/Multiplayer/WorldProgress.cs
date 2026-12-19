using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>
/// Terraria's world progress that the worlds of a run share (MP S5): the bosses and invasions beaten (Terraria's
/// <c>downed</c> records) and hardmode. A boss beaten in any world counts in all, as Terraria's records go in single
/// player when a player comes back from a sub-world; hardmode follows the main world. Progress only goes forward.
/// </summary>
public sealed class WorldProgress
{
	public const int MaxRecords = 256, MaxName = 96;

	public bool Hardmode { get; set; }
	public SortedSet<string> Downed { get; } = new(StringComparer.Ordinal);

	public WorldProgress Clone()
	{
		var c = new WorldProgress { Hardmode = Hardmode };
		c.Downed.UnionWith(Downed);
		return c;
	}

	/// <summary>What <paramref name="to"/> has gained over <paramref name="from"/>.</summary>
	public static WorldProgress Gain(WorldProgress from, WorldProgress to)
	{
		var gain = new WorldProgress { Hardmode = to.Hardmode && !from.Hardmode };
		gain.Downed.UnionWith(to.Downed.Except(from.Downed));
		return gain;
	}

	public bool Empty => !Hardmode && Downed.Count == 0;

	/// <summary>Adds what another state has; true when anything was new.</summary>
	public bool Merge(WorldProgress other, bool hardmode)
	{
		bool changed = false;
		foreach (string name in other.Downed)
			changed |= Downed.Add(name);
		if (hardmode && other.Hardmode && !Hardmode) {
			Hardmode = true;
			changed = true;
		}
		return changed;
	}

	public void Write(BinaryWriter w)
	{
		if (Downed.Count > MaxRecords) throw new InvalidDataException("progress records");
		w.Write(Hardmode);
		w.Write((ushort)Downed.Count);
		foreach (string name in Downed)
			Protocol.Text(w, name, MaxName);
	}

	public static WorldProgress Read(BinaryReader r)
	{
		var p = new WorldProgress { Hardmode = r.ReadBoolean() };
		int n = r.ReadUInt16();
		if (n > MaxRecords) throw new InvalidDataException("progress records");
		for (int i = 0; i < n; i++) {
			string name = Protocol.Text(r, MaxName);
			if (!Record(name)) throw new InvalidDataException("progress record");
			p.Downed.Add(name);
		}
		return p;
	}

	/// <summary>A record name as the host keys them: Type.field of a boolean "downed" record.</summary>
	public static bool Record(string name) => name.Length is > 3 and <= MaxName && name.IndexOf('.') is > 0 and var dot &&
		name[(dot + 1)..].StartsWith("downed", StringComparison.OrdinalIgnoreCase) && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_');
}
