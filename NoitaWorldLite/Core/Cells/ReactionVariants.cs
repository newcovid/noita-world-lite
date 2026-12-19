using System;
using System.Collections.Generic;
using System.Linq;

namespace NoitaWorld.Core.Cells;

/// <summary>Resolves the material names and shared tag bindings in an installed factory's reaction templates.</summary>
internal static class ReactionVariants
{
	internal static IEnumerable<string> FactoryTags(MaterialDef d)
	{
		foreach (string tag in d.FactoryTags) yield return tag;
		if (d.Name == "air") yield break;
		yield return "[*]";
		if (d.S("cell_type", "liquid") == "liquid")
			yield return d.B("liquid_sand") ? "[any_powder]" : "[any_liquid]";
	}

	internal static IEnumerable<ReactionDef> Resolve(List<ReactionDef> source, IEnumerable<MaterialDef> materials)
	{
		var ordered = materials.OrderBy(d => d.ThermalResolveOrder).ToArray();
		var tags = new Dictionary<string, List<string>>(StringComparer.Ordinal);
		var templates = new List<ReactionDef>(source);
		foreach (MaterialDef d in ordered) {
			foreach (string tag in FactoryTags(d).Distinct()) {
				if (!tags.TryGetValue(tag, out var names)) tags.Add(tag, names = new());
				names.Add(d.Name);
			}
			if (!d.InheritReactions || d.Parent == null) continue;
			int previousCount = templates.Count;
			for (int i = 0; i < previousCount; i++) {
				var r = templates[i];
				if (r.In1 == d.Parent || r.In2 == d.Parent || r.In3 == d.Parent)
					templates.Add(Substitute(r, text => text == d.Parent ? d.Name : text));
			}
		}
		foreach (var r in templates)
			foreach (var bound in Bind(r, tags)) yield return bound;
	}

	private static IEnumerable<ReactionDef> Bind(ReactionDef r, Dictionary<string, List<string>> tags)
	{
		// Ordinary same-slot tags use the compact lookup. Bind concrete names for cross-slot products,
		// suffixes, independent products and repeated inputs, where one shared choice matters.
		foreach (string text in new[] { r.In1, r.In2, r.In3, r.Out1, r.Out2, r.Out3 }) {
			if (text == null || !text.StartsWith('[')) continue;
			int end = text.IndexOf(']');
			if (end < 1) continue;
			string tag = text[..(end + 1)];
			bool shared = r.In1 == tag && r.In2 == tag || r.In3 == tag ||
				r.Out1 == tag && r.In1 != tag || r.Out2 == tag && r.In2 != tag || r.Out3 == tag;
			if (!shared && !Suffix(r.In1) && !Suffix(r.In2) && !Suffix(r.In3) && !Suffix(r.Out1) && !Suffix(r.Out2) && !Suffix(r.Out3)) continue;
			if (tags.TryGetValue(tag, out var names)) foreach (string name in names) {
				var variant = Substitute(r, value => value?.Replace(tag, name, StringComparison.Ordinal));
				foreach (var bound in Bind(variant, tags)) yield return bound;
			}
			yield break;

			bool Suffix(string value) => value != null && value.Length > tag.Length && value.StartsWith(tag, StringComparison.Ordinal);
		}
		yield return r;
	}

	private static ReactionDef Substitute(ReactionDef r, Func<string, string> replace)
	{
		var copy = r.Clone();
		copy.In1 = replace(r.In1); copy.In2 = replace(r.In2); copy.In3 = replace(r.In3);
		copy.Out1 = replace(r.Out1); copy.Out2 = replace(r.Out2); copy.Out3 = replace(r.Out3);
		return copy;
	}
}
