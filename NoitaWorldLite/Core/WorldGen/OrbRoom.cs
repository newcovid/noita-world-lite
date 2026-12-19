using System;
using System.Globalization;
using System.IO;

namespace NoitaWorld.Core.WorldGen;

/// <summary>The numbered orb-room biomes whose spawn_orb scripts load their matching orb entity.</summary>
public static class OrbRoom
{
	public static int? Id(string biome)
	{
		string name = Path.GetFileNameWithoutExtension(biome);
		return name.StartsWith("orbroom_", StringComparison.Ordinal) && name.Length == 10 &&
			int.TryParse(name.AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id <= 11 ? id : null;
	}
}
