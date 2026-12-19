using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Cells;

/// <summary>How a host tile participates in pickaxe Smart Cursor selection.</summary>
public enum LooseCursorTargetKind : byte
{
	None = 0,
	NonBlockingMatter = 1,
	PassageBlocking = 2,
}

/// <summary>
/// Per-tile evaluation for <see cref="LooseSmartCursor"/>.
/// <paramref name="IsValid"/>: tile exists inside world bounds.
/// <paramref name="IsSolidBarrier"/>: unactuated solid non-platform host foreground block (stops tunnel rays).
/// <paramref name="InReach"/>: tile is reachable by the player's current tool.
/// <paramref name="Kind"/>: whether the tile is diggable and whether its diggable content blocks character passage.
/// <paramref name="DiggableCells"/>: number of diggable cells in the 4x4 tile (1..16, or 16 for a solid host block).
/// </summary>
public readonly record struct LooseCursorTile(
	bool IsValid,
	bool IsSolidBarrier,
	bool InReach,
	LooseCursorTargetKind Kind,
	byte DiggableCells = 0)
{
	public bool IsMatterTarget => !IsSolidBarrier && Kind != LooseCursorTargetKind.None;
	public bool IsBlockingMatter => !IsSolidBarrier && Kind == LooseCursorTargetKind.PassageBlocking;
}

/// <summary>Geometry and range parameters for <see cref="LooseSmartCursor.SelectTarget"/>, in host world pixels and tile indices.</summary>
public readonly record struct LooseSmartCursorQuery(
	float PlayerX,
	float PlayerY,
	int PlayerWidth,
	int PlayerHeight,
	float GravDir,
	float MouseX,
	float MouseY,
	float PickOriginX,
	float PickOriginY,
	int ReachableStartX,
	int ReachableStartY,
	int ReachableEndX,
	int ReachableEndY,
	int MaxTilesX,
	int MaxTilesY);

/// <summary>
/// Pure Terraria-free Smart Cursor target selection for pickaxes and drills over both host solid blocks and Noita
/// loose matter / rigid-body pixels. Preserves vanilla's directional corridor feel while fixing endpoint/corridor-width
/// omissions, 3:1 axis-snap / unbreakable-barrier / near-center / world-border blind spots, and 1-pixel dust hijacking.
/// </summary>
public static class LooseSmartCursor
{
	/// <summary>
	/// Inspects the 4x4 Noita cells of host tile (<paramref name="tileX"/>, <paramref name="tileY"/>), returning how many
	/// cells are diggable and how many of those diggable cells block character passage (<see cref="LooseFooting.CharacterContact"/>).
	/// </summary>
	public static (int DiggableCells, int BlockingCells) InspectMatterTile(
		CellWorld world,
		int tileX,
		int tileY,
		Func<ushort, bool, int> outcome,
		Func<int, int, CellWorld> viewAt = null)
	{
		if (world == null && viewAt == null)
			return (0, 0);
		int x0 = tileX * WorldScale.NoitaPixelsPerTile;
		int y0 = tileY * WorldScale.NoitaPixelsPerTile;
		int diggable = 0, blocking = 0;
		for (int dy = 0; dy < WorldScale.NoitaPixelsPerTile; dy++) {
			int py = y0 + dy;
			for (int dx = 0; dx < WorldScale.NoitaPixelsPerTile; dx++) {
				int px = x0 + dx;
				CellWorld view = viewAt?.Invoke(px, py) ?? world;
				if (view == null)
					continue;
				ushort m = view.Get(px, py);
				if (m == 0 || outcome(m, view.IsBurning(px, py)) == LooseDig.Stays)
					continue;
				diggable++;
				if (LooseFooting.CharacterContact(world ?? view, px, py, viewAt))
					blocking++;
			}
		}
		return (diggable, blocking);
	}

