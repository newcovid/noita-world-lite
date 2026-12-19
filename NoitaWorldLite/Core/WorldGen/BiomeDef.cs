using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.WorldGen;

/// <summary>One &lt;MaterialComponent&gt; of a biome's &lt;Materials&gt;: a depth layer, or (is_rare) an ore deposit.</summary>
public sealed class BiomeMaterialLayer
{
	public string Material = "";
	public bool IsRare;
	public float Min, Max;            // depth range (distance from open space, ~10 Noita px per unit)
	public bool LimitY;
	public float LimitMinY, LimitMaxY; // Noita px below the biome's top
	public bool UsePolka, UsePerlin, PolkaBoxed;
	public float PolkaProbability, RadiusLow, RadiusHigh, ScaleX, ScaleY, RequiredMin, RequiredMax;
}

/// <summary>
/// A &lt;VegetationComponent&gt;: an image (tree, mushroom, hanging root; "$[a-b]" picks a variant) stamped as
/// tree_material on floors (ceilings for ceiling materials), an entity (.xml), or with no image a coat of tree_material
/// on top of material_on_top_of (grass on soil). One try per tree_width px with tree_probability.
/// </summary>
public sealed class BiomeVegetation
{
	public string Image = "", Material = "", OnTopOf = "";
	public float Probability, Width = 50, ExtraY;
	public int Seed;
	public bool Ceiling => Material.StartsWith("ceiling", StringComparison.Ordinal);
}

/// <summary>&lt;CaveStructure&gt; of BitmapCaves: an image carved into the ground count_min..count_max times.</summary>
public sealed class BiomeCaveStructure
{
	public string Image = "";
	public int MinX, MaxX, MinY, MaxY, CountMin, CountMax;
}

/// <summary>A biome file (data/biome/*.xml): topology (wang template, Lua script, sizes), random colours, caves, materials.</summary>
public sealed class BiomeDef
{
	public string File = "", Name = "", Type = "";
	public string WangTemplate = "", LuaScript = "", BackgroundImage = "";

	/// <summary>static_tile: the "template" is the biome's whole wang map, a pixel a wang cell (Epilogue 2's temples and watchtower).</summary>
	public bool StaticTile;
	public int WangMapWidth = 256, WangMapHeight = 256;
	/// <summary>Topology's noise_biome_edges, big_noise_biome_edges and fat_biome_edges (Noita's defaults 1, 1, 0).</summary>
	public bool NoiseBiomeEdges = true, BigNoiseBiomeEdges = true, FatBiomeEdges;
	/// <summary>The MaterialComponents as Noita's chooser reads them (<see cref="BiomeMaterials"/>), with Noita's defaults.</summary>
	public readonly List<BiomeMaterials.Component> MaterialComponents = new();
	public readonly Dictionary<uint, uint[]> RandomColors = new();
	public readonly List<BiomeMaterialLayer> Layers = new();
	public readonly List<BiomeCaveStructure> CaveStructures = new();
	public readonly List<BiomeVegetation> Vegetation = new();
	public int CaveCountMin, CaveCountMax;
	public readonly Dictionary<string, string> TopologyAttrs = new();

	/// <summary>
	/// Noita draws a biome's background image chunk by chunk over the biome's cells: with limit_background_image (the
	/// default, 1) only from background_image_height down (y 225 unless set, so not in the open air over the surface),
	/// with limit_background_image="0" over the whole cell, whatever is open there (the pyramid's middle cells behind its
	/// caves). A static tile masks its own (static_tile_bg_mask: the watchtower).
	/// </summary>
	/// <summary>coarse_map_cell_count_always_zero: the biome's cells never block Noita's sky light (clouds, the floating island, the sky).</summary>
	public bool SkyLightPassesCells => TopologyAttrs.GetValueOrDefault("coarse_map_cell_count_always_zero") is { } v && v.Trim() == "1";

	/// <summary>coarse_map_inject_light: Noita's sky light starts afresh at full in the biome's chunks.</summary>
	public bool InjectsSkyLight => TopologyAttrs.GetValueOrDefault("coarse_map_inject_light") is { } v && v.Trim() == "1";

	public bool BackgroundOverWholeCell =>
		BackgroundImage.StartsWith("data/", StringComparison.Ordinal) && !StaticTile &&
		TopologyAttrs.GetValueOrDefault("limit_background_image") is { } limit && limit.Trim() == "0";

