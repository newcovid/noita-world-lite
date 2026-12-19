using System.Collections.Generic;
using System.Runtime.CompilerServices;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Content.Cells;

/// <summary>Owner-side consumption of body burn requests.</summary>
internal static class BodyBurnBlasts
{
	// A material's config retains the last loop index until this world unloads, like native material data.
	private static readonly ConditionalWeakTable<CellWorld, Dictionary<ushort, int>> Delays = new();
	internal static void Execute(CellWorld cells, int x, int y, ushort material, BodyBurnExplosion blast)
	{
		if (!SpellTerrain.CanWrite || cells == null || MatterSystem.ReactionWorld is not { } world ||
			material >= cells.Rules.Defs.Count || cells.Rules.Defs[material].Explosion is not { } config) return;
		var component = new NoitaComponent("ExplosionComponent");
		// ConfigExplosion's native constructor sets never_cache=1. Loose-cell burn explicitly clears it.
		component.SetObjectField("config_explosion", "never_cache", true);
		// Native ranges use dotted attributes (delay.min/max); nested tags do not supply config fields.
		foreach (var field in config.Attributes())
			component.SetObjectField("config_explosion", field.Name.LocalName, field.Value);
		component.SetObjectField("config_explosion", "explosion_radius", blast.Radius);
		component.SetObjectField("config_explosion", "sparks_count_min", blast.SparksMin);
		component.SetObjectField("config_explosion", "sparks_count_max", blast.SparksMax);
		var delays = Delays.GetValue(cells, _ => new());
		if (delays.TryGetValue(material, out int initial)) SetDelay(initial);
		var centres = blast.Centres(x, y, count => world.Random.Next(0, count - 1));
		for (int i = 0; i < centres.Length; i++) {
			Explosion.Do(world, centres[i].X, centres[i].Y, component, "config_explosion", null, 1f);
			// Enqueue first; only subsequent requests see this index (first group: 0,0,1,...).
			SetDelay(i);
		}
		delays[material] = centres.Length - 1;
		void SetDelay(int delay) {
			component.SetObjectField("config_explosion", "delay.min", delay);
			component.SetObjectField("config_explosion", "delay.max", delay);
		}
	}
}