	/// <summary>
	/// Selects the next Smart Cursor mining target tile, or returns <c>false</c> when no reachable diggable target exists.
	/// </summary>
	public static bool SelectTarget(
		in LooseSmartCursorQuery query,
		Func<int, int, LooseCursorTile> classifyTile,
		Func<int, int, bool> isIgnored,
		out (int X, int Y) selected)
	{
		selected = (-1, -1);
		LooseSmartCursorQuery q = query;
		if (q.MaxTilesX <= 2 || q.MaxTilesY <= 2 || classifyTile == null)
			return false;

		float centerX = q.PlayerX + q.PlayerWidth * 0.5f;
		float centerY = q.PlayerY + q.PlayerHeight * 0.5f;
		float rawDx = q.MouseX - centerX;
		float rawDy = q.MouseY - centerY;
		int feetTileY = (int)MathF.Floor((q.PlayerY + q.PlayerHeight - 1f) / WorldScale.TileWorldPixels);

		var cache = new Dictionary<long, LooseCursorTile>(64);
		LooseCursorTile Evaluate(int x, int y)
		{
			if (x < 1 || x >= q.MaxTilesX || y < 1 || y >= q.MaxTilesY)
				return default;
			long key = ((long)x << 32) | (uint)y;
			if (!cache.TryGetValue(key, out LooseCursorTile tile)) {
				tile = classifyTile(x, y);
				if (!tile.IsSolidBarrier && tile.Kind != LooseCursorTargetKind.None && y == feetTileY && rawDy < -4f &&
					rawDx * rawDx + rawDy * rawDy > 16f * 16f) {
					float tx = x * WorldScale.TileWorldPixels + WorldScale.TileWorldPixels * 0.5f;
					float ty = y * WorldScale.TileWorldPixels + WorldScale.TileWorldPixels * 0.5f;
					if ((tx - centerX) * rawDx + (ty - centerY) * rawDy < 0f)
						tile = tile with { Kind = LooseCursorTargetKind.None, DiggableCells = 0 };
				}
				cache[key] = tile;
			}
			return tile;
		}
		bool Ignored(int x, int y) => isIgnored != null && isIgnored(x, y);
		bool WithinReachBounds(int x, int y) =>
			x >= q.ReachableStartX && x <= q.ReachableEndX &&
			y >= q.ReachableStartY && y <= q.ReachableEndY;

		// Stage 1: Vanilla 3:1 axis-snapped player-body corridor (covering both host solid blocks and passage-blocking matter).
		float snappedMouseX = query.MouseX;
		float snappedMouseY = query.MouseY;
		int snapSignX = Math.Sign(rawDx);
		int snapSignY = Math.Sign(rawDy);
		bool axisSnapped = false;
		if (MathF.Abs(rawDx) > MathF.Abs(rawDy) * 3f) {
			if (snapSignY != 0) axisSnapped = true;
			snapSignY = 0;
			snappedMouseY = centerY;
		}
		if (MathF.Abs(rawDy) > MathF.Abs(rawDx) * 3f) {
			if (snapSignX != 0) axisSnapped = true;
			snapSignX = 0;
			snappedMouseX = centerX;
		}

		var snappedBlocking = new List<(int X, int Y)>(8);
		var corridorNonBlocking = new List<(int X, int Y, byte Cells)>(8);
		int gravSign = query.GravDir < 0f ? -1 : 1;

		var starts = new List<(int X, int Y)>(6);
		var ends = new List<(int X, int Y)>(6);
		BuildCorridorRays(q, snappedMouseX, snappedMouseY, snapSignX, snapSignY, Evaluate, starts, ends);
		for (int r = 0; r < starts.Count && r < ends.Count; r++) {
			TraceTupleRay(
				starts[r].X, starts[r].Y, ends[r].X, ends[r].Y,
				snapSignX * gravSign, -snapSignY * gravSign,
				q.MaxTilesX, q.MaxTilesY,
				Evaluate, Ignored, withinBounds: WithinReachBounds,
				matterOnly: false,
				snappedBlocking, corridorNonBlocking);
		}

		// Stage 2: Unsnapped mouse-direction corridor for Noita matter / rigid bodies so 3:1 snapping never hides
		// passage-blocking matter along the player's actual mouse aim (nor when mouse == center while buried).
		int rawSignX = Math.Sign(rawDx);
		int rawSignY = Math.Sign(rawDy);
		var unsnappedMatterBlocking = new List<(int X, int Y)>(8);
		if (axisSnapped) {
			starts.Clear();
			ends.Clear();
			BuildCorridorRays(q, q.MouseX, q.MouseY, rawSignX, rawSignY, Evaluate, starts, ends);
			for (int r = 0; r < starts.Count && r < ends.Count; r++) {
				TraceTupleRay(
					starts[r].X, starts[r].Y, ends[r].X, ends[r].Y,
					rawSignX * gravSign, -rawSignY * gravSign,
					q.MaxTilesX, q.MaxTilesY,
					Evaluate, Ignored, withinBounds: WithinReachBounds,
					matterOnly: true,
					unsnappedMatterBlocking, corridorNonBlocking);
			}
		}
		else if (rawSignX == 0 && rawSignY == 0) {
			// Mouse directly on player center: scan the player's own body tiles so a buried player can dig free.
			ScanPlayerBodyFootprint(q, Evaluate, Ignored, WithinReachBounds, unsnappedMatterBlocking, corridorNonBlocking);
		}

		if (snappedBlocking.Count > 0 || unsnappedMatterBlocking.Count > 0) {
			// Merge Stage 1 blocking hits and Stage 2 unsnapped blocking matter hits, picking the closest to PickOrigin
			// (with slight epsilon favoring Stage 1 on exact ties so pure corridor symmetry matches vanilla).
			float bestDist = float.PositiveInfinity;
			(int X, int Y) best = (-1, -1);
			for (int i = 0; i < snappedBlocking.Count; i++) {
				var c = snappedBlocking[i];
				float d = TileDistance(c.X, c.Y, query.PickOriginX, query.PickOriginY);
				if (d < bestDist) {
					bestDist = d;
					best = c;
				}
			}
			for (int i = 0; i < unsnappedMatterBlocking.Count; i++) {
				var c = unsnappedMatterBlocking[i];
				float d = TileDistance(c.X, c.Y, query.PickOriginX, query.PickOriginY) + 0.01f;
				if (d < bestDist) {
					bestDist = d;
					best = c;
				}
			}
			if (best.X != -1) {
				selected = best;
				return true;
			}
		}

		// Stage 3: Fallback for Noita matter / rigid bodies when corridor rays missed or stopped on an unbreakable
		// foreground barrier (e.g. chest, altar, locked door), or near center / reachable mouse neighborhood.
		// Collect direct unsnapped player->mouse corridor targets (past unbreakable barriers), reachable 5x5 mouse
		// neighborhood targets (inner 3x3 prioritized), and player-body overlap targets, always prioritizing
		// passage-blocking targets in the mouse direction first!
		int centerTileX = Math.Clamp((int)MathF.Floor(centerX / WorldScale.TileWorldPixels), 1, q.MaxTilesX - 1);
		int centerTileY = Math.Clamp((int)MathF.Floor(centerY / WorldScale.TileWorldPixels), 1, q.MaxTilesY - 1);
		int mouseTileX = (int)MathF.Floor(q.MouseX / WorldScale.TileWorldPixels);
		int mouseTileY = (int)MathF.Floor(q.MouseY / WorldScale.TileWorldPixels);
		int clampedMouseX = Math.Clamp(mouseTileX, q.ReachableStartX, q.ReachableEndX);
		int clampedMouseY = Math.Clamp(mouseTileY, q.ReachableStartY, q.ReachableEndY);

		var fallbackBlocking = new List<(int X, int Y, int Bucket)>(32);
		var directBlocking = new List<(int X, int Y)>(16);
		ScanDirectCorridorPastBarriers(
			centerTileX, centerTileY, clampedMouseX, clampedMouseY,
			Evaluate, Ignored, WithinReachBounds,
			directBlocking, corridorNonBlocking);
		for (int i = 0; i < directBlocking.Count; i++)
			AddUniqueBucket(fallbackBlocking, directBlocking[i].X, directBlocking[i].Y, bucket: 0);

		var neighborhoodNonBlocking = new List<(int X, int Y, int Ring, byte Cells)>(25);
		int minNx = Math.Max(q.ReachableStartX, clampedMouseX - 2);
		int maxNx = Math.Min(q.ReachableEndX, clampedMouseX + 2);
		int minNy = Math.Max(q.ReachableStartY, clampedMouseY - 2);
		int maxNy = Math.Min(q.ReachableEndY, clampedMouseY + 2);
		for (int ty = minNy; ty <= maxNy; ty++) {
			for (int tx = minNx; tx <= maxNx; tx++) {
				if (Ignored(tx, ty))
					continue;
				LooseCursorTile tile = Evaluate(tx, ty);
				if (!tile.IsValid || !tile.InReach || !tile.IsMatterTarget)
					continue;
				int ring = Math.Max(Math.Abs(tx - clampedMouseX), Math.Abs(ty - clampedMouseY));
				if (tile.Kind == LooseCursorTargetKind.PassageBlocking)
					AddUniqueBucket(fallbackBlocking, tx, ty, bucket: ring <= 1 ? 1 : 2);
				else
					neighborhoodNonBlocking.Add((tx, ty, ring, tile.DiggableCells));
			}
		}

		// Include player body overlap only when aiming near the player body so standing on a loose ledge never digs
		// downward behind the player while aiming elsewhere.
		if (MathF.Abs(rawDx) <= WorldScale.TileWorldPixels * 1.5f && MathF.Abs(rawDy) <= WorldScale.TileWorldPixels * 2f) {
			var bodyBlocking = new List<(int X, int Y)>(6);
			ScanPlayerBodyFootprint(q, Evaluate, Ignored, WithinReachBounds, bodyBlocking, corridorNonBlocking);
			for (int i = 0; i < bodyBlocking.Count; i++)
				AddUniqueBucket(fallbackBlocking, bodyBlocking[i].X, bodyBlocking[i].Y, bucket: 1);
		}

		if (fallbackBlocking.Count > 0) {
			selected = PickBestFallbackBlocking(
				fallbackBlocking, centerX, centerY, rawDx, rawDy,
				q.MouseX, q.MouseY, q.PickOriginX, q.PickOriginY);
			return true;
		}

		// Stage 4: Non-blocking residual matter (e.g. isolated 1-pixel dust specks) ONLY when zero passage-blocking
		// targets compete anywhere in the corridors or mouse neighborhood.
		if (corridorNonBlocking.Count > 0 || neighborhoodNonBlocking.Count > 0) {
			selected = PickBestNonBlocking(
				corridorNonBlocking, neighborhoodNonBlocking,
				centerX, centerY, rawDx, rawDy,
				query.MouseX, query.MouseY, query.PickOriginX, query.PickOriginY);
			return true;
		}

		return false;
	}

