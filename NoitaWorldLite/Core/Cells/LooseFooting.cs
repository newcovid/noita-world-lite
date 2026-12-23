using System;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// Loose matter under and beside a walking body (Noita's characters collide with powders and solids and pass through
/// liquids, gases and fire). The host moves the body against its own tiles; this then says, for the body's box in cells,
/// how far up it stands on loose matter (stepping up to <see cref="Climb"/> cells, Noita's player climb_over_y) and how
/// far it steps back from matter higher than that.
/// </summary>
public static class LooseFooting
{
	/// <summary>Cells a body steps up onto loose matter (Noita's player: climb_over_y 4).</summary>
	public const int Climb = 4;

	/// <summary>Does the cell hold up a body: a powder or a solid (not a liquid, host-bound liquid, gas or fire).</summary>
	public static bool Holds(CellWorld w, int x, int y) => Holds(w, w.Get(x, y));

	public static bool Holds(CellWorld w, ushort material) =>
		material != 0 && w.M.Kind[material] is CellKind.Powder or CellKind.Solid && !(w.Rules?.LiquidKind[material] > 0);

	public static bool Platform(CellWorld w, ushort material, byte flags, byte fall, byte rest, bool bornNow = false)
	{
		if (!Holds(w, material) || w.Rules?.HasTag(material, "[indestructible]") == true) return false;
		if (w.Rules == null || w.M.Kind[material] == CellKind.Solid) return true;
		return w.Rules.ProjectileSandPlatform[material] && w.AttachedOrResting(material, flags, fall, rest, bornNow);
	}

	internal static bool Platform(CellWorld w, CellChunk chunk, int index) =>
		Platform(w, chunk.ReadMaterial(index), chunk.Flags[index], chunk.Fall[index], chunk.Rest[index],
			chunk.Born[index] == (uint)w.Frame);

	/// <summary>
	/// Whether a cell blocks a Terraria tile-colliding projectile: any solid cell (including indestructible solids) or
	/// a settled projectile-blocking powder (matching Noita's sand platform rules; excludes liquids, gases, fire, and
	/// airborne falling grains).
	/// </summary>
	public static bool ProjectileSolid(CellWorld w, int x, int y, Func<int, int, CellWorld> viewAt = null)
	{
		var view = viewAt?.Invoke(x, y) ?? w;
		var chunk = view.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (chunk == null || chunk.Population == 0) return false;
		int index = (y & CellChunk.Mask) * CellChunk.Size + (x & CellChunk.Mask);
		ushort material = chunk.ReadMaterial(index);
		if (!Holds(view, material)) return false;
		if (view.Rules == null || view.M.Kind[material] == CellKind.Solid) return true;
		return view.Rules.ProjectileSandPlatform[material] &&
			view.AttachedOrResting(material, chunk.Flags[index], chunk.Fall[index], chunk.Rest[index], chunk.Born[index] == (uint)view.Frame);
	}

	/// <summary>Fast broadphase check: true if any chunk overlapping the cell box [x0, x1] × [y0, y1] has non-zero matter.</summary>
	public static bool HasPopulatedChunk(CellWorld w, int x0, int x1, int y0, int y1)
	{
		int cx0 = x0 >> CellChunk.Bits, cx1 = x1 >> CellChunk.Bits;
		int cy0 = y0 >> CellChunk.Bits, cy1 = y1 >> CellChunk.Bits;
		for (int cy = cy0; cy <= cy1; cy++)
			for (int cx = cx0; cx <= cx1; cx++)
				if (w.GetChunk(cx, cy) is { Population: > 0 })
					return true;
		return false;
	}

