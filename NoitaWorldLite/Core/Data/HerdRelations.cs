using System;
using System.Collections.Generic;
using System.Globalization;

namespace NoitaWorld.Core.Data;

/// <summary>The installed directed genome relation table; names are trimmed as in the native CSV loader.</summary>
public sealed class HerdRelations
{
	private readonly Dictionary<(string from, string to), float> _values = new();
	private readonly List<string> _names = new();
	private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);
	public HerdRelations(string csv)
	{
		string[] lines = csv.Split('\n');
		string[] names = lines[0].Trim().Split(',');
		for (int x = 1; x < names.Length; x++) IdOf(names[x].Trim());
		for (int y = 1; y < lines.Length; y++) {
			string[] row = lines[y].Trim().Split(',');
			for (int x = 1; x < Math.Min(row.Length, names.Length); x++)
				if (float.TryParse(row[x], NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
					_values[(row[0].Trim(), names[x].Trim())] = value;
		}
	}
	public int IdOf(string name)
	{
		if (_ids.TryGetValue(name, out int id)) return id;
		id = _names.Count; _names.Add(name); _ids.Add(name, id); return id;
	}
	public string NameOf(int id) => id >= 0 && id < _names.Count ? _names[id] : "-1";
	public string Resolve(string herd) => int.TryParse(herd, out int id) && id >= 0 ? NameOf(id) : herd ?? "-1";
	public float Between(string from, string to) => _values.GetValueOrDefault((Resolve(from), Resolve(to)));
}