	private static void BuildCorridorRays(
		in LooseSmartCursorQuery q,
		float mouseX,
		float mouseY,
		int signX,
		int signY,
		Func<int, int, LooseCursorTile> evaluate,
		List<(int X, int Y)> starts,
		List<(int X, int Y)> ends)
	{
		const float tilePx = WorldScale.TileWorldPixels;
		int rowStep = signY == -1 && signX != 0 ? -1 : 1;
		int leadX = (int)((q.PlayerX + q.PlayerWidth / 2 + (q.PlayerWidth / 2 - 1) * signX) / tilePx);
		int startY = rowStep == -1
			? (int)((q.PlayerY + q.PlayerHeight - 1f) / tilePx)
			: (int)((q.PlayerY + 0.1) / (double)tilePx);
		int cols = q.PlayerWidth / WorldScale.TileWorldPixels + (q.PlayerWidth % WorldScale.TileWorldPixels != 0 ? 1 : 0);
		int rows = q.PlayerHeight / WorldScale.TileWorldPixels + (q.PlayerHeight % WorldScale.TileWorldPixels != 0 ? 1 : 0);

		if (signX != 0) {
			for (int i = 0; i < rows; i++) {
				int sx = Math.Clamp(leadX, 1, q.MaxTilesX - 1);
				int sy = Math.Clamp(startY + i * rowStep, 1, q.MaxTilesY - 1);
				if (evaluate(sx, sy).IsValid)
					starts.Add((sx, sy));
			}
		}
		if (signY != 0) {
			int leftX = (int)(q.PlayerX / tilePx);
			for (int j = 0; j < cols; j++) {
				int sx = Math.Clamp(leftX + j, 1, q.MaxTilesX - 1);
				int sy = Math.Clamp(startY, 1, q.MaxTilesY - 1);
				if (evaluate(sx, sy).IsValid)
					starts.Add((sx, sy));
			}
		}

		int endLeadX = (int)((mouseX + (q.PlayerWidth / 2 - 1) * signX) / tilePx);
		int endStartY = rowStep == -1
			? (int)((mouseY + q.PlayerHeight / 2 - 1f) / tilePx)
			: (int)((mouseY + 0.1 - (q.PlayerHeight / 2 + 1)) / (double)tilePx);
		if (q.GravDir == -1f && signY == 0)
			endStartY++;
		endLeadX = Math.Clamp(endLeadX, 1, q.MaxTilesX - 1);
		endStartY = Math.Clamp(endStartY, 1, q.MaxTilesY - 1);

		if (signX != 0) {
			for (int k = 0; k < rows; k++) {
				int ex = endLeadX;
				int ey = Math.Clamp(endStartY + k * rowStep, 1, q.MaxTilesY - 1);
				if (evaluate(ex, ey).IsValid)
					ends.Add((ex, ey));
			}
		}
		if (signY != 0) {
			int endLeftX = (int)((mouseX - q.PlayerWidth / 2f) / tilePx);
			for (int l = 0; l < cols; l++) {
				int ex = Math.Clamp(endLeftX + l, 1, q.MaxTilesX - 1);
				int ey = endStartY;
				if (evaluate(ex, ey).IsValid)
					ends.Add((ex, ey));
			}
		}
	}

