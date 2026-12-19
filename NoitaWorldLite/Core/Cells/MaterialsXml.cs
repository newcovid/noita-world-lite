using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

/// <summary>One material from materials.xml with inheritance (CellDataChild _parent) already applied.</summary>
public sealed class MaterialDef
{
	public string Name;
	public string Parent;
	public bool InheritReactions;
	internal int ThermalResolveOrder = int.MaxValue;
	public readonly Dictionary<string, string> Attr = new(StringComparer.Ordinal);
	/// <summary>Attributes this material's own element sets (the rest of <see cref="Attr"/> comes from its parent).</summary>
	public readonly HashSet<string> Own = new(StringComparer.Ordinal);
	public readonly HashSet<string> Tags = new(StringComparer.Ordinal);
	internal IEnumerable<string> FactoryTags => PreviousTags == null ? Tags : Tags.Concat(PreviousTags).Distinct();
	private HashSet<string> PreviousTags;
	internal void RetainRegisteredTags(MaterialDef previous) => PreviousTags = new(previous.FactoryTags, StringComparer.Ordinal);
	public XElement Graphics;
	internal XElement ParticleEffect;
	/// <summary>&lt;ExplosionConfig&gt;: the material explodes when it burns out (gunpowder_explosive...).</summary>
	public XElement Explosion;
	/// <summary>Status effects applied by touching or standing in the material.</summary>
	public readonly List<string> Stains = new();
	/// <summary>Status effects and their authored dose per ingested cell.</summary>
	public readonly List<(string Status, float Amount)> Ingestion = new();
	/// <summary>Explicit Wang colours of repeated declarations in XML order. Map inputs use both rock_box2d colours.</summary>
	public readonly List<string> OtherWangColors = new();

	public string S(string key, string fallback = "") => Attr.TryGetValue(key, out string v) ? v : fallback;

	public float F(string key, float fallback = 0) =>
		Attr.TryGetValue(key, out string v) && float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? f : fallback;

	public bool B(string key, bool fallback = false) => Attr.TryGetValue(key, out string v) ? v is "1" or "true" : fallback;

	/// <summary>How the cell moves: Noita encodes powders and static solids as liquids with flags.</summary>
	public CellKind Kind => S("cell_type", "liquid") switch {
		"gas" => CellKind.Gas,
		"fire" => CellKind.Fire,
		"solid" => CellKind.Solid, // box2d (rigid body) materials: static as loose cells
		_ => B("liquid_static") ? CellKind.Solid : B("liquid_sand") ? CellKind.Powder : CellKind.Liquid,
	};

	/// <summary>Rigid-body material (cell_type solid): lives in physics bodies, not as loose cells.</summary>
	public bool IsBox2D => S("cell_type") == "solid";
}

/// <summary>A reaction: input cells (names or [tags]) next to each other turn into the outputs with a probability.</summary>
public sealed class ReactionDef
{
	/// <summary>Percent per check; Noita writes fractions too (`probability="0.3"`).</summary>
	public float Probability;
	internal float AudioVolume1;
	public string In1, In2, In3, Out1, Out2, Out3;
	public int BlobRadius1, BlobRadius2;
	/// <summary>
	/// blob_restrict_to_input_material1/2: a blob takes only the input's material, reached from the cell along rays.
	/// On unless written "0" (Noita's default: a vanilla acid blob that names neither is restricted).
	/// </summary>
	public bool BlobRestrict1 = true, BlobRestrict2 = true;
	public bool Fast, DestroyLonely;
	public int ReqLifetime;
	public string Direction = "", Entity = "", CosmeticParticle = "";
	internal XElement Explosion;
	internal float ExplosionChance, ExplosionMin, ExplosionMax;
	/// <summary>ReqReaction: fires when the requirement (input 2) is missing around input 1, e.g. grass without air.</summary>
	public bool IsRequirement;

	public ReactionDef Clone() => (ReactionDef)MemberwiseClone();

	public override string ToString() => $"{In1}+{In2}{(In3 != null ? "+" + In3 : "")} -> {Out1}+{Out2} @{Probability}";
}