	/// <summary>
	/// Sweeps a projectile axis-aligned box [x, x + width) × [y, y + height) by (vx, vy) (world pixels) against settled
	/// powders and solids in <paramref name="w"/>, matching Terraria's <c>Collision.TileCollision</c> axis-clamping contract.
	/// Substeps in cell-sized increments (4 world px) so fast projectiles cannot tunnel through thin powder crusts.
	/// Returns true when either axis was clamped by matter.
	/// </summary>
	public static bool CollideProjectileBox(CellWorld w, float x, float y, int width, int height, float vx, float vy,
		out float outVx, out float outVy, Func<int, int, CellWorld> viewAt = null)
	{
		outVx = vx;
		outVy = vy;
		if ((vx == 0f && vy == 0f) || width <= 0 || height <= 0 ||
			!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(vx) || !float.IsFinite(vy))
			return false;

		const float c = WorldScale.WorldPixelsPerNoitaPixel;
		const float eps = 1e-4f;
		float minWX = MathF.Min(x, x + vx), maxWX = MathF.Max(x, x + vx) + width;
		float minWY = MathF.Min(y, y + vy), maxWY = MathF.Max(y, y + vy) + height;
		if (viewAt == null && !HasPopulatedChunk(w,
			(int)MathF.Floor(minWX / c), (int)MathF.Floor((maxWX - eps) / c),
			(int)MathF.Floor(minWY / c), (int)MathF.Floor((maxWY - eps) / c)))
			return false;

		static void BoxRange(float min, int size, out int c0, out int c1)
		{
			c0 = (int)MathF.Floor((min + eps) / c);
			c1 = (int)MathF.Floor((min + size - eps) / c);
			if (c1 < c0) c1 = c0;
		}

		int steps = Math.Clamp((int)MathF.Ceiling(MathF.Max(MathF.Abs(vx), MathF.Abs(vy)) / c), 1, 64);
		float stepX = vx / steps, stepY = vy / steps;
		float curX = x, curY = y;
		bool hitX = false, hitY = false;

		for (int s = 0; s < steps; s++) {
			if (!hitX && stepX != 0f) {
				BoxRange(curX, width, out int prevX0, out int prevX1);
				float nextX = curX + stepX;
				BoxRange(nextX, width, out int x0, out int x1);
				BoxRange(curY, height, out int y0, out int y1);
				int hitCol = int.MinValue;
				if (stepX > 0f) {
					for (int cx = prevX1 + 1; cx <= x1 && hitCol == int.MinValue; cx++)
						for (int cy = y0; cy <= y1; cy++)
							if (ProjectileSolid(w, cx, cy, viewAt)) { hitCol = cx; break; }
					if (hitCol != int.MinValue) {
						curX = MathF.Max(curX, hitCol * c - width);
						hitX = true;
					}
					else curX = nextX;
				}
				else {
					for (int cx = prevX0 - 1; cx >= x0 && hitCol == int.MinValue; cx--)
						for (int cy = y0; cy <= y1; cy++)
							if (ProjectileSolid(w, cx, cy, viewAt)) { hitCol = cx; break; }
					if (hitCol != int.MinValue) {
						curX = MathF.Min(curX, (hitCol + 1) * c);
						hitX = true;
					}
					else curX = nextX;
				}
			}
			if (!hitY && stepY != 0f) {
				BoxRange(curY, height, out int prevY0, out int prevY1);
				float nextY = curY + stepY;
				BoxRange(curX, width, out int x0, out int x1);
				BoxRange(nextY, height, out int y0, out int y1);
				int hitRow = int.MinValue;
				if (stepY > 0f) {
					for (int cy = prevY1 + 1; cy <= y1 && hitRow == int.MinValue; cy++)
						for (int cx = x0; cx <= x1; cx++)
							if (ProjectileSolid(w, cx, cy, viewAt)) { hitRow = cy; break; }
					if (hitRow != int.MinValue) {
						curY = MathF.Max(curY, hitRow * c - height);
						hitY = true;
					}
					else curY = nextY;
				}
				else {
					for (int cy = prevY0 - 1; cy >= y0 && hitRow == int.MinValue; cy--)
						for (int cx = x0; cx <= x1; cx++)
							if (ProjectileSolid(w, cx, cy, viewAt)) { hitRow = cy; break; }
					if (hitRow != int.MinValue) {
						curY = MathF.Min(curY, (hitRow + 1) * c);
						hitY = true;
					}
					else curY = nextY;
				}
			}
			if (hitX && hitY) break;
		}

		if (hitX) outVx = curX - x;
		if (hitY) outVy = curY - y;
		return hitX || hitY;
	}