	public bool LimitBackgroundImage => TopologyAttrs.GetValueOrDefault("limit_background_image")?.Trim() != "0";
	public float BackgroundImageHeight => float.TryParse(TopologyAttrs.GetValueOrDefault("background_image_height"),
		NumberStyles.Float, CultureInfo.InvariantCulture, out float height) ? height : 225f;
	public string StaticBackgroundMask => StaticTile ? TopologyAttrs.GetValueOrDefault("static_tile_bg_mask", "") : "";
	public float StaticBackgroundThreshold => float.TryParse(TopologyAttrs.GetValueOrDefault("static_tile_bg_mask_threshold"),
		NumberStyles.Float, CultureInfo.InvariantCulture, out float threshold) ? threshold : 0.5f;

	/// <summary>"ff12abcd" / "0xff12abcd" / "12abcd" → ARGB.</summary>
	public static uint ParseArgb(string s)
	{
		s = s.Trim();
		if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
			s = s[2..];
		uint v = uint.Parse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
		return s.Length <= 6 ? v | 0xFF000000 : v;
	}

	/// <summary>ARGB (as written in Noita data) → the RGBA-packed value PngImage.GetPixel returns.</summary>
	public static uint ArgbToPixel(uint argb) =>
		(argb >> 16 & 0xFF) | (argb & 0xFF00) | (argb & 0xFF) << 16 | (argb & 0xFF000000);

