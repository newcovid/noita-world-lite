using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.Entities;

/// <summary>A component as written in an entity file: raw attribute strings plus sub-objects (config_explosion, ...).</summary>
public sealed class ComponentDef
{
	public string Type { get; init; }
	public Dictionary<string, string> Attrs { get; init; } = new(StringComparer.Ordinal);
	public Dictionary<string, Dictionary<string, string>> Objects { get; init; } = new(StringComparer.Ordinal);
	internal object CachedSeed;
	internal object CachedSeedOwner;

	public ComponentDef Clone() => new() {
		Type = Type,
		Attrs = new Dictionary<string, string>(Attrs, StringComparer.Ordinal),
		Objects = Objects.ToDictionary(kv => kv.Key, kv => new Dictionary<string, string>(kv.Value, StringComparer.Ordinal), StringComparer.Ordinal),
	};

	/// <summary>Applies an override (from a &lt;Base&gt; block): its attributes and sub-object attributes win.</summary>
	public void Merge(ComponentDef over)
	{
		foreach (var kv in over.Attrs)
			Attrs[kv.Key] = kv.Value;
		foreach (var obj in over.Objects) {
			if (!Objects.TryGetValue(obj.Key, out var bag))
				Objects[obj.Key] = bag = new Dictionary<string, string>(StringComparer.Ordinal);
			foreach (var kv in obj.Value)
				bag[kv.Key] = kv.Value;
		}
	}

	public string Attr(string name, string fallback = null) => Attrs.TryGetValue(name, out string v) ? v : fallback;
}

/// <summary>A fully resolved entity file (bases applied).</summary>
public sealed class EntityDef
{
	public string File { get; init; }
	public string Name { get; set; } = "";
	/// <summary>Authored root scale, inherited from Base and overridden by this entity's _Transform.</summary>
	public float ScaleX { get; set; } = 1;
	public float ScaleY { get; set; } = 1;
	public List<string> Tags { get; } = new();
	private string[] _authoredTagsArray;
	internal string[] AuthoredTagsArray => _authoredTagsArray ??= Tags.Count == 0 ? Array.Empty<string>() : Tags.ToArray();
	public List<ComponentDef> Components { get; } = new();
	public List<EntityDef> Children { get; } = new();
}

/// <summary>Parses Noita entity XML with &lt;Base file=...&gt; inheritance and per-file caching.</summary>
public sealed class EntityXml
{
	private readonly NoitaVfs _vfs;
	private readonly Dictionary<string, EntityDef> _cache = new(StringComparer.Ordinal);
	private readonly HashSet<string> _loading = new(StringComparer.Ordinal);

	public EntityXml(NoitaVfs vfs) => _vfs = vfs;

	public bool Exists(string file) => _vfs.Exists(file);

	/// <summary>Returns the resolved definition (shared, do not mutate) or null when the file is missing/unparseable.</summary>
	public EntityDef Load(string file)
	{
		file = WakArchive.Normalize(file.Trim());
		lock (_cache) {
			if (_cache.TryGetValue(file, out var cached))
				return cached;
			if (!_loading.Add(file))
				return null; // inheritance cycle
			try {
				EntityDef def = null;
				if (_vfs.Exists(file)) {
					XElement root = ParseXml(_vfs.ReadText(file));
					if (root != null)
						def = Resolve(root, file);
				}
				_cache[file] = def;
				return def;
			}
			finally {
				_loading.Remove(file);
			}
		}
	}

