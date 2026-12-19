using System;
using System.Collections.Generic;
using System.Linq;

namespace NoitaWorld.Core.WorldGen;

/// <summary>
/// Noita's ground material chooser. Where the wang terrain is solid but names no material, the ground at a world
/// pixel gets a value from the sampler's solidness there and unseeded noise (<see cref="Depth"/>), and the biome's
/// MaterialComponents, sorted by material_index (equal ones in file order), are tried in turn: the first whose y
/// limit, polygon, value range and (for a rare one) noise all pass gives the material; none gives none (air).
/// </summary>
public sealed class BiomeMaterials
{
	/// <summary>A &lt;MaterialComponent&gt; as Noita reads it, its defaults Noita's own.</summary>
	public sealed class Component
	{
		public string Material = "";
		public int Index = 10;
		public float Min = 0.1f, Max = 0.1f;
		public bool AddPerlin;
		public float AddPerlinScaleX = 1, AddPerlinScaleY = 1;
		public bool IsRare, LimitY;
		public float LimitMinY = 100, LimitMaxY = 2048;
		public bool RarePerlin, RareFbm, RarePolka = true, OffsetBySeed, PolkaBoxed = true;
		public float RareScaleX = 0.05f, RareScaleY = 0.05f, RareOffsetX, RareOffsetY;
		public float PolkaLow = 0.2f, PolkaHigh = 0.65f, PolkaProbability = 0.2f, RequiredMin = 0.2f, RequiredMax = 1f;
		public bool IsPolygon;
		public (float x, float y)[] Polygon = Array.Empty<(float, float)>();
		/// <summary>material_min/max as the biome file had them, when a biome modifier changed them since (NaN: unchanged).</summary>
		public float LoadedMin = float.NaN, LoadedMax = float.NaN;
		internal ushort Id;
	}

	private readonly Component[] _components;
	private readonly float _min = float.MaxValue, _max = float.MinValue;

	/// <param name="id">A material's id by name (0: no such material; the component is passed over).</param>
	public BiomeMaterials(IEnumerable<Component> components, Func<string, ushort> id)
	{
		// stable by material_index (Noita's sort is an insertion sort for its at most 32 components)
		_components = components.Select((c, i) => (c, i)).OrderBy(t => t.c.Index).ThenBy(t => t.i).Select(t => t.c).ToArray();
		foreach (Component c in _components) {
			c.Id = id(c.Material);
			if (c.Id == 0)
				continue;
			// the range is the loaded biome's: Noita works it out when it reads the file, before the modifiers' edits
			_min = Math.Min(_min, float.IsNaN(c.LoadedMin) ? c.Min : c.LoadedMin);
			_max = Math.Max(_max, float.IsNaN(c.LoadedMax) ? c.Max : c.LoadedMax);
		}
	}

	public bool Any => _components.Any(c => c.Id != 0);

	/// <summary>
	/// The value the chooser compares at a world pixel: the solidness <paramref name="s"/> the terrain sampler gave there
	/// (1 inside, the threshold at an edge), moved by noise more the farther it is from 0.5; at least 0.5.
	/// </summary>
	public static float Depth(double x, double y, float s)
	{
		float n = WangNoise.Value((float)(x * 0.035), (float)(y * 0.07)) * 15.5f;
		float t = WangNoise.Simplex(((float)x + n) * 0.0489275f, ((float)y + n) * 0.0489275f);
		float a = (s - 0.5f) * 0.5f;
		float v = t * (a * a * 5.35f * 0.95f) + s;
		return v < 0.5f ? 0.5f : v;
	}

	/// <summary>The material at world pixel (x, y) for value <paramref name="v"/> (0 none).</summary>
	public ushort Choose(int x, int y, float v, uint worldSeed)
	{
		if (v < _min || v > _max)
			return 0;
		foreach (Component c in _components) {
			if (c.LimitY && !(c.LimitMinY <= y && y <= c.LimitMaxY))
				continue;
			if (c.IsPolygon && !Inside(c.Polygon, PosMod(x, 512) / 512f, PosMod(y, 512) / 512f))
				continue;
			if (c.Id == 0)
				continue;
			float w = v;
			if (c.AddPerlin)
				w += (float)WangNoise.SimplexD(x * (double)c.AddPerlinScaleX, y * (double)c.AddPerlinScaleY);
			if (!(c.Min <= w && w < c.Max))
				continue;
			if (!c.IsRare)
				return c.Id;
			double px = c.RareOffsetX + x * (double)c.RareScaleX, py = c.RareOffsetY + y * (double)c.RareScaleY;
			if (c.OffsetBySeed) {
				px += worldSeed * 1.53841e-5;
				py += worldSeed * 2.50832e-5;
			}
			if (c.RarePerlin) {
				float r = (float)(c.RareFbm ? WangNoise.Fbm(px, py) : WangNoise.SimplexD(px, py));
				if (!(c.RequiredMin < r && r <= c.RequiredMax))
					continue;
			}
			if (c.RarePolka) {
				float r = WangNoise.Polka((float)px, (float)py, c.PolkaLow, c.PolkaHigh, c.PolkaBoxed, c.PolkaProbability);
				if (!(c.RequiredMin < r && r <= c.RequiredMax))
					continue;
			}
			return c.Id;
		}
		return 0;
	}

	private static int PosMod(int a, int m) => (a % m + m) % m;

	/// <summary>Even-odd test of a point against a polygon (cell coordinates 0..1).</summary>
	private static bool Inside((float x, float y)[] poly, float x, float y)
	{
		bool inside = false;
		for (int i = 0, j = poly.Length - 1; i < poly.Length; j = i++)
			if (poly[i].y > y != poly[j].y > y && x < (poly[j].x - poly[i].x) * (y - poly[i].y) / (poly[j].y - poly[i].y) + poly[i].x)
				inside = !inside;
		return inside;
	}
}
