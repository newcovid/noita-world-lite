using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.WorldGen;

/// <summary>Noita materials that count as the side blocks' surface ground.</summary>
public static class BiomeSurface
{
	/// <summary>Seeds that change the surface biome distribution in Terraria's world-generation passes.</summary>
	public static bool Reshaped(bool bees, bool remix, bool zenith, bool drunk, bool anniversary) =>
		bees || remix || zenith || drunk || anniversary;

	private static bool SnowName(string name) => name != null && (name.StartsWith("snow", StringComparison.Ordinal) ||
		name.StartsWith("ice", StringComparison.Ordinal) || name.EndsWith("_ice", StringComparison.Ordinal));

	public static bool IsSnow(MaterialDef material) => material != null &&
		(SnowName(material.Name) || material.Tags.Any(t => SnowName(t.Trim('[', ']'))));

	public static bool IsSand(MaterialDef material) => material?.Name is { } name &&
		(name.StartsWith("sand", StringComparison.Ordinal) || name.EndsWith("_sand", StringComparison.Ordinal) ||
		name.StartsWith("soil_desert", StringComparison.Ordinal));

	/// <summary>Sand over a room's buried foundation joins the surface with ten consecutive sand tiles.</summary>
	public static int SandApron(IReadOnlyList<bool> surface) => surface.Count == 0 || !surface[0] || surface.Count(s => s) >= 10
		? 0 : 10 - surface.TakeWhile(s => s).Count();

	/// <summary>
	/// A surface budget from vanilla's mean feature widths, charged without overlap. Ice uses TerrainPass's upper
	/// surface height. These are reference shares, not a predicted census: random contours and overlap change it.
	/// </summary>
	public static Dictionary<string, double> VanillaReference(int width, int height)
	{
		double scale = width / 4200.0, jungleScale = scale * 1.5;
		// Reset's two snow radii; Generate Ice Biome widens the smoothed integer bounds by half a tile per row.
		double snow = 139 + 4 * Enumerable.Range(20, 20).Average(n => (int)(n * scale)) + 1 + Math.Floor(height * 0.26) * 0.5;
		// Dunes' WorldWidth count and two 150..250 hills overlapping by 60; Full Desert's four-tile columns.
		double desert = 4 * (int)(80 * scale) + ((int)scale + (int)(2 * scale)) * 0.5 * 340;
		var spans = new Dictionary<string, double> {
			["snow"] = snow,
			["desert"] = desert,
			["jungle"] = ((int)(400 * jungleScale) + (int)(600 * jungleScale) - 1) * 0.5,
			["evil"] = TerrariaFeatureSizing.EvilRegions(width) * 399,
			["ocean"] = 699,
		};
		spans["forest"] = Math.Max(0, width - spans.Values.Sum());
		return spans.ToDictionary(kv => kv.Key, kv => kv.Value / width);
	}

	public static bool KeepsForest(int forestColumns, int terrariaColumns, double reference) =>
		terrariaColumns > 0 && forestColumns >= terrariaColumns * reference;

	/// <summary>Each source needs ten matching tiles in the same surface window.</summary>
	public readonly record struct Column(int TerrariaTiles, int NoitaTiles)
	{
		public bool Terraria => TerrariaTiles >= 10;
		public bool Noita => NoitaTiles >= 10;
		public bool Matches => Terraria || Noita;
	}
}