	private EntityDef Resolve(XElement el, string file)
	{
		var def = new EntityDef { File = file, Name = (string)el.Attribute("name") ?? "" };
		AddTags(def.Tags, (string)el.Attribute("tags"));
		Span<bool> stackUsed = stackalloc bool[128];
		foreach (XElement child in el.Elements()) {
			string tag = child.Name.LocalName;
			if (tag == "Base") {
				EntityDef baseDef = Load((string)child.Attribute("file") ?? "");
				List<ComponentDef> overrides = null;
				foreach (XElement e in child.Elements())
					if (e.Name.LocalName.EndsWith("Component", StringComparison.Ordinal))
						(overrides ??= new()).Add(ParseComponent(e));
				if (baseDef != null) {
					if (def.Name.Length == 0)
						def.Name = baseDef.Name;
					def.ScaleX = baseDef.ScaleX;
					def.ScaleY = baseDef.ScaleY;
					foreach (string t in baseDef.Tags)
						if (!def.Tags.Contains(t))
							def.Tags.Add(t);
					int start = def.Components.Count;
					int baseCount = baseDef.Components.Count;
					for (int i = 0; i < baseCount; i++)
						def.Components.Add(baseDef.Components[i].Clone());
					def.Children.AddRange(baseDef.Children);
					if (overrides is { Count: > 0 }) {
						Span<bool> used = baseCount <= stackUsed.Length ? stackUsed.Slice(0, baseCount) : new bool[baseCount];
						used.Clear();
						List<int> removed = null;
						foreach (ComponentDef over in overrides) {
							int idx = -1;
							for (int i = 0; i < baseCount; i++)
								if (!used[i] && def.Components[start + i].Type == over.Type) {
									idx = start + i;
									used[i] = true;
									break;
								}
							// removal consumes this occurrence in the base's order; later overrides still address the following
							// occurrence. An absent type adds nothing.
							if (NoitaComponent.ToBool(over.Attr("_remove_from_base"))) {
								if (idx >= 0) (removed ??= new()).Add(idx);
								continue;
							}
							if (idx >= 0)
								def.Components[idx].Merge(over);
							else
								def.Components.Add(over);
						}
						if (removed != null) {
							removed.Sort();
							for (int r = removed.Count - 1; r >= 0; r--)
								def.Components.RemoveAt(removed[r]);
						}
					}
				}
				else if (overrides != null) {
					def.Components.AddRange(overrides);
				}
				foreach (XElement e in child.Elements("Entity"))
					def.Children.Add(Resolve(e, file));
			}
			else if (tag == "Entity") {
				def.Children.Add(Resolve(child, file));
			}
			else if (tag.EndsWith("Component")) {
				def.Components.Add(ParseComponent(child));
			}
		}
		// Local transform metadata takes precedence even when written before the Base block (turret_left.xml).
		foreach (XElement transform in el.Elements("_Transform")) {
			def.ScaleX = NoitaComponent.ToFloat((string)transform.Attribute("scale.x"), def.ScaleX);
			def.ScaleY = NoitaComponent.ToFloat((string)transform.Attribute("scale.y"), def.ScaleY);
		}
		return def;
	}

	private static ComponentDef ParseComponent(XElement el)
	{
		var c = new ComponentDef { Type = el.Name.LocalName };
		foreach (XAttribute a in el.Attributes())
			c.Attrs[a.Name.LocalName] = a.Value;
		foreach (XElement sub in el.Elements()) {
			// The native ProjectileComponent loader reads the first child for each named object.
			if (c.Type == "ProjectileComponent" && c.Objects.ContainsKey(sub.Name.LocalName))
				continue;
			var bag = new Dictionary<string, string>(StringComparer.Ordinal);
			if(c.Type=="PathFindingComponent" && sub.Name.LocalName=="jump_trajectories") {
				int index=0;
				foreach(var trajectory in sub.Elements("JumpTrajectory")) {
					foreach(var attribute in trajectory.Attributes())bag[$"{index}.{attribute.Name.LocalName}"]=attribute.Value;
					index++;
				}
				c.Objects[sub.Name.LocalName]=bag;continue;
			}
			// a material inventory's <Material material="oil" count="200"/> entries are its counts by material name, as
			// scripts and Noita keep them (MATERIAL_VEC_DOUBLES)
			if (sub.Name.LocalName == "count_per_material_type") {
				foreach (XElement m in sub.Elements())
					if (m.Attribute("material")?.Value is { Length: > 0 } name)
						bag[name] = m.Attribute("count")?.Value ?? "0";
				c.Objects[sub.Name.LocalName] = bag;
				continue;
			}
			foreach (XAttribute a in sub.Attributes())
				bag[a.Name.LocalName] = a.Value;
			// nested objects one level deeper (e.g. config_explosion inside config) are flattened with a dotted prefix
			foreach (XElement subsub in sub.Elements())
				foreach (XAttribute a in subsub.Attributes())
					bag[subsub.Name.LocalName + "." + a.Name.LocalName] = a.Value;
			c.Objects[sub.Name.LocalName] = bag;
		}
		return c;
	}