	private static float F(XElement e, string name, float fallback = 0) =>
		e.Attribute(name) is { } a && float.TryParse(a.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : fallback;

	private static int I(XElement e, string name, int fallback = 0) => (int)MathF.Round(F(e, name, fallback));

	private static bool B(XElement e, string name) => e.Attribute(name)?.Value is "1" or "true";

	private static bool B(XElement e, string name, bool fallback) => e.Attribute(name)?.Value is { } v ? v.Trim() is "1" or "true" : fallback;

	public static BiomeDef Parse(string file, string xml)
	{
		var d = new BiomeDef { File = file };
		XElement root = EntityXml.ParseXml(xml);
		XElement topo = root?.Element("Topology");
		if (topo != null) {
			foreach (XAttribute a in topo.Attributes())
				d.TopologyAttrs[a.Name.LocalName] = a.Value;
			d.Name = topo.Attribute("name")?.Value ?? "";
			d.Type = topo.Attribute("type")?.Value ?? "";
			d.WangTemplate = topo.Attribute("wang_template_file")?.Value ?? "";
			d.StaticTile = topo.Attribute("static_tile")?.Value == "1";
			d.LuaScript = topo.Attribute("lua_script")?.Value ?? "";
			d.BackgroundImage = topo.Attribute("background_image")?.Value ?? "";
			d.WangMapWidth = Math.Max(1, I(topo, "wang_map_width", 256));
			d.WangMapHeight = Math.Max(1, I(topo, "wang_map_height", 256));
			d.NoiseBiomeEdges = B(topo, "noise_biome_edges", true);
			d.BigNoiseBiomeEdges = B(topo, "big_noise_biome_edges", true);
			d.FatBiomeEdges = B(topo, "fat_biome_edges", false);
			foreach (XElement rc in topo.Element("RandomMaterials")?.Elements("RandomColor") ?? Enumerable.Empty<XElement>()) {
				string input = rc.Attribute("input_color")?.Value, outputs = rc.Attribute("output_colors")?.Value;
				if (input == null || string.IsNullOrWhiteSpace(outputs))
					continue;
				d.RandomColors[ParseArgb(input)] = outputs.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(ParseArgb).ToArray();
			}
			if (topo.Element("BitmapCaves") is { } caves) {
				d.CaveCountMin = I(caves, "cave_count_min");
				d.CaveCountMax = I(caves, "cave_count_max");
				foreach (XElement cs in caves.Element("structures")?.Elements("CaveStructure") ?? Enumerable.Empty<XElement>())
					d.CaveStructures.Add(new BiomeCaveStructure {
						Image = cs.Attribute("image_file")?.Value ?? "",
						MinX = I(cs, "aabb_min_x"), MaxX = I(cs, "aabb_max_x"), MinY = I(cs, "aabb_min_y"), MaxY = I(cs, "aabb_max_y"),
						CountMin = I(cs, "count_min"), CountMax = I(cs, "count_max"),
					});
			}
		}
		foreach (XElement vc in root?.Descendants("VegetationComponent") ?? Enumerable.Empty<XElement>()) {
			if (vc.Attribute("_enabled")?.Value == "0")
				continue;
			d.Vegetation.Add(new BiomeVegetation {
				Image = vc.Attribute("tree_image_file")?.Value ?? "",
				Material = vc.Attribute("tree_material")?.Value ?? "",
				OnTopOf = vc.Attribute("material_on_top_of")?.Value ?? "",
				Probability = F(vc, "tree_probability"), Width = Math.Max(4, F(vc, "tree_width", 50)), ExtraY = F(vc, "tree_extra_y"),
				Seed = (int)F(vc, "rand_seed"),
			});
		}
		foreach (XElement mc in root?.Element("Materials")?.Elements("MaterialComponent") ?? Enumerable.Empty<XElement>()) {
			if (mc.Attribute("_enabled")?.Value == "0")
				continue;
			d.Layers.Add(new BiomeMaterialLayer {
				Material = mc.Attribute("material_name")?.Value ?? "",
				IsRare = B(mc, "is_rare"),
				Min = F(mc, "material_min"), Max = F(mc, "material_max"),
				LimitY = B(mc, "limit_y"), LimitMinY = F(mc, "limit_min_y"), LimitMaxY = F(mc, "limit_max_y", 1e9f),
				UsePolka = B(mc, "rare_use_polka"), UsePerlin = B(mc, "rare_use_perlin"), PolkaBoxed = B(mc, "rare_polka_is_boxed"),
				PolkaProbability = F(mc, "rare_polka_probability"), RadiusLow = F(mc, "rare_polka_radius_low"), RadiusHigh = F(mc, "rare_polka_radius_high"),
				ScaleX = F(mc, "rare_scale_x", 0.05f), ScaleY = F(mc, "rare_scale_y", 0.05f),
				RequiredMin = F(mc, "rare_required_min"), RequiredMax = F(mc, "rare_required_max", 10),
			});
			var c = new BiomeMaterials.Component { Material = mc.Attribute("material_name")?.Value ?? "" };
			c.Index = I(mc, "material_index", c.Index);
			c.Min = F(mc, "material_min", c.Min);
			c.Max = F(mc, "material_max", c.Max);
			c.AddPerlin = B(mc, "add_perlin", c.AddPerlin);
			c.AddPerlinScaleX = F(mc, "add_perlin_scale_x", c.AddPerlinScaleX);
			c.AddPerlinScaleY = F(mc, "add_perlin_scale_y", c.AddPerlinScaleY);
			c.IsRare = B(mc, "is_rare", c.IsRare);
			c.LimitY = B(mc, "limit_y", c.LimitY);
			c.LimitMinY = F(mc, "limit_min_y", c.LimitMinY);
			c.LimitMaxY = F(mc, "limit_max_y", c.LimitMaxY);
			c.RarePerlin = B(mc, "rare_use_perlin", c.RarePerlin);
			c.RareFbm = B(mc, "rare_use_fbm_perlin", c.RareFbm);
			c.RarePolka = B(mc, "rare_use_polka", c.RarePolka);
			c.OffsetBySeed = B(mc, "rare_offset_by_seed", c.OffsetBySeed);
			c.RareScaleX = F(mc, "rare_scale_x", c.RareScaleX);
			c.RareScaleY = F(mc, "rare_scale_y", c.RareScaleY);
			c.RareOffsetX = F(mc, "rare_offset_x", c.RareOffsetX);
			c.RareOffsetY = F(mc, "rare_offset_y", c.RareOffsetY);
			c.PolkaLow = F(mc, "rare_polka_radius_low", c.PolkaLow);
			c.PolkaHigh = F(mc, "rare_polka_radius_high", c.PolkaHigh);
			c.PolkaBoxed = B(mc, "rare_polka_is_boxed", c.PolkaBoxed);
			c.PolkaProbability = F(mc, "rare_polka_probability", c.PolkaProbability);
			c.RequiredMin = F(mc, "rare_required_min", c.RequiredMin);
			c.RequiredMax = F(mc, "rare_required_max", c.RequiredMax);
			c.IsPolygon = B(mc, "is_polygon", c.IsPolygon);
			c.Polygon = (mc.Element("polygon")?.Elements("Vec2") ?? Enumerable.Empty<XElement>()).Select(v => (F(v, "x"), F(v, "y"))).ToArray();
			d.MaterialComponents.Add(c);
		}
		return d;
	}
}

/// <summary>data/biome/_biomes_all.xml plus the biome map: which biome each 512 × 512 cell of the world is.</summary>
public sealed class BiomeTable
{
	public const int CellSize = 512;

	public readonly Dictionary<uint, (string file, int heightIndex)> ByColor = new();
	public PngImage Map;
	public PngImage SourceMap;
	public int OffsetY;
	public int OffsetX;
	public int RealWidth => (SourceMap ?? Map).Width;
	public int RealHeight => (SourceMap ?? Map).Height;