	/// <summary>
	/// Sweeps a projectile axis-aligned box [x, x + width) × [y, y + height) by (vx, vy) (world pixels) against full
	/// 16×16 host tiles selected by <paramref name="isFullTile"/> (used for falling-block projectiles colliding with
	/// pixel-shaped <c>topSlope</c> tiles so vanilla <c>TileCollision</c> slope skipping cannot trap them in an
	/// <c>AI_010</c> bounce loop). Also clamps downward velocity to 0 if already overlapping a matching tile.
	/// </summary>
	public static bool CollideBoxWithFullTiles(float x, float y, int width, int height, float vx, float vy,
		Func<int, int, bool> isFullTile, out float outVx, out float outVy)
	{
		outVx = vx;
		outVy = vy;
		if (isFullTile == null || (vx == 0f && vy == 0f) || width <= 0 || height <= 0 ||
			!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(vx) || !float.IsFinite(vy))
			return false;

		const float tileSize = WorldScale.TileWorldPixels;
		const float stepLimit = WorldScale.WorldPixelsPerNoitaPixel;
		const float eps = 1e-4f;

		static void TileRange(float min, int size, out int t0, out int t1)
		{
			t0 = (int)MathF.Floor((min + eps) / tileSize);
			t1 = (int)MathF.Floor((min + size - eps) / tileSize);
			if (t1 < t0) t1 = t0;
		}

		// If a falling-block projectile already overlaps a pixel-shaped topSlope tile while falling, clamp Y to 0 so
		// HandleMovement immediately triggers OnTileCollide -> Kill instead of letting AI_010 bounce it upward.
		if (vy > 0f) {
			TileRange(x, width, out int ox0, out int ox1);
			TileRange(y, height, out int oy0, out int oy1);
			for (int ty = oy0; ty <= oy1; ty++)
				for (int tx = ox0; tx <= ox1; tx++)
					if (isFullTile(tx, ty)) {
						outVy = 0f;
						return true;
					}
		}

		int steps = Math.Clamp((int)MathF.Ceiling(MathF.Max(MathF.Abs(vx), MathF.Abs(vy)) / stepLimit), 1, 64);
		float stepX = vx / steps, stepY = vy / steps;
		float curX = x, curY = y;
		bool hitX = false, hitY = false;

		for (int s = 0; s < steps; s++) {
			if (!hitX && stepX != 0f) {
				TileRange(curX, width, out int prevX0, out int prevX1);
				float nextX = curX + stepX;
				TileRange(nextX, width, out int x0, out int x1);
				TileRange(curY, height, out int y0, out int y1);
				int hitCol = int.MinValue;
				if (stepX > 0f) {
					for (int tx = prevX1 + 1; tx <= x1 && hitCol == int.MinValue; tx++)
						for (int ty = y0; ty <= y1; ty++)
							if (isFullTile(tx, ty)) { hitCol = tx; break; }
					if (hitCol != int.MinValue) {
						curX = MathF.Max(curX, hitCol * tileSize - width);
						hitX = true;
					}
					else curX = nextX;
				}
				else {
					for (int tx = prevX0 - 1; tx >= x0 && hitCol == int.MinValue; tx--)
						for (int ty = y0; ty <= y1; ty++)
							if (isFullTile(tx, ty)) { hitCol = tx; break; }
					if (hitCol != int.MinValue) {
						curX = MathF.Min(curX, (hitCol + 1) * tileSize);
						hitX = true;
					}
					else curX = nextX;
				}
			}
			if (!hitY && stepY != 0f) {
				TileRange(curY, height, out int prevY0, out int prevY1);
				float nextY = curY + stepY;
				TileRange(curX, width, out int x0, out int x1);
				TileRange(nextY, height, out int y0, out int y1);
				int hitRow = int.MinValue;
				if (stepY > 0f) {
					for (int ty = prevY1 + 1; ty <= y1 && hitRow == int.MinValue; ty++)
						for (int tx = x0; tx <= x1; tx++)
							if (isFullTile(tx, ty)) { hitRow = ty; break; }
					if (hitRow != int.MinValue) {
						curY = MathF.Max(curY, hitRow * tileSize - height);
						hitY = true;
					}
					else curY = nextY;
				}
				else {
					for (int ty = prevY0 - 1; ty >= y0 && hitRow == int.MinValue; ty--)
						for (int tx = x0; tx <= x1; tx++)
							if (isFullTile(tx, ty)) { hitRow = ty; break; }
					if (hitRow != int.MinValue) {
						curY = MathF.Min(curY, (hitRow + 1) * tileSize);
						hitY = true;
					}
					else curY = nextY;
				}
			}
			if (hitX && hitY) break;
		}

		if (hitX) outVx = curX - x;
		if (hitY) outVy = curY - y;
		return hitX || hitY;
	}