	/// <summary>
	/// Traces the exact 3-tile-wide corridor of <c>Collision.TupleHitLine</c> including the start and final endpoint.
	/// Stops on the first passage-blocking target or solid barrier; records non-blocking dust specks without stopping
	/// so 1-pixel dust never hides a passage-blocking wall further along the ray.
	/// </summary>
	public static void TraceTupleRay(
		int x1,
		int y1,
		int x2,
		int y2,
		int ignoreX,
		int ignoreY,
		int maxTilesX,
		int maxTilesY,
		Func<int, int, LooseCursorTile> evaluate,
		Func<int, int, bool> isIgnored,
		Func<int, int, bool> withinBounds,
		bool matterOnly,
		List<(int X, int Y)> blockingHits,
		List<(int X, int Y, byte Cells)> nonBlockingHits)
	{
		int vx = Math.Clamp(x1, 1, maxTilesX - 1);
		int vy = Math.Clamp(y1, 1, maxTilesY - 1);
		int ex = Math.Clamp(x2, 1, maxTilesX - 1);
		int ey = Math.Clamp(y2, 1, maxTilesY - 1);

		bool recordedNonBlocking = false;
		bool InspectCandidate(int cx, int cy, out bool stopRay)
		{
			stopRay = false;
			LooseCursorTile tile = evaluate(cx, cy);
			if (!tile.IsValid) {
				stopRay = true;
				return true;
			}
			if (isIgnored(cx, cy))
				return false;

			if (tile.Kind == LooseCursorTargetKind.PassageBlocking && (!matterOnly || !tile.IsSolidBarrier)) {
				if (tile.InReach && withinBounds(cx, cy))
					AddUnique(blockingHits, (cx, cy));
				stopRay = true;
				return true;
			}
			if (tile.IsSolidBarrier) {
				// Unbreakable (or matterOnly-skipped) solid foreground block terminates this ray just like TupleHitLine.
				stopRay = true;
				return true;
			}
			if (!recordedNonBlocking && tile.Kind == LooseCursorTargetKind.NonBlockingMatter && tile.InReach && withinBounds(cx, cy)) {
				AddUniqueNonBlocking(nonBlockingHits, cx, cy, tile.DiggableCells);
				recordedNonBlocking = true;
			}
			return false;
		}

		float dxAbs = Math.Abs(vx - ex);
		float dyAbs = Math.Abs(vy - ey);
		if (dxAbs == 0f && dyAbs == 0f) {
			InspectCandidate(vx, vy, out _);
			return;
		}

		float stepXRatio = 1f, stepYRatio = 1f;
		if (dxAbs == 0f || dyAbs == 0f) {
			if (dxAbs == 0f) stepXRatio = 0f;
			if (dyAbs == 0f) stepYRatio = 0f;
		}
		else if (dxAbs > dyAbs)
			stepXRatio = dxAbs / dyAbs;
		else
			stepYRatio = dyAbs / dxAbs;

		float accX = 0f, accY = 0f;
		int axis = vy < ey ? 2 : 1;
		int remX = (int)dxAbs, remY = (int)dyAbs;
		int signX = Math.Sign(ex - vx), signY = Math.Sign(ey - vy);
		bool done = false, finalSingle = false;

		do {
			if (axis == 2) {
				accX += stepXRatio;
				int count = (int)accX;
				accX %= 1f;
				for (int j = 0; j < count; j++) {
					if (!evaluate(vx, vy - 1).IsValid || !evaluate(vx, vy + 1).IsValid)
						return;
					if (!isIgnored(vx, vy) && !isIgnored(vx, vy - 1) && !isIgnored(vx, vy + 1)) {
						if (ignoreY != -1 && signY < 0 && InspectCandidate(vx, vy - 1, out bool stopUp) && stopUp)
							return;
						if (ignoreY != 1 && signY > 0 && InspectCandidate(vx, vy + 1, out bool stopDown) && stopDown)
							return;
						if (InspectCandidate(vx, vy, out bool stopMid) && stopMid)
							return;
					}
					if (remX == 0 && remY == 0) {
						done = true;
						break;
					}
					vx += signX;
					remX--;
					if (remX == 0 && remY == 0 && count == 1)
						finalSingle = true;
				}
				if (remY != 0)
					axis = 1;
			}
			else {
				accY += stepYRatio;
				int count = (int)accY;
				accY %= 1f;
				for (int i = 0; i < count; i++) {
					if (!evaluate(vx - 1, vy).IsValid || !evaluate(vx + 1, vy).IsValid)
						return;
					if (!isIgnored(vx, vy) && !isIgnored(vx - 1, vy) && !isIgnored(vx + 1, vy)) {
						if (ignoreX != -1 && signX < 0 && InspectCandidate(vx - 1, vy, out bool stopLeft) && stopLeft)
							return;
						if (ignoreX != 1 && signX > 0 && InspectCandidate(vx + 1, vy, out bool stopRight) && stopRight)
							return;
						if (InspectCandidate(vx, vy, out bool stopMid) && stopMid)
							return;
					}
					if (remX == 0 && remY == 0) {
						done = true;
						break;
					}
					vy += signY;
					remY--;
					if (remX == 0 && remY == 0 && count == 1)
						finalSingle = true;
				}
				if (remX != 0)
					axis = 2;
			}

			if (InspectCandidate(vx, vy, out bool stopEnd) && stopEnd)
				return;
		}
		while (!(done || finalSingle));

		// Always ensure the final clamped endpoint itself was inspected.
		InspectCandidate(ex, ey, out _);
	}

