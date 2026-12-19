using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Data;

/// <summary>The installed collision table. Target materials are rows and source materials are columns.</summary>
public sealed class MaterialAudioRelations
{
	public const string Path = "data/audio/material_relations.csv";
	private readonly Dictionary<(string Target, string Source), string> _events = new();

	public MaterialAudioRelations(string csv)
	{
		string[] lines = csv.Split('\n');
		string[] sources = lines[0].TrimEnd('\r').Split(',');
		for (int i = 1; i < lines.Length; i++) {
			string[] row = lines[i].TrimEnd('\r').Split(',');
			string target = row[0].Trim();
			for (int j = 1; j < Math.Min(row.Length, sources.Length); j++) {
				string cue = row[j].Trim();
				if (cue.Length > 0 && target.Length > 0)
					_events.TryAdd((target, sources[j].Trim()), cue);
			}
		}
	}

	public string Between(string target, string source) => _events.GetValueOrDefault((target, source));
}