	public static bool CharacterContact(CellWorld world, int x, int y, Func<int, int, CellWorld> viewAt = null)
	{
		bool Sample(int px, int py, bool includeHost)
		{
			var view = viewAt?.Invoke(px, py) ?? world;
			if (includeHost && view.IsExternalSolid(px, py)) return true;
			var chunk = view.GetChunk(px >> CellChunk.Bits, py >> CellChunk.Bits);
			int index = (py & CellChunk.Mask) * CellChunk.Size + (px & CellChunk.Mask);
			return chunk != null && chunk.Population != 0 && Platform(view, chunk, index);
		}

		// Native character scan requires a platform and an orthogonal platform neighbour. A Terraria tile can supply that
		// neighbour. Terraria resolves the tile's own collisions.
		return Sample(x, y, false) && (Sample(x, y + 1, true) || Sample(x - 1, y, true) ||
			Sample(x + 1, y, true) || Sample(x, y - 1, true));
	}

	/// <summary>How far a stationary or falling item's feet overlap a loose surface already inside its box.</summary>
	public static float ItemLift(CellWorld world, float left, float bottom, int width, int height)
	{
		const int pixel = WorldScale.WorldPixelsPerNoitaPixel;
		int feet = (int)MathF.Ceiling(bottom / pixel) - 1, top = (int)MathF.Floor((bottom - height) / pixel);
		int first = (int)MathF.Floor(left / pixel), end = (int)MathF.Ceiling((left + width) / pixel);
		int surface = feet + 1;
		for (int x = first; x < end; x++) {
			int y = feet;
			while (y >= top && Holds(world, x, y)) y--;
			surface = Math.Min(surface, y + 1);
		}
		return Math.Clamp(bottom - surface * pixel, 0f, height);
	}

	/// <summary>The first loose surface crossed by the bottom edge of a falling item, in world pixels.</summary>
	public static bool TryLandItem(CellWorld world, float left, float bottom, int width, float dx, float dy, out float surface)
	{
		const int pixel = WorldScale.WorldPixelsPerNoitaPixel;
		surface = 0;
		if (dy <= 0) return false;
		int first = (int)MathF.Ceiling(bottom / pixel), last = (int)MathF.Floor((bottom + dy) / pixel);
		for (int y = first; y <= last; y++) {
			float at = left + dx * ((y * pixel - bottom) / dy);
			int x0 = (int)MathF.Floor(at / pixel), end = (int)MathF.Ceiling((at + width) / pixel);
			for (int x = x0; x < end; x++) {
				if (!Holds(world, x, y)) continue;
				surface = y * pixel;
				return true;
			}
		}
		return false;
	}

	/// <summary>Minimum settled/static top-row cells required in tile (tx, ty) to support a Terraria falling tile above it.</summary>
	public const int MinFallingTileSupportCells = 2;

	/// <summary>Whether any of the cell-sized foreground in a host tile occupies a torch or falling-tile placement.</summary>
	public static bool OccupiesTile(CellWorld world, int tileX, int tileY, Func<int, int, CellWorld> viewAt = null)
	{
		const int side = WorldScale.NoitaPixelsPerTile;
		int x0 = tileX * side, y0 = tileY * side;
		if (viewAt == null) {
			if (world.GetChunk(x0 >> CellChunk.Bits, y0 >> CellChunk.Bits) is not { Population: > 0 } chunk) return false;
			int start = (y0 & CellChunk.Mask) * CellChunk.Size + (x0 & CellChunk.Mask);
			for (int y = 0; y < side; y++)
				for (int x = 0; x < side; x++) {
					ushort m = chunk.Mat[start + y * CellChunk.Size + x];
					if (Holds(world, m)) return true;
				}
			return false;
		}
		for (int y = 0; y < side; y++)
			for (int x = 0; x < side; x++) {
				CellWorld view = viewAt(x0 + x, y0 + y) ?? world;
				if (Holds(view, view.Get(x0 + x, y0 + y))) return true;
			}
		return false;
	}

	/// <summary>
	/// Whether the upper half (<c>ly = 0..1</c>, within 1 Noita pixel / 4 world pixels of the tile top) of tile
	/// (<paramref name="tileX"/>, <paramref name="tileY"/>) holds enough settled powder or solid Noita matter to
	/// support a Terraria falling tile resting on top of it without a visible floating gap. Allowing <c>ly = 1</c>
	/// keeps uneven post-explosion craters from dropping sand when the surface sits just 4 px below a tile boundary,
	/// while still rejecting shallow <c>ly = 2..3</c> rims that would leave an 8–12 px air gap or require evicting matter.
	/// </summary>
	public static bool SupportsFallingTile(CellWorld world, int tileX, int tileY, Func<int, int, CellWorld> viewAt = null)
	{
		const int side = WorldScale.NoitaPixelsPerTile;
		int x0 = tileX * side, y0 = tileY * side;
		if (viewAt == null && world.GetChunk(x0 >> CellChunk.Bits, y0 >> CellChunk.Bits) is not { Population: > 0 })
			return false;
		int support = 0;
		for (int lx = 0; lx < side; lx++) {
			if ((ProjectileSolid(world, x0 + lx, y0, viewAt) || ProjectileSolid(world, x0 + lx, y0 + 1, viewAt)) &&
				++support >= MinFallingTileSupportCells)
				return true;
		}
		return false;
	}

