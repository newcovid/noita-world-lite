using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Data;

/// <summary>A Noita material (data/materials.xml CellData / CellDataChild), with inheritance resolved.</summary>
public sealed class MaterialInfo
{
	public string Name { get; init; }
	public string UiName { get; init; }
	/// <summary>liquid, solid, gas, fire (Noita cell_type; "liquid" with liquid_sand=1 is powder/sand).</summary>
	public string CellType { get; init; }
	public bool IsSand { get; init; }
	public bool IsStatic { get; init; }
	public bool OnFire { get; init; }
	public string[] Tags { get; init; } = Array.Empty<string>();
	/// <summary>Representative colour as 0xAARRGGBB.</summary>
	public uint Color { get; init; }
	public Dictionary<string, string> Attrs { get; init; } = new();

	public bool HasTag(string tag) => Tags.Contains(tag);
	public byte A => (byte)(Color >> 24);
	public byte R => (byte)(Color >> 16);
	public byte G => (byte)(Color >> 8);
	public byte B => (byte)Color;

	public override string ToString() => Name;
}

public sealed class Materials
{
	public const string Path = "data/materials.xml";

	private readonly Dictionary<string, MaterialInfo> _byName = new(StringComparer.Ordinal);
	private readonly Dictionary<string, int> _idByName = new(StringComparer.Ordinal);
	private readonly MaterialInfo[] _ordered;
	private readonly (string Name, bool Sand, bool Static, bool ParticleFx)[] _factoryLiquids;
	public IReadOnlyCollection<MaterialInfo> All => _ordered;
	public IReadOnlyList<MaterialInfo> Ordered => _ordered;

	public MaterialInfo this[string name] => name != null && _byName.TryGetValue(name, out var m) ? m : null;
	public int IndexOf(string name) => !string.IsNullOrEmpty(name) && _idByName.TryGetValue(name, out int id) ? id : -1;
	public MaterialInfo AtIndex(int id) => (uint)id < (uint)_ordered.Length ? _ordered[id] : null;

	internal IEnumerable<string> FactoryLiquids(bool sand, bool includeStatic, bool includeParticleFx) =>
		_factoryLiquids.Where(m => m.Sand == sand && (includeStatic || !m.Static) && (includeParticleFx || !m.ParticleFx))
			.Select(m => m.Name);

	public Materials(NoitaVfs vfs)
	{
		XElement root = EntityXml.ParseXml(vfs.ReadText(Path));
		// The native pass walks the registered material IDs for the Lua factory lists.
		_factoryLiquids = MaterialsXml.Parse(root, includeReactions: false).materials
			.Where(m => m.Name != "air" && m.S("cell_type", "liquid") == "liquid")
			.OrderBy(m => m.ThermalResolveOrder)
			.Select(m => (m.Name, m.B("liquid_sand"), m.B("liquid_static"), m.B("is_just_particle_fx")))
			.ToArray();
		var raw = new Dictionary<string, (Dictionary<string, string> attrs, XElement el)>(StringComparer.Ordinal);
		foreach (XElement el in root.Elements().Where(e => e.Name.LocalName is "CellData" or "CellDataChild")) {
			var attrs = el.Attributes().ToDictionary(a => a.Name.LocalName, a => a.Value, StringComparer.Ordinal);
			if (attrs.TryGetValue("name", out string name))
				raw[name] = (attrs, el);
		}
		var resolved = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
		Dictionary<string, string> Resolve(string name, int depth)
		{
			if (resolved.TryGetValue(name, out var r))
				return r;
			if (!raw.TryGetValue(name, out var entry))
				return new Dictionary<string, string>();
			var merged = new Dictionary<string, string>(StringComparer.Ordinal);
			if (entry.attrs.TryGetValue("_parent", out string parent) && depth < 16)
				foreach (var kv in Resolve(parent, depth + 1))
					merged[kv.Key] = kv.Value;
			foreach (var kv in entry.attrs)
				merged[kv.Key] = kv.Value;
			XElement gfx = entry.el.Element("Graphics");
			if (gfx != null) {
				if ((string)gfx.Attribute("color") is { } c)
					merged["@graphics_color"] = c;
				if ((string)gfx.Attribute("texture_file") is { } t && t.Length > 0)
					merged["@texture_file"] = t;
			}
			resolved[name] = merged;
			return merged;
		}

		var ordered = new List<MaterialInfo>(raw.Count);
		foreach (string name in raw.Keys) {
			var a = Resolve(name, 0);
			uint color = ParseColor(a.GetValueOrDefault("@graphics_color")) ?? ParseColor(a.GetValueOrDefault("wang_color")) ?? 0xFFFF00FF;
			if (a.GetValueOrDefault("@texture_file") is { } tex && vfs.Exists(tex)) {
				try {
					color = AverageColor(PngImage.Decode(vfs.ReadBytes(tex))) ?? color;
				}
				catch (Exception) {
				}
			}
			var info = new MaterialInfo {
				Name = name,
				UiName = a.GetValueOrDefault("ui_name", name),
				CellType = a.GetValueOrDefault("cell_type", "liquid"),
				IsSand = a.GetValueOrDefault("liquid_sand") == "1",
				IsStatic = a.GetValueOrDefault("liquid_static") == "1",
				OnFire = a.GetValueOrDefault("on_fire") == "1",
				Tags = a.GetValueOrDefault("tags", "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
					.Select(t => t.Trim('[', ']')).ToArray(),
				Color = color,
				Attrs = a,
			};
			_idByName[name] = ordered.Count;
			ordered.Add(info);
			_byName[name] = info;
		}
		_ordered = ordered.ToArray();
	}

	/// <summary>Noita colours are written AARRGGBB in hex.</summary>
	public static uint? ParseColor(string hex)
	{
		if (string.IsNullOrEmpty(hex))
			return null;
		hex = hex.Trim();
		if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
			hex = hex[2..];
		if (!uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v))
			return null;
		return hex.Length <= 6 ? 0xFF000000 | v : v;
	}

	private static uint? AverageColor(PngImage img)
	{
		long r = 0, g = 0, b = 0, n = 0;
		for (int i = 0; i < img.Rgba.Length; i += 4) {
			if (img.Rgba[i + 3] < 128)
				continue;
			r += img.Rgba[i];
			g += img.Rgba[i + 1];
			b += img.Rgba[i + 2];
			n++;
		}
		if (n == 0)
			return null;
		return 0xFF000000 | (uint)(r / n) << 16 | (uint)(g / n) << 8 | (uint)(b / n);
	}
}
