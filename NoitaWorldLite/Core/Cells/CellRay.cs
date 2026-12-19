using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// Noita's grid raycast with a cell callback: from A towards B in unit steps (at most 1024), while the squared
/// distance walked is under |B − A|² rounded, a cell (coordinates cut toward zero) looked at once, each time a step
/// enters a new one. The callback says whether the walk goes on past it; where it stops, the point is the first
/// step that entered the last cell it passed (A when that was the first). Lasers and boring projectiles walk this
/// way.
/// </summary>
public static class CellRay
{
	public const int MaxSteps = 1024;

	public delegate bool RayStep<TState>(ref TState state, int x, int y);

	/// <summary>Walks from (x0, y0) to (x1, y1); false with (x1, y1) when nothing stopped it.</summary>
	public static bool Walk(float x0, float y0, float x1, float y1, Func<int, int, bool> passes, out float hitX, out float hitY) =>
		Walk(x0, y0, x1, y1, passes, static (callback, x, y, _) => callback(x, y), out hitX, out hitY, out _, out _);

	public static bool Walk<TState>(float x0, float y0, float x1, float y1, ref TState state, RayStep<TState> passes, out float hitX, out float hitY)
	{
		if (!float.IsFinite(x0) || !float.IsFinite(y0) || !float.IsFinite(x1) || !float.IsFinite(y1)) {
			hitX = float.IsFinite(x0) ? x0 : 0f;
			hitY = float.IsFinite(y0) ? y0 : 0f;
			return false;
		}
		hitX = x1;
		hitY = y1;
		double ddx = (double)x1 - x0, ddy = (double)y1 - y0, len2 = ddx * ddx + ddy * ddy;
		float limit = (float)Math.Min(Math.Floor(len2 + .5d), 1024d * 1024d);
		if (limit < 1) {
			hitX = x0;
			hitY = y0;
			return !passes(ref state, (int)x1, (int)y1);
		}
		double len = Math.Sqrt(len2);
		float dx = (float)(ddx / len), dy = (float)(ddy / len);
		float px = x0, py = y0, freeX = x0, freeY = y0;
		int lastX = (int)x0, lastY = (int)y0;
		float walked = 0;
		for (int step = 0; walked < limit; ) {
			if (++step > MaxSteps)
				return false;
			px += dx;
			py += dy;
			float offsetX = px - x0, offsetY = py - y0;
			walked = offsetX * offsetX + offsetY * offsetY;
			int x = (int)px, y = (int)py;
			if (x == lastX && y == lastY)
				continue;
			if (!passes(ref state, x, y)) {
				hitX = freeX;
				hitY = freeY;
				return true;
			}
			freeX = px;
			freeY = py;
			lastX = x;
			lastY = y;
		}
		return false;
	}

	// The passive projectile ray uses this same walk and only changes the endpoint-only predicate.
	internal static bool Walk<T>(float x0, float y0, float x1, float y1, T context, Func<T, int, int, bool, bool> passes,
		out float hitX, out float hitY, out int cellX, out int cellY, float openLimitSquared = float.PositiveInfinity)
	{
		if (!float.IsFinite(x0) || !float.IsFinite(y0) || !float.IsFinite(x1) || !float.IsFinite(y1)) {
			hitX = float.IsFinite(x0) ? x0 : 0f;
			hitY = float.IsFinite(y0) ? y0 : 0f;
			cellX = (int)hitX;
			cellY = (int)hitY;
			return false;
		}
		hitX = x1;
		hitY = y1;
		cellX = (int)x1;
		cellY = (int)y1;
		if (openLimitSquared <= 0) return false;
		double ddx = (double)x1 - x0, ddy = (double)y1 - y0, len2 = ddx * ddx + ddy * ddy;
		float limit = (float)Math.Min(Math.Floor(len2 + .5d), 1024d * 1024d);
		if (limit < 1) {
			hitX = x0;
			hitY = y0;
			return !passes(context, cellX, cellY, true);
		}
		double len = Math.Sqrt(len2);
		float dx = (float)(ddx / len), dy = (float)(ddy / len);
		float px = x0, py = y0, freeX = x0, freeY = y0;
		int lastX = (int)x0, lastY = (int)y0;
		float walked = 0;
		for (int step = 0; walked < limit; ) {
			if (++step > MaxSteps)
				return false;
			px += dx;
			py += dy;
			float offsetX = px - x0, offsetY = py - y0;
			walked = offsetX * offsetX + offsetY * offsetY;
			int x = (int)px, y = (int)py;
			if (x == lastX && y == lastY)
				continue;
			if (!passes(context, x, y, false)) {
				hitX = freeX;
				hitY = freeY;
				cellX = x;
				cellY = y;
				return true;
			}
			// The current cell is open. All later hits now return an open point
			// at or past the other surface already found by the caller.
			if (walked >= openLimitSquared) return false;
			freeX = px;
			freeY = py;
			lastX = x;
			lastY = y;
		}
		return false;
	}
}