	private static bool BlockedAt(CellWorld w, int x, int y, Func<int, int, CellWorld> viewAt, bool includeLoose)
	{
		var view = viewAt?.Invoke(x, y) ?? w;
		if (!view.InBounds(x, y) || view.IsExternalSolid(x, y)) return true;
		if (view.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits) == null && view.Solids != null) {
			ulong? mask = view.Solids.SolidCells(x >> WorldScale.TileBits, y >> WorldScale.TileBits);
			if (mask is { } bits && PixelMasks.Has(bits, x & WorldScale.TileMask, y & WorldScale.TileMask))
				return true;
		}
		return includeLoose && CharacterContact(w, x, y, viewAt);
	}

	/// <summary>
	/// Cells the box [x0, x1] × [top, bottom] must rise to stand on the loose matter in its lowest <see cref="Climb"/>
	/// rows (0 when it stands on top of matter right under it or has no headroom to rise, -1 when there is none under or
	/// in its feet). Never rises into external solid tiles (including sloped ceilings) or overhead loose matter.
	/// </summary>
	public static int Lift(CellWorld w, int x0, int x1, int top, int bottom, Func<int, int, CellWorld> viewAt = null)
	{
		int lift = -1, from = Math.Max(top, bottom - Climb + 1);
		for (int x = x0; x <= x1; x++) {
			for (int y = from; y <= bottom; y++)
				if (CharacterContact(w, x, y, viewAt)) {
					lift = Math.Max(lift, bottom - y + 1);
					break;
				}
			if (lift < 0 && CharacterContact(w, x, bottom + 1, viewAt))
				lift = 0;
		}
		if (lift > 0) {
			int allowed = 0;
			for (int step = 1; step <= lift; step++) {
				int row = top - step;
				bool blocked = false;
				for (int x = x0; x <= x1; x++)
					if (BlockedAt(w, x, row, viewAt, includeLoose: true)) {
						blocked = true;
						break;
					}
				if (blocked) break;
				allowed = step;
			}
			lift = allowed;
		}
		return lift;
	}

	/// <summary>
	/// Loose matter above the box's feet (higher than it can climb) and below its middle is a wall to it: the cells the
	/// box moves sideways to clear it, negative to the left. Matter higher up (sand pouring onto its head) is not. Moving one way (<paramref name="dir"/>) it backs off the way it came; standing, away
	/// from the side the matter is on. 0 when there is none, when clearing it takes more than half the box (it is in the
	/// matter, buried, not against it), or when an external solid wall blocks the push.
	/// </summary>
	public static int Push(CellWorld w, int x0, int x1, int top, int bottom, int dir, Func<int, int, CellWorld> viewAt = null)
	{
		int body = bottom - Climb, from = (top + bottom + 1) / 2, minWall = int.MaxValue, maxWall = int.MinValue;
		for (int x = x0; x <= x1; x++)
			for (int y = from; y <= body; y++)
				if (CharacterContact(w, x, y, viewAt)) {
					minWall = Math.Min(minWall, x);
					maxWall = Math.Max(maxWall, x);
					break;
				}
		if (minWall == int.MaxValue)
			return 0;
		if (dir == 0) {
			if (minWall * 2 > x0 + x1)
				dir = 1;
			else if (maxWall * 2 < x0 + x1)
				dir = -1;
			else
				return 0;
		}
		int shift = dir > 0 ? -(x1 - minWall + 1) : maxWall - x0 + 1;
		if (Math.Abs(shift) * 2 > x1 - x0 + 1)
			return 0;
		int stepDir = Math.Sign(shift), maxSteps = Math.Abs(shift), allowed = 0;
		for (int step = 1; step <= maxSteps; step++) {
			int col = stepDir < 0 ? x0 - step : x1 + step;
			bool blocked = false;
			for (int y = top; y <= bottom; y++)
				if (BlockedAt(w, col, y, viewAt, includeLoose: false)) {
					blocked = true;
					break;
				}
			if (blocked) break;
			allowed = step;
		}
		return stepDir * allowed;
	}
}