	private static void ScanPlayerBodyFootprint(
		in LooseSmartCursorQuery q,
		Func<int, int, LooseCursorTile> evaluate,
		Func<int, int, bool> isIgnored,
		Func<int, int, bool> withinBounds,
		List<(int X, int Y)> blockingHits,
		List<(int X, int Y, byte Cells)> nonBlockingHits)
	{
		int x0 = Math.Clamp((int)MathF.Floor(q.PlayerX / WorldScale.TileWorldPixels), 1, q.MaxTilesX - 1);
		int x1 = Math.Clamp((int)MathF.Floor((q.PlayerX + q.PlayerWidth - 1f) / WorldScale.TileWorldPixels), 1, q.MaxTilesX - 1);
		int y0 = Math.Clamp((int)MathF.Floor(q.PlayerY / WorldScale.TileWorldPixels), 1, q.MaxTilesY - 1);
		int y1 = Math.Clamp((int)MathF.Floor((q.PlayerY + q.PlayerHeight - 1f) / WorldScale.TileWorldPixels), 1, q.MaxTilesY - 1);
		for (int ty = y0; ty <= y1; ty++) {
			for (int tx = x0; tx <= x1; tx++) {
				if (isIgnored(tx, ty) || !withinBounds(tx, ty))
					continue;
				LooseCursorTile tile = evaluate(tx, ty);
				if (!tile.IsValid || !tile.InReach || !tile.IsMatterTarget)
					continue;
				if (tile.Kind == LooseCursorTargetKind.PassageBlocking)
					AddUnique(blockingHits, (tx, ty));
				else
					AddUniqueNonBlocking(nonBlockingHits, tx, ty, tile.DiggableCells);
			}
		}
	}

