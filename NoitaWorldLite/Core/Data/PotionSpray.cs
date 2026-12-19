using System;
using System.Collections.Generic;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Data;

/// <summary>One real particle per eligible constituent per spray update.</summary>
internal sealed record PotionSpray(PotionSpray.Part[] Parts, Dictionary<string, float> Remaining)
{
	internal const byte NetworkBatch = 6;
	internal readonly record struct Part(ushort Material, int Cells, float Before, bool Gas);

	internal static PotionSpray Plan(IReadOnlyDictionary<string, float> contents, CellMaterialTable materials,
		int frames, bool retainStatic)
	{
		var parts = new List<Part>();
		var remaining = new Dictionary<string, float>(contents, StringComparer.Ordinal);
		foreach (var (name, amount) in contents) {
			if (!float.IsFinite(amount) || amount < 1) continue;
			ushort id = materials.Id(name);
			if (id == 0 || retainStatic && (materials.Rigid[id] || materials.Kind[id] == CellKind.Solid && materials.Static[id])) continue;
			int cells = (int)Math.Min(amount, frames);
			if (cells <= 0 || amount - cells >= amount) continue;
			parts.Add(new(id, cells, amount, materials.Kind[id] == CellKind.Gas));
			if (amount == cells) remaining.Remove(name);
			else remaining[name] = amount - cells;
		}
		if (parts.Count == 0) return null;
		parts.Sort(static (a, b) => a.Material.CompareTo(b.Material));
		return new(parts.ToArray(), remaining);
	}
}
