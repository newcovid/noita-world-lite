using System;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.Lite;

/// <summary>
/// Pure entity path admission rules for ordinary Terraria worlds in Lite (excludes fixed-map portals and unpickable quest artifacts).
/// </summary>
public static class LiteRuntimePolicyRules
{
	public static string NormalizeEntityPath(string file) => WakArchive.Normalize((file ?? "").Trim());

	public static bool AllowsEntity(string file)
	{
		file = NormalizeEntityPath(file);
		if (file.Length == 0)
			return true;
		return !file.Contains("/orbs/", StringComparison.OrdinalIgnoreCase) &&
			!file.Contains("/essences/", StringComparison.OrdinalIgnoreCase) &&
			!file.StartsWith("data/entities/items/pickup/perk", StringComparison.OrdinalIgnoreCase) &&
			!file.StartsWith("data/entities/items/pickup/give_all_perks", StringComparison.OrdinalIgnoreCase) &&
			!file.StartsWith("data/entities/items/pickup/heart", StringComparison.OrdinalIgnoreCase) &&
			!file.StartsWith("data/entities/buildings/teleport", StringComparison.OrdinalIgnoreCase) &&
			!file.Equals("data/entities/buildings/mystery_teleport.xml", StringComparison.OrdinalIgnoreCase) &&
			!file.Equals("data/entities/animals/boss_alchemist/key.xml", StringComparison.OrdinalIgnoreCase) &&
			!file.Equals("data/entities/items/pickup/wandstone.xml", StringComparison.OrdinalIgnoreCase) &&
			!file.Equals("data/entities/items/books/book_mestari.xml", StringComparison.OrdinalIgnoreCase) &&
			!file.Equals("data/entities/items/pickup/chest_random_super.xml", StringComparison.OrdinalIgnoreCase) &&
			!file.Contains("/teleport_ending", StringComparison.OrdinalIgnoreCase) &&
			!file.Contains("/ending/", StringComparison.OrdinalIgnoreCase) &&
			!file.Contains("/sampo", StringComparison.OrdinalIgnoreCase);
	}
}