	private static void ScanDirectCorridorPastBarriers(
		int x0,
		int y0,
		int x1,
		int y1,
		Func<int, int, LooseCursorTile> evaluate,
		Func<int, int, bool> isIgnored,
		Func<int, int, bool> withinBounds,
		List<(int X, int Y)> blockingHits,
		List<(int X, int Y, byte Cells)> nonBlockingHits)
	{
		int dx = Math.Abs(x1 - x0), dy = Math.Abs(y1 - y0);
		int sx = x0 < x1 ? 1 : -1, sy = y0 < y1 ? 1 : -1;
		int err = dx - dy;
		int cx = x0, cy = y0;
		while (true) {
			for (int oy = -1; oy <= 1; oy++) {
				for (int ox = -1; ox <= 1; ox++) {
					if (ox != 0 && oy != 0)
						continue;
					int tx = cx + ox, ty = cy + oy;
					if (isIgnored(tx, ty) || !withinBounds(tx, ty))
						continue;
					LooseCursorTile tile = evaluate(tx, ty);
					if (!tile.IsValid || !tile.InReach || !tile.IsMatterTarget)
						continue;
					if (tile.Kind == LooseCursorTargetKind.PassageBlocking)
						AddUnique(blockingHits, (tx, ty));
					else
						AddUniqueNonBlocking(nonBlockingHits, tx, ty, tile.DiggableCells);
				}
			}
			if (cx == x1 && cy == y1)
				break;
			int e2 = err * 2;
			if (e2 > -dy) { err -= dy; cx += sx; }
			if (e2 < dx) { err += dx; cy += sy; }
		}
	}