	public static BiomeTable Load(NoitaVfs vfs, string allFile = "data/biome/_biomes_all.xml")
	{
		var t = new BiomeTable();
		XElement root = EntityXml.ParseXml(vfs.ReadText(allFile));
		string mapFile = root?.Attribute("biome_image_map")?.Value ?? "data/biome_impl/biome_map.png";
		t.OffsetY = int.TryParse(root?.Attribute("biome_offset_y")?.Value, out int oy) ? oy : 0;
		foreach (XElement b in root?.Elements("Biome") ?? Enumerable.Empty<XElement>()) {
			string color = b.Attribute("color")?.Value, file = b.Attribute("biome_filename")?.Value;
			if (color == null || file == null)
				continue;
			t.ByColor[BiomeDef.ArgbToPixel(BiomeDef.ParseArgb(color))] = (file, int.TryParse(b.Attribute("height_index")?.Value, out int h) ? h : 0);
		}
		t.Map = PngImage.Decode(vfs.ReadBytes(mapFile));
		return t;
	}

	/// <summary>
	/// A map of another width (new game+'s and the nightmare mod's are 64 wide, the base map 70) laid into
	/// <paramref name="width"/> columns about the same centre (map column width/2 is world cell 0 in both): the base
	/// map's column numbers name the same places on it. The columns past a narrower map's sides hold no biome: in Noita
	/// they are the parallel worlds (the map again, parallel sub-worlds); wrapped in here they put its edge columns in
	/// the world twice (an orb room twice, 2026-10-16).
	/// </summary>
	public static PngImage Recentre(PngImage map, int width)
	{
		if (map.Width == width)
			return map;
		var r = new PngImage(width, map.Height);
		for (int y = 0; y < map.Height; y++)
			for (int x = 0; x < width; x++) {
				int sx = x - width / 2 + map.Width / 2;
				if (sx >= 0 && sx < map.Width)
					Array.Copy(map.Rgba, (y * map.Width + sx) * 4, r.Rgba, (y * width + x) * 4, 4);
			}
		return r;
	}

	/// <summary>Biome file at a map cell, or null.</summary>
	public string At(int mx, int my) =>
		mx < 0 || my < 0 || mx >= Map.Width || my >= Map.Height ? null : ByColor.TryGetValue(Map.GetPixel(mx, my) | 0xFF000000, out var b) ? b.file : null;

	/// <summary>Sub-worlds: the edge rows continue vertically, and columns repeat at the map's own width.</summary>
	public string AtExtended(int mx, int my)
	{
		PngImage map = SourceMap ?? Map;
		int x = ((mx - (Map.Width - map.Width) / 2) % map.Width + map.Width) % map.Width;
		int y = Math.Clamp(my, 0, map.Height - 1);
		return ByColor.TryGetValue(map.GetPixel(x, y) | 0xFF000000, out var b) ? b.file : null;
	}

	/// <summary>
	/// BiomeMapGetVerticalPositionInsideBiome: how far down (0 top … 1 bottom) a Noita world point is inside the
	/// biome's span in its map column.
	/// </summary>
	public double VerticalPosition(string biome, int x, int y)
	{
		int cx = WorldGenerator.FloorDiv(x - OffsetX, CellSize) + Map.Width / 2;
		int top = int.MaxValue, bottom = int.MinValue;
		for (int my = 0; my < Map.Height; my++)
			if (At(cx, my) == biome) {
				top = Math.Min(top, my);
				bottom = Math.Max(bottom, my);
			}
		if (bottom < top)
			return 0.5;
		double y0 = (top - OffsetY) * (double)CellSize, y1 = (bottom + 1 - OffsetY) * (double)CellSize;
		return Math.Clamp((y - y0) / (y1 - y0), 0, 1);
	}

	/// <summary>Biome file at a Noita world point, or null.</summary>
	public string AtWorld(int x, int y) => At(WorldGenerator.FloorDiv(x - OffsetX, CellSize) + Map.Width / 2, WorldGenerator.FloorDiv(y, CellSize) + OffsetY);

	/// <summary>Bounding box of a biome's cells on the map (inclusive), or null when absent.</summary>
	public (int x0, int y0, int x1, int y1)? Extent(string biomeFile)
	{
		int x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1;
		for (int y = 0; y < Map.Height; y++)
			for (int x = 0; x < Map.Width; x++)
				if (At(x, y) == biomeFile) {
					x0 = Math.Min(x0, x);
					y0 = Math.Min(y0, y);
					x1 = Math.Max(x1, x);
					y1 = Math.Max(y1, y);
				}
		return x1 < 0 ? null : (x0, y0, x1, y1);
	}
}