	private static void AddTags(List<string> tags, string csv)
	{
		if (string.IsNullOrEmpty(csv))
			return;
		foreach (string t in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
			if (!tags.Contains(t))
				tags.Add(t);
	}

	private static readonly Regex BareAmp = new(@"&(?!(amp|lt|gt|quot|apos|#\d+|#x[0-9a-fA-F]+);)", RegexOptions.Compiled);
	private static readonly Regex Comment = new(@"<!--.*?-->", RegexOptions.Compiled | RegexOptions.Singleline);

	/// <summary>
	/// Noita's XML parser is lenient. The usual problems are patched up front instead of retrying on XmlException
	/// (tML logs every caught exception with a stack trace): comments anywhere (even inside a tag's attribute list, or
	/// containing "--") are dropped, bare '&amp;' escaped, duplicate attributes removed (first wins).
	/// </summary>
	public static XElement ParseXml(string text)
	{
		string fixedText = Comment.Replace(text, " ");
		fixedText = BareAmp.Replace(fixedText, "&amp;");
		fixedText = RemoveDuplicateAttributes(fixedText);
		try {
			return XElement.Parse(fixedText);
		}
		catch (XmlException) {
			try {
				// some files have several top-level elements or trailing junk: wrap and take the first Entity
				return XElement.Parse("<root>" + fixedText + "</root>").Elements().FirstOrDefault();
			}
			catch (XmlException) {
				return FirstElement(fixedText);
			}
		}
	}

	/// <summary>
	/// The first complete element, whatever follows it (firetrap_left.xml closes its Entity twice; Noita stops reading at
	/// the end of the first element). Elements still open where the text ends are closed there (eradicate.xml ends with
	/// an opening tag); null when the text is broken otherwise.
	/// </summary>
	private static XElement FirstElement(string text)
	{
		var settings = new XmlReaderSettings { ConformanceLevel = ConformanceLevel.Fragment, DtdProcessing = DtdProcessing.Ignore };
		var open = new Stack<string>();
		try {
			using var reader = XmlReader.Create(new System.IO.StringReader(text), settings);
			reader.MoveToContent();
			return XNode.ReadFrom(reader) as XElement;
		}
		catch (XmlException) {
		}
		try {
			using var reader = XmlReader.Create(new System.IO.StringReader(text), settings);
			while (reader.Read()) {
				if (reader.NodeType == XmlNodeType.Element && !reader.IsEmptyElement)
					open.Push(reader.Name);
				else if (reader.NodeType == XmlNodeType.EndElement && open.Count > 0)
					open.Pop();
			}
			return null;
		}
		catch (XmlException) {
			if (open.Count == 0)
				return null;
		}
		try {
			return XElement.Parse(text + string.Concat(open.Select(n => "</" + n + ">")));
		}
		catch (XmlException) {
			return null;
		}
	}

	private static readonly Regex Tag = new(@"<([A-Za-z_][\w.]*)(\s[^<>]*?)(/?)>", RegexOptions.Compiled | RegexOptions.Singleline);
	private static readonly Regex Attr = new(@"([A-Za-z_][\w.\-]*)\s*=\s*(""[^""]*""|'[^']*')", RegexOptions.Compiled);

	private static string RemoveDuplicateAttributes(string text) => Tag.Replace(text, m => {
		var seen = new HashSet<string>(StringComparer.Ordinal);
		var kept = new List<string>();
		foreach (Match a in Attr.Matches(m.Groups[2].Value))
			if (seen.Add(a.Groups[1].Value))
				kept.Add(a.Value);
		return "<" + m.Groups[1].Value + (kept.Count > 0 ? " " + string.Join(" ", kept) : "") + m.Groups[3].Value + ">";
	});
}