	private static (int X, int Y) PickBestFallbackBlocking(
		List<(int X, int Y, int Bucket)> candidates,
		float centerX,
		float centerY,
		float rawDx,
		float rawDy,
		float mouseX,
		float mouseY,
		float pickOriginX,
		float pickOriginY)
	{
		float aimLen = MathF.Sqrt(rawDx * rawDx + rawDy * rawDy);
		float dirX = aimLen > 0.001f ? rawDx / aimLen : 0f;
		float dirY = aimLen > 0.001f ? rawDy / aimLen : 0f;

		bool hasAny = false;
		bool bestForward = false;
		int bestBucket = int.MaxValue;
		float bestScore = float.PositiveInfinity;
		(int X, int Y) best = (-1, -1);
		for (int i = 0; i < candidates.Count; i++) {
			var c = candidates[i];
			float tx = c.X * WorldScale.TileWorldPixels + WorldScale.TileWorldPixels * 0.5f;
			float ty = c.Y * WorldScale.TileWorldPixels + WorldScale.TileWorldPixels * 0.5f;
			float vx = tx - centerX, vy = ty - centerY;
			float proj = aimLen > 0.001f ? vx * dirX + vy * dirY : 0f;
			float perp = aimLen > 0.001f ? MathF.Abs(vx * dirY - vy * dirX) : 0f;
			bool forward = aimLen <= 0.001f || proj >= -8f;
			float distOrigin = MathF.Sqrt((tx - pickOriginX) * (tx - pickOriginX) + (ty - pickOriginY) * (ty - pickOriginY));
			float distMouse = MathF.Sqrt((tx - mouseX) * (tx - mouseX) + (ty - mouseY) * (ty - mouseY));
			float score = c.Bucket == 0
				? distOrigin + perp * 1.5f
				: perp * 1.5f + distMouse + distOrigin * 0.25f;

			if (!hasAny) {
				hasAny = true;
				bestForward = forward;
				bestBucket = c.Bucket;
				bestScore = score;
				best = (c.X, c.Y);
				continue;
			}
			if (forward != bestForward) {
				if (forward) {
					bestForward = true;
					bestBucket = c.Bucket;
					bestScore = score;
					best = (c.X, c.Y);
				}
				continue;
			}
			if (c.Bucket != bestBucket) {
				if (c.Bucket < bestBucket) {
					bestBucket = c.Bucket;
					bestScore = score;
					best = (c.X, c.Y);
				}
				continue;
			}
			if (score < bestScore) {
				bestScore = score;
				best = (c.X, c.Y);
			}
		}
		return best;
	}

