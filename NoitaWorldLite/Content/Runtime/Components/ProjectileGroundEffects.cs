using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Physics;
using Terraria;

namespace NoitaWorld.Content.Runtime;

public sealed partial class ProjectileBehaviour
{
	private static void EmitGroundCollisionDebris(SpellWorld world, Vector2 contact)
	{
		if (MatterSystem.World is not { Rules: { } materials } cells) return;
		// The native pass visits the half-open contact rectangle in rows. Source cells stay in place.
		int left = (int)(contact.X - 2f), top = (int)(contact.Y - 2f);
		int right = (int)(contact.X + 2f), bottom = (int)(contact.Y + 2f);
		if (!Main.dedServ) {
			var view = ParticleContactGrid.LocalBounds;
			if (left > view.Right || top > view.Bottom || right < view.Left || bottom < view.Top) return;
		}

		float gravity = NoitaScale.GravityToTick(100f);
		for (int y = top; y < bottom; y++) {
			for (int x = left; x < right; x++) {
				ushort material = cells.MaterialAt(x, y);
				if (material == 0 || !materials.Sand[material]) continue;
				float vy = world.RollEngineUnit() * 50f - 50f;
				float vx = world.RollEngineUnit() * 60f - 30f;
				Vector2 origin = NoitaScale.ToWorld(x, y - 3);
				bool glow = materials.Glow[material] > 0;
				var appearance = GridParticleGlow.Classify(glow, renderBack: true, ultrabright: false);
				if (!world.Particles.CanEmitMaterial(origin, appearance, bounded: true)) continue;
				uint colour = MaterialBodyConversions.ColourAt(x, y, material);
				var (life, snapped) = BodyImpactSplash.RollAppearance(ref cells.MaterialParticleRandom);
				world.Particles.EmitAdmittedMaterial(origin + new Vector2(NoitaScale.Px * .5f), NoitaScale.VelToWorld(new(vx, vy)),
					new Color { PackedValue = colour }, NoitaScale.SecondsToTicks(life), gravity, glow, fade: false, collide: true,
					drawLong: false, drawOnGrid: snapped, appearance, ParticleContactGrid.MaterialType(material));
			}
		}
	}
}
