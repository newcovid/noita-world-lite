using NoitaWorld.Core.Cells;

namespace NoitaWorld.Content.Diagnostics;

/// <summary>Optional observations, bound for the mod lifetime. Call through Observer?. so disabled observations
/// do not allocate event payloads or inspect simulation state.</summary>
internal static class RuntimeDiagnostics
{
	internal static IRuntimeObserver Observer { get; set; }
}

internal interface IRuntimeObserver
{
	void Event(string name, object data);
	void AfterMatterStep(CellWorld world);
	void BeforeReactionSpawn(CellEvent request) { }
	void BeforeDamage(Core.Entities.NoitaEntity target, Core.Entities.NoitaEntity source, bool healing);
}