/// <summary>Parses Noita's materials.xml (read from data.wak at runtime) into definitions and a cell table.</summary>
public static class MaterialsXml
{
	public static (List<MaterialDef> materials, List<ReactionDef> reactions) Parse(string xml) =>
		Parse(EntityXml.ParseXml(xml), includeReactions: true);

	internal static (List<MaterialDef> materials, List<ReactionDef> reactions) Parse(XElement root, bool includeReactions)
	{
		var resolved = new Dictionary<string, MaterialDef>(StringComparer.Ordinal);
		var firstWang = new Dictionary<string, string>(StringComparer.Ordinal);
		var wangAliases = new Dictionary<string, List<string>>(StringComparer.Ordinal);
		var order = new List<string>();
		var pendingChildren = new List<XElement>();
		var reactions = new List<ReactionDef>();
		foreach (XElement el in root.Elements()) {
			string tag = el.Name.LocalName;
			if (tag is "CellData" or "CellDataChild") {
				string name = (string)el.Attribute("name");
				if (string.IsNullOrEmpty(name))
					continue;
				string wang = (string)el.Attribute("wang_color");
				if (firstWang.TryAdd(name, wang)) order.Add(name);
				else {
					if (!wangAliases.TryGetValue(name, out var aliases)) {
						wangAliases.Add(name, aliases = new());
						if (firstWang[name] is { Length: > 0 } first) aliases.Add(first);
					}
					if (!string.IsNullOrEmpty(wang)) aliases.Add(wang);
				}
				if (tag == "CellData") Register(el, null);
				else pendingChildren.Add(el);
			}
			else if (includeReactions && (tag is "Reaction" or "ReqReaction")) {
				reactions.Add(ParseReaction(el, tag == "ReqReaction"));
			}
		}
		// The native pass copies the current parent when it registers a child, then fills the pending slot from the tail.
		// A later registration can replace a named profile without changing previously copied children.
		while (pendingChildren.Count > 0) {
			int before = pendingChildren.Count;
			for (int i = 0; i < pendingChildren.Count;) {
				var child = pendingChildren[i];
				string parent = (string)child.Attribute("_parent");
				if (parent == null || !resolved.TryGetValue(parent, out var parentDef)) {
					i++;
					continue;
				}
				pendingChildren[i] = pendingChildren[^1];
				pendingChildren.RemoveAt(pendingChildren.Count - 1);
				Register(child, parentDef);
			}
			if (pendingChildren.Count == before) break;
		}
		foreach (var (name, aliases) in wangAliases)
			if (resolved.TryGetValue(name, out var material)) material.OtherWangColors.AddRange(aliases);
		return (order.Where(resolved.ContainsKey).Select(name => resolved[name]).ToList(), reactions);

		void Register(XElement el, MaterialDef p)
		{
			string name = (string)el.Attribute("name");
			resolved.TryGetValue(name, out var previous);
			var def = new MaterialDef { Name = name, ThermalResolveOrder = previous?.ThermalResolveOrder ?? resolved.Count };
			if (p != null) {
				def.Parent = p.Name;
				foreach (var kv in p.Attr)
					def.Attr[kv.Key] = kv.Value;
				def.Tags.UnionWith(p.Tags);
				def.Graphics = p.Graphics;
				def.Explosion = p.Explosion;
				def.Stains.AddRange(p.Stains);
				def.Ingestion.AddRange(p.Ingestion);
			}
			foreach (XAttribute a in el.Attributes()) {
				def.Attr[a.Name.LocalName] = a.Value;
				def.Own.Add(a.Name.LocalName);
			}
			def.InheritReactions = def.B("_inherit_reactions");
			if (el.Attribute("tags") is { } tags) {
				def.Tags.Clear();
				foreach (string t in tags.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
					def.Tags.Add(t);
			}
			if (previous != null)
				def.RetainRegisteredTags(previous);
			if (el.Element("Graphics") is { } g)
				def.Graphics = def.Graphics == null ? g : MergeGraphics(def.Graphics, g);
			// The native catalogue registers surface effects only for materials with their own ParticleEffect.
			if (el.Element("ParticleEffect") is { } particleEffect)
				def.ParticleEffect = particleEffect;
			if (el.Element("ExplosionConfig") is { } ex)
				def.Explosion = ex;
			// stains are declared two ways: the older status_effects="ID" attribute (70 of vanilla's materials: berserkium,
			// pheromone, healthium, polymorphine…) and <StatusEffects><Stains>. A child's own stains replace its parent's.
			if (el.Attribute("status_effects") is { } statusAttr) {
				def.Stains.Clear();
				def.Stains.AddRange(statusAttr.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
			}
			if (el.Element("StatusEffects") is { } se) {
				if (se.Element("Stains") is { } st) {
					def.Stains.Clear();
					def.Stains.AddRange(st.Elements("StatusEffect").Select(e => (string)e.Attribute("type")).Where(s => s != null));
				}
				if (se.Element("Ingestion") is { } ing) {
					def.Ingestion.Clear();
					foreach (XElement effect in ing.Elements("StatusEffect")) {
						if ((string)effect.Attribute("type") is not string status) continue;
						float.TryParse((string)effect.Attribute("amount"), NumberStyles.Float, CultureInfo.InvariantCulture, out float amount);
						def.Ingestion.Add((status, float.IsFinite(amount) ? amount : 0f));
					}
				}
			}
			resolved[name] = def;
		}
	}

	/// <summary>
	/// A child's &lt;Graphics&gt; over its parent's: Noita keeps the graphics fields flat in the material, so the child
	/// inherits every attribute it leaves out (a child naming only its texture keeps the parent's colour), and an
	/// element it declares (&lt;Edge&gt;) replaces the parent's of that name.
	/// </summary>
	private static XElement MergeGraphics(XElement parent, XElement child)
	{
		var merged = new XElement(parent);
		foreach (XAttribute a in child.Attributes())
			merged.SetAttributeValue(a.Name, a.Value);
		foreach (XElement e in child.Elements()) {
			merged.Elements(e.Name).Remove();
			merged.Add(new XElement(e));
		}
		return merged;
	}

	private static ReactionDef ParseReaction(XElement el, bool requirement)
	{
		string A(string n) => (string)el.Attribute(n);
		int I(string n) => int.TryParse(A(n), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;
		var explosion = el.Element("ExplosionConfig");
		float Blast(string field, float fallback) => float.TryParse((string)explosion?.Attribute(field),
			NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : fallback;
		return new ReactionDef {
			IsRequirement = requirement,
			Probability = float.TryParse(A("probability"), NumberStyles.Float, CultureInfo.InvariantCulture, out float p) ? p : 0,
			AudioVolume1 = float.TryParse(A("audio_fx_volume_1"), NumberStyles.Float, CultureInfo.InvariantCulture, out float gain) &&
				float.IsFinite(gain) && gain > 0 ? gain : 0,
			In1 = A("input_cell1"), In2 = A("input_cell2"), In3 = A("input_cell3"),
			Out1 = A("output_cell1"), Out2 = A("output_cell2"), Out3 = A("output_cell3"),
			BlobRadius1 = I("blob_radius1"), BlobRadius2 = I("blob_radius2"),
			BlobRestrict1 = A("blob_restrict_to_input_material1") is not ("0" or "false"), BlobRestrict2 = A("blob_restrict_to_input_material2") is not ("0" or "false"),
			Fast = A("fast_reaction") == "1", DestroyLonely = A("destroy_horizontally_lonely_pixels") == "1",
			ReqLifetime = I("req_lifetime"), Direction = A("direction") ?? "", Entity = A("entity") ?? "",
			CosmeticParticle = A("cosmetic_particle") ?? "",
			Explosion = explosion, ExplosionChance = Blast("cell_explosion_probability", 0),
			ExplosionMin = Blast("cell_explosion_radius_min", 5), ExplosionMax = Blast("cell_explosion_radius_max", 150),
		};
	}

	/// <summary>"AARRGGBB" (Noita's order) → 0xAABBGGRR, the byte order of an RGBA pixel buffer.</summary>
	public static uint ArgbHexToRgba(string hex, uint fallback = 0xFFFF00FF)
	{
		if (string.IsNullOrEmpty(hex) || !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint argb))
			return fallback;
		if (hex.Length <= 6)
			argb |= 0xFF000000;
		uint a = argb >> 24, r = argb >> 16 & 0xFF, g = argb >> 8 & 0xFF, b = argb & 0xFF;
		return a << 24 | b << 16 | g << 8 | r;
	}
}
