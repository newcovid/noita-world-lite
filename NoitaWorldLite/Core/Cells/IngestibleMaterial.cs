namespace NoitaWorld.Core.Cells;

internal static class IngestibleMaterial
{
	// The platforming eater checks the installed ingestion vector and these four material IDs.
	internal static bool Solid(MaterialDef material) => material.Kind is CellKind.Powder or CellKind.Solid &&
		(material.Ingestion.Count > 0 || material.Name is "meat" or "cheese_static" or "fungi" or "sand_herb_vapour");

	internal static bool IsHoney(MaterialDef material) =>
		material != null && (material.Name == "honey" || material.Parent == "honey");

	internal static bool CountsAsFood(MaterialDef material) =>
		material != null && (material.Tags.Contains("[food]") || material.Name == "fusion_honey");

	internal static bool CanSip(NoitaMaterials rules, ushort material, bool isLoose, out bool canTakeHost)
	{
		canTakeHost = false;
		if (rules == null || material == 0 || material >= rules.Table.Count)
			return false;
		ushort effective = rules.EffectiveOf(material);
		MaterialDef def = rules.Defs[effective];
		bool drinkableFluid = (rules.LiquidCell[material] && !rules.Sand[material]) || IsHoney(def);
		if (drinkableFluid) {
			bool eligible = def.Ingestion.Count > 0 || def.Tags.Contains("[blood]") || def.Tags.Contains("[food]") ||
				def.Name is "water" or "honey" || def.Parent == "honey";
			if (!eligible)
				return false;
			canTakeHost = rules.LiquidKind[material] != 0;
			return isLoose || canTakeHost;
		}
		return isLoose && Solid(def);
	}
}