	private static (int X, int Y) PickBestNonBlocking(
		List<(int X, int Y, byte Cells)> corridor,
		List<(int X, int Y, int Ring, byte Cells)> neighborhood,
		float centerX,
		float centerY,
		float rawDx,
		float rawDy,
		float mouseX,
		float mouseY,
		float pickOriginX,
		float pickOriginY)
	{
		float aimLen = MathF.Sqrt(rawDx * rawDx + rawDy * rawDy);
		float dirX = aimLen > 0.001f ? rawDx / aimLen : 0f;
		float dirY = aimLen > 0.001f ? rawDy / aimLen : 0f;

		bool hasAny = false;
		bool bestForward = false;
		int bestBucket = int.MaxValue;
		float bestScore = float.PositiveInfinity;
		(int X, int Y) best = (-1, -1);

		void Consider(int x, int y, int bucket, byte cells)
		{
			float tx = x * WorldScale.TileWorldPixels + WorldScale.TileWorldPixels * 0.5f;
			float ty = y * WorldScale.TileWorldPixels + WorldScale.TileWorldPixels * 0.5f;
			float vx = tx - centerX, vy = ty - centerY;
			float proj = aimLen > 0.001f ? vx * dirX + vy * dirY : 0f;
			float perp = aimLen > 0.001f ? MathF.Abs(vx * dirY - vy * dirX) : 0f;
			bool forward = aimLen <= 0.001f || proj >= -8f;
			float distOrigin = MathF.Sqrt((tx - pickOriginX) * (tx - pickOriginX) + (ty - pickOriginY) * (ty - pickOriginY));
			float distMouse = MathF.Sqrt((tx - mouseX) * (tx - mouseX) + (ty - mouseY) * (ty - mouseY));
			float score = distOrigin * 0.5f + distMouse * 0.5f + perp - Math.Min((int)cells, 16) * 2f;

			if (!hasAny) {
				hasAny = true;
				bestForward = forward;
				bestBucket = bucket;
				bestScore = score;
				best = (x, y);
				return;
			}
			if (forward != bestForward) {
				if (forward) {
					bestForward = true;
					bestBucket = bucket;
					bestScore = score;
					best = (x, y);
				}
				return;
			}
			if (bucket != bestBucket) {
				if (bucket < bestBucket) {
					bestBucket = bucket;
					bestScore = score;
					best = (x, y);
				}
				return;
			}
			if (score < bestScore) {
				bestScore = score;
				best = (x, y);
			}
		}

		for (int i = 0; i < corridor.Count; i++)
			Consider(corridor[i].X, corridor[i].Y, bucket: 0, corridor[i].Cells);
		for (int i = 0; i < neighborhood.Count; i++)
			Consider(neighborhood[i].X, neighborhood[i].Y, bucket: neighborhood[i].Ring <= 1 ? 1 : 2, neighborhood[i].Cells);
		return best;
	}

	private static float TileDistance(int tileX, int tileY, float worldX, float worldY)
	{
		float dx = tileX * WorldScale.TileWorldPixels + WorldScale.TileWorldPixels * 0.5f - worldX;
		float dy = tileY * WorldScale.TileWorldPixels + WorldScale.TileWorldPixels * 0.5f - worldY;
		return MathF.Sqrt(dx * dx + dy * dy);
	}

	private static void AddUnique(List<(int X, int Y)> list, (int X, int Y) item)
	{
		for (int i = 0; i < list.Count; i++)
			if (list[i].X == item.X && list[i].Y == item.Y)
				return;
		list.Add(item);
	}

	private static void AddUniqueBucket(List<(int X, int Y, int Bucket)> list, int x, int y, int bucket)
	{
		for (int i = 0; i < list.Count; i++) {
			if (list[i].X == x && list[i].Y == y) {
				if (bucket < list[i].Bucket)
					list[i] = (x, y, bucket);
				return;
			}
		}
		list.Add((x, y, bucket));
	}

	private static void AddUniqueNonBlocking(List<(int X, int Y, byte Cells)> list, int x, int y, byte cells)
	{
		for (int i = 0; i < list.Count; i++)
			if (list[i].X == x && list[i].Y == y)
				return;
		list.Add((x, y, cells));
	}
}
