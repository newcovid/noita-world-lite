using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>cell eater pass's material-only debris: no cell survives to land or drop.</summary>
internal static class CellEaterParticles
{
	internal static void Emit(int x, int y, ushort material)
	{
		SpellWorld world = Multiplayer.TerrainPrediction.Simulating ? OwnerCastRuntime.World : TWorld.Instance;
		if (world == null || !world.IsPrivateCast && !Authority.IsOwner || MatterSystem.Rules is not { } rules || material == 0)
			return;
		// The native pass samples the material at the removed world cell, independently of the body's source image.
		var colour = new Color { PackedValue = MatterRenderer.CellColor(material, x, y) };
		bool authoredGlow = rules.Glow[material] > 0;
		// inclusive +/-30 px/s, 5..10 s, force-create, front, colliding.
		float Sample() => SpellTerrain.Roll(32768) / 32767f;
		var velocity = new Vector2(Sample() * 60f - 30f, Sample() * 60f - 30f);
		world.Particles.Emit(new Vector2(x + .5f, y + .5f) * NoitaScale.Px,
			velocity * (NoitaScale.Px / NoitaScale.TicksPerSecondF), colour, NoitaScale.SecondsToTicks(5f + Sample() * 5f),
			NoitaScale.GravityToTick(100f), glow: authoredGlow, fade: false, noitaAlpha: true,
			drawOnGrid: SpellTerrain.Roll(101) >= 75,
			appearance: GridParticleGlow.Classify(authoredGlow, renderBack: false, ultrabright: false),
			cellType: ParticleContactGrid.MaterialType(material));
	}
}
