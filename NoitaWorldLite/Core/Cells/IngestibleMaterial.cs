namespace NoitaWorld.Core.Cells;

internal static class IngestibleMaterial
{
	// The platforming eater checks the installed ingestion vector and these four material IDs.
	internal static bool Solid(MaterialDef material) => material.Kind is CellKind.Powder or CellKind.Solid &&
		(material.Ingestion.Count > 0 || material.Name is "meat" or "cheese_static" or "fungi" or "sand_herb_vapour");
}
