using System;
using System.Collections.Generic;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

/// <summary>What a crack walker cracks: cells looked up and changed by the host (bodies' pixels, the matter's cells).</summary>
public interface ICrackTarget
{
	/// <summary>Cracks the cell at (x, y) if its material is crackable (one hp off, paler); whether it was.</summary>
	bool Crack(int x, int y);

	/// <summary>
	/// The walker died off the edge of what it cracked, the last cell it cracked being (x, y): if that is a body's,
	/// every cracked cell of the body comes off as a particle.
	/// </summary>
	void Break(int x, int y);
}

/// <summary>
/// Noita's crack walker: an ElectricityComponent with hack_is_material_crack (crack.xml, crack_ice.xml), which
/// cracks ice and glass along a jagged line instead of carrying electricity (the crack row). Each frame it passes
/// the speed gate, picks a direction about its average heading and takes 4–10 steps of one energy each, cracking
/// the cell it leaves; it dies when the last step of a frame was off crackable material, or with its energy spent.
/// </summary>
public sealed class CrackWalker
{
	/// <summary>Position in cells (Noita px), as the entity's.</summary>
	public float X, Y;
	/// <summary>Average heading the frame's direction is turned from; never changed by the walk.</summary>
	public float DirX, DirY;
	public int Energy, Speed, SplittingsLeft, SplittingEnergy;
	/// <summary>Cell of the last step; none before the first.</summary>
	public int PrevX, PrevY;
	public bool HasPrev;
	/// <summary>The registration state and the fallback stream for standalone walks.</summary>
	public uint Rng;
	public bool Dead;
	/// <summary>Whatever the host attaches (the entity that carries it).</summary>
	public object Tag;

	private int Next(Func<int> engineDraw = null) => engineDraw != null ? engineDraw() : NoitaRandom.EngineRoll15(ref Rng);

	private float Rand01(Func<int> engineDraw = null) => Next(engineDraw) / NoitaRandom.LcgScale;

	private int RandInt(int min, int max) => max <= min ? min : min + Next() % (max - min + 1);

	/// <summary>A walker as the component's spawn hook starts it: a random heading, its splittings and the energy it splits at.</summary>
	public static CrackWalker Start(float x, float y, int energy, int speed, int splittingsMin, int splittingsMax, int splittingEnergyMin,
		int splittingEnergyMax, uint seed, object tag = null)
	{
		var w = new CrackWalker { X = x, Y = y, Energy = energy, Speed = speed, Rng = seed, Tag = tag };
		float a = w.Rand01() * 6.2831855f;
		(w.DirX, w.DirY) = (MathF.Cos(a), MathF.Sin(a));
		w.SplittingsLeft = w.RandInt(splittingsMin, splittingsMax);
		w.SplittingEnergy = w.RandInt(splittingEnergyMin, splittingEnergyMax);
		return w;
	}

	private static (float x, float y) Rotate(float x, float y, float angle)
	{
		float c = MathF.Cos(angle), s = MathF.Sin(angle);
		return (x * c - y * s, x * s + y * c);
	}

	private static (float x, float y) Normalize(float x, float y)
	{
		float l = MathF.Sqrt(x * x + y * y);
		return l > 0 ? (x / l, y / l) : (1, 0);
	}

	/// <summary>One frame; walkers it split into go to <paramref name="born"/> (it dies then, after its remaining steps).</summary>
	public void Step(ICrackTarget target, List<CrackWalker> born) => Step(target, born.Add, null);

	/// <summary>The shared stream remains live through cell edits and child registration.</summary>
	internal void Step(ICrackTarget target, Action<CrackWalker> registerChild, Func<int> engineDraw)
	{
		if (Dead)
			return;
		// the speed gate: (speed + 1) / 101 of the frames, every frame until the first step
		if (HasPrev && Next(engineDraw) % 101 > Speed)
			return;
		var (ax, ay) = Normalize(DirX, DirY);
		float angle;
		if (Next(engineDraw) % 129 < 32) {
			angle = 0.7f + 1.05f * Rand01(engineDraw);
			if (Next(engineDraw) % 129 < 64)
				angle = -angle;
		}
		else
			angle = 0.5f * Rand01(engineDraw) - 0.25f;
		var (dx, dy) = Rotate(ax, ay, angle);
		int steps = Next(engineDraw) % 7 + 4;
		bool last = false, split = false;
		int crackedX = 0, crackedY = 0;
		bool cracked = false;
		for (int i = 0; i < steps; i++) {
			Energy--;
			int x0 = (int)X, y0 = (int)Y;
			if (Next(engineDraw) % 101 < 15) {
				// a kink: one cell along an axis (or none)
				bool alongX = Next(engineDraw) % 101 < 50;
				int k = Next(engineDraw) % 3 - 1;
				X += alongX ? k : 0;
				Y += alongX ? 0 : k;
			}
			else {
				X += dx;
				Y += dy;
			}
			last = target.Crack(x0, y0);
			if (last)
				(cracked, crackedX, crackedY) = (true, x0, y0);
			// a diagonal step cracks the corner too, so the line stays 4-connected
			if (HasPrev && x0 != PrevX && y0 != PrevY && target.Crack(x0, PrevY))
				(cracked, crackedX, crackedY) = (true, x0, PrevY);
			if (SplittingsLeft > 0 && Energy == SplittingEnergy && !split) {
				split = true;
				for (int c = 0; c < 2; c++) {
					var child = (CrackWalker)MemberwiseClone();
					child.SplittingsLeft = SplittingsLeft - 1;
					child.Energy = Energy / 2;
					child.SplittingEnergy = SplittingEnergy / 2;
					child.PrevX = x0;
					child.PrevY = y0;
					child.HasPrev = true;
					// The native pass loads each child before choosing its turn away from the parent.
					registerChild(child);
					var (nx, ny) = Normalize(DirX, DirY);
					var (rx, ry) = Rotate(nx, ny, 1.2f * Rand01(engineDraw) + (c == 0 ? -1.5f : 0.3f));
					(child.DirX, child.DirY) = (rx * 30, ry * 30);
					child.Rng = Rng ^ (uint)(c + 1) * 0x9E3779B9;
				}
			}
			(PrevX, PrevY, HasPrev) = (x0, y0, true);
		}
		if (!last) {
			if (cracked)
				target.Break(crackedX, crackedY);
			Dead = true;
		}
		else if (Energy <= 0 || split)
			Dead = true;
	}
}
