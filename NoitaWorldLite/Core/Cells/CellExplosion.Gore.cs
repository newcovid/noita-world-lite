using System;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

public sealed partial class CellWorld
{
	internal enum BlastGore { Ordinary, Hole, Stain }

	// The native pass uses solid_on_collision_material's name regardless of collision splash power.
	internal static (BlastGore effect, ushort target) GoreEffect(Blast blast, ushort material, ushort configured)
	{
		// The native pass compares the source definition with the last resolved target definition.
		if (blast.CachedGoreMaterial != material) blast.CachedGoreMaterial = 0;
		ushort target = blast.CachedGoreMaterial != 0 ? material : configured;
		if (target == 0 || blast.Rand() % 101 >= blast.GoreProbability) return (BlastGore.Ordinary, 0);
		blast.CachedGoreMaterial = target;
		return (blast.Rand() % 101 < blast.GoreHoleProbability ? BlastGore.Hole : BlastGore.Stain, target);
	}

	// The native pass samples each particle from the same unjittered blast impulse, in px/s.
	internal static (float x, float y, float vx, float vy) GoreParticle(Blast blast, int x, int y, (float x, float y) force)
	{
		float speed = blast.Rand01() * .75f + .5f;
		float angle = blast.Rand01() * 1.2f - .6f, cos = MathF.Cos(angle), sin = MathF.Sin(angle);
		float fx = force.x * .85f, fy = force.y * .85f;
		float vy = (fy * cos + fx * sin) * .5f * speed, vx = (fx * cos - fy * sin) * .5f * speed;
		float oy = blast.Rand01() * 3f - 1.5f, ox = blast.Rand01() * 3f - 1.5f;
		return (x + ox, y + oy, vx, vy);
	}

	internal double MaterialParticleRandom = 1;

	internal void EmitBlastGore(Blast blast, int x, int y, ushort target, (float x, float y) force)
	{
		for (int i = 0; i < blast.GoreParticleCount; i++) {
			var p = GoreParticle(blast, x, y, force);
			int cx = (int)p.x, cy = (int)p.y;
			if (Rules != null && !Rules.TextureAllowsCreation(target, cx, cy)) continue;
			int ty = NoitaRandom.Range(ref MaterialParticleRandom, 0, 32);
			int tx = NoitaRandom.Range(ref MaterialParticleRandom, 0, 32);
			uint colour = MadeColourOf(target, (uint)tx | (uint)ty << 16);
			if (!Particles.InLocalView(cx, cy) || !Particles.HasCapacity(target)) continue;
			NoitaRandom.Step(ref MaterialParticleRandom); // The native pass particle slot
			NoitaRandom.Step(ref MaterialParticleRandom); // The native pass bounce draw, subsequently forced
			bool draw = NoitaRandom.Range(ref MaterialParticleRandom, 0, 100) >= 75;
			Particles.Add(p.x + .5f, p.y + .5f, p.vx / 60f, p.vy / 60f, target,
				bounces: true, drawOnGrid: draw, useMaterialAlpha: true, bounded: true, birthColour: colour);
		}
	}
}
