namespace NoitaWorld.Core.Cells;

/// <summary>What a laser cuts: cells looked up and destroyed by the host (the matter's cells, the ground's pixels, host liquid).</summary>
public interface ILaserTarget
{
	/// <summary>Does the cell at (x, y) stop the beam? Air, gas and fire let it through; anything else stops it.</summary>
	bool Stops(int x, int y);

	/// <summary>
	/// Hits the stopping cell at (x, y): when its durability is at most <paramref name="maxDurability"/>, the damage comes
	/// off its hp (<see cref="CellWear"/>), and with none left it is destroyed (it melts into its
	/// warmth_melts_to_material, or goes). Whether it was.
	/// </summary>
	bool Damage(int x, int y, int maxDurability, int damage);
}

/// <summary>
/// Noita's LaserEmitterComponent on the cell grid, once per frame it emits. The beam walks from the emitter as far
/// as max_length (<see cref="CellRay"/>) and stops at the first cell that isn't air, gas or fire; that cell takes
/// damage_to_cells off its hp. When that destroys it and beam_radius is over 0.5, a strip three cells along the
/// beam (the last free point, one before, one beyond) and beam_radius + 0.5 to each side goes too, every cell in it
/// no more durable than max_cell_durability_to_destroy, whatever its hp. So the beam bores a hole 2 × beam_radius +
/// 2 cells wide (plasma beam 5, its cross 9, the cutter 7), a cell deeper each time the cell ahead gives way: every
/// frame in sand or soil, every ninth in rock for the plasma beam (12000), every frame for the cutter (100000).
/// </summary>
public static class LaserCut
{
	/// <summary>
	/// One frame of the beam from (x0, y0) along the unit (dx, dy) over <paramref name="length"/> cells. Returns whether a
	/// cell stopped it, with the last free point it reached (or the end); <paramref name="cut"/> false only stops it.
	/// </summary>
	public static bool Fire(ILaserTarget target, float x0, float y0, float dx, float dy, float length, float beamRadius,
		int maxDurability, int damage, bool cut, out float hitX, out float hitY, System.Action<int, int> visit = null)
	{
		int sx = 0, sy = 0;
		bool hit = CellRay.Walk(x0, y0, x0 + dx * length, y0 + dy * length, (x, y) => {
			visit?.Invoke(x, y);
			if (!target.Stops(x, y))
				return true;
			(sx, sy) = (x, y);
			return false;
		}, out hitX, out hitY);
		if (hit && cut && target.Damage(sx, sy, maxDurability, damage) && beamRadius > 0.5f)
			Widen(target, hitX, hitY, dx, dy, beamRadius, maxDurability);
		return hit;
	}

	/// <summary>The strip round the hit: rows −1, 0, 1 along the beam, offsets −r − 0.5 … r + 0.5 across (y read 0.5 up, as Noita).</summary>
	private static void Widen(ILaserTarget target, float hx, float hy, float dx, float dy, float r, int maxDurability)
	{
		float nx = -dy, ny = dx;
		for (int t = -1; t <= 1; t++) {
			float cx = hx + dx * t, cy = hy + dy * t;
			for (float s = -r - 0.5f; s <= r + 0.5f; s += 1f) {
				int x = (int)(cx + nx * s), y = (int)(cy + ny * s - 0.5f);
				if (target.Stops(x, y))
					target.Damage(x, y, maxDurability, int.MaxValue);
			}
		}
	}
}
