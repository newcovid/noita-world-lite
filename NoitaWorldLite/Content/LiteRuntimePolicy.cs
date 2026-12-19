using System;
using System.Collections.Generic;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Content;

/// <summary>Content boundaries shared by runtime spawning and the Lite module entry.</summary>
public static class LiteRuntimePolicy
{
	private static readonly HashSet<string> Reported = new(StringComparer.Ordinal);
	public static bool AllowsEntity(string file)
	{
		file = WakArchive.Normalize(file ?? "");
		bool allowed = !file.Contains("/orbs/", StringComparison.Ordinal) && !file.Contains("/essences/", StringComparison.Ordinal) &&
			!file.StartsWith("data/entities/items/pickup/perk", StringComparison.Ordinal) &&
			!file.StartsWith("data/entities/items/pickup/give_all_perks", StringComparison.Ordinal) &&
			!file.StartsWith("data/entities/items/pickup/heart", StringComparison.Ordinal) &&
			!file.Contains("/teleport_ending", StringComparison.Ordinal) && !file.Contains("/ending/", StringComparison.Ordinal) &&
			!file.Contains("/sampo", StringComparison.Ordinal);
		if (!allowed) {
			lock (Reported) if (Reported.Add(file)) NoitaWorldMod.Instance?.Logger.Warn($"Lite runtime entity unavailable: {file}; this entity belongs to Noita world progression.");
		}
		return allowed;
	}
	public static void Clear() { lock(Reported) Reported.Clear(); }
}