/// <summary>
/// The hp cells have lost, as Noita keeps it on the cell (its hp counter, CellData.hp when made): beams and boring
/// projectiles wear a cell down, and the next hit goes on from what was left, until the material there changes. Rock
/// (hp 100000) takes the plasma beam's 12000 a frame nine frames running. Kept for at most <see cref="Capacity"/> cells,
/// the oldest forgotten first.
/// </summary>
public sealed class CellWear
{
	public const int Capacity = 4096;
	private readonly Dictionary<long, (ushort material, int hp)> _left = new();
	private readonly Queue<long> _order = new();

	public int Count => _left.Count;

	private static long Key(int x, int y) => (long)y << 32 | (uint)x;

	/// <summary>The cell's hp now: what wear left of it, or <paramref name="hp"/> (its material's) when not worn.</summary>
	public int HpOf(int x, int y, ushort material, int hp) =>
		_left.TryGetValue(Key(x, y), out var worn) && worn.material == material ? worn.hp : hp;

	/// <summary>Records the cell's hp; none left forgets it (the cell goes).</summary>
	public void Set(int x, int y, ushort material, int hp)
	{
		long key = Key(x, y);
		if (hp < 1) {
			_left.Remove(key);
			return;
		}
		if (!_left.ContainsKey(key)) {
			_order.Enqueue(key);
			while (_order.Count > Capacity)
				_left.Remove(_order.Dequeue());
		}
		_left[key] = (material, hp);
	}

	/// <summary>Takes <paramref name="damage"/> off the cell's hp; whether none is left.</summary>
	public bool Hit(int x, int y, ushort material, int hp, int damage)
	{
		long left = (long)HpOf(x, y, material, hp) - damage;
		Set(x, y, material, (int)Math.Max(0, left));
		return left < 1;
	}

	public void Clear()
	{
		_left.Clear();
		_order.Clear();
	}
}

/// <summary>
/// Noita's ground penetration (ProjectileComponent ground_penetration_coeff): a projectile whose coeff × mass is
/// over 0 walks its frame's path cell by cell, and every cell that would stop it (static ground, a body's cell)
/// takes its energy E = coeff × mass × ½ |v|² (Noita px/s): the cell loses min(hp, E rounded) hp and the velocity
/// keeps 1 − min(hp, E) / E of itself. A destroyed cell goes and the shot flies on; one left standing, a speed of
/// 10 px/s or less, or a cell more durable than ground_penetration_max_durability_to_destroy (when that is set)
/// stops it there.
/// </summary>
public static class GroundPenetration
{
	/// <summary>One stopping cell with <paramref name="hp"/> left: spends the energy on it; whether it was destroyed.</summary>
	public static bool Through(ref float vx, ref float vy, float coeffMass, int durability, int maxDurability, ref int hp)
	{
		float speed2 = vx * vx + vy * vy;
		if (speed2 <= 100f || maxDurability > 0 && durability > maxDurability)
			return false;
		float e = coeffMass * 0.5f * speed2;
		long take = Math.Min(hp, (long)MathF.Round(e));
		float keep = 1f - Math.Min(hp, e) / e;
		hp -= (int)take;
		vx *= keep;
		vy *= keep;
		return hp < 1;
	}
}
