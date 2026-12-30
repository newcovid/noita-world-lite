// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Numerics;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Core.Lite;

/// <summary>
/// Pure-C# summon &amp; placement rules shared between runtime <c>LiteSpawnPlacement</c> and headless tests.
/// Computes playable world bounds (40-tile border guard via <see cref="BossNavigationRules"/>), platform-aware
/// standing checks, waterless/cavern fallbacks, minimal-occlusion search, and guaranteed Tier 4 safe offsets.
/// </summary>
public static class SummonPlacementRules
{
	public const int TileSize = WorldScale.TileWorldPixels;
	public const float MultiMemberSeparationTiles = 4f;
	public const float MultiMemberSeparationWorldPx = MultiMemberSeparationTiles * TileSize;
	public const float Tier4ClearancePx = 64f;
	public const float Tier4StaggerPx = 64f;

	private static readonly int[] GroundOffsets = [0, -1, -2];
	private static readonly int[] AirOffsets = [-1, -2, -3];
	private static readonly int[] GroupOffsets = [0, -1, 1, -2, 2, -3, 3, -4, 4];
	private static readonly int[] SummonColumns = [-12, 12, -16, 16, -20, 20, -24, 24, -28, 28, -32, 32, -36, 36];
	private static readonly int[] SummonRows = [0, -6, -12, 6, -18, 12];
	private static readonly (int dx, int dy)[] Tier2Offsets = BuildTier2Offsets();

	public readonly record struct EnvelopeBounds(float Left, float Top, float Right, float Bottom)
	{
		public float WidthNoitaPx => MathF.Max(0f, Right - Left);
		public float HeightNoitaPx => MathF.Max(0f, Bottom - Top);
		public float WidthWorldPx => WidthNoitaPx * WorldScale.WorldPixelsPerNoitaPixel;
		public float HeightWorldPx => HeightNoitaPx * WorldScale.WorldPixelsPerNoitaPixel;
		public float ClearanceRadiusNoitaPx => MathF.Max(WidthNoitaPx, HeightNoitaPx) * 0.5f;

		public EnvelopeBounds Union(EnvelopeBounds other) => new(
			MathF.Min(Left, other.Left), MathF.Min(Top, other.Top),
			MathF.Max(Right, other.Right), MathF.Max(Bottom, other.Bottom));

		public WorldRect ToWorldRect(Vector2 originWorld) => new(
			originWorld.X + Left * WorldScale.WorldPixelsPerNoitaPixel,
			originWorld.Y + Top * WorldScale.WorldPixelsPerNoitaPixel,
			originWorld.X + Right * WorldScale.WorldPixelsPerNoitaPixel,
			originWorld.Y + Bottom * WorldScale.WorldPixelsPerNoitaPixel);

		public Vector2 CenterOffsetWorld() => new(
			(Left + Right) * 0.5f * WorldScale.WorldPixelsPerNoitaPixel,
			(Top + Bottom) * 0.5f * WorldScale.WorldPixelsPerNoitaPixel);
	}

	public readonly record struct WorldRect(float Left, float Top, float Right, float Bottom)
	{
		public float Width => Right - Left;
		public float Height => Bottom - Top;

		public bool Intersects(WorldRect other) =>
			Left < other.Right && Right > other.Left && Top < other.Bottom && Bottom > other.Top;
	}

	private static (int dx, int dy)[] BuildTier2Offsets()
	{
		var seen = new HashSet<(int, int)>();
		var list = new List<(int, int)>();
		foreach (int dx in SummonColumns) {
			foreach (int dy in SummonRows) {
				if (seen.Add((dx, dy))) list.Add((dx, dy));
			}
		}
		int[] denseRows = [0, -2, 2, -4, 4, -6, 6, -8, 8, -10, 10, -12, 12, -14, 14, -16, 16, -18, 18];
		for (int radius = 8; radius <= 36; radius += 2) {
			foreach (int dx in new[] { -radius, radius }) {
				foreach (int dy in denseRows) {
					if (seen.Add((dx, dy))) list.Add((dx, dy));
				}
			}
		}
		return list.ToArray();
	}

	public static int TileAt(float origin, float offset) =>
		(int)MathF.Floor((origin + offset * WorldScale.WorldPixelsPerNoitaPixel) / TileSize);

	public static int LastTileAt(float origin, float offset) =>
		(int)MathF.Ceiling((origin + offset * WorldScale.WorldPixelsPerNoitaPixel) / TileSize) - 1;

	public static WorldRect ComputePlayableWorldBounds(int maxTilesX, int maxTilesY, float clearanceRadiusNoitaPx = 0f)
	{
		BossNavigationRules.ComputePlayableBounds(maxTilesX, maxTilesY, clearanceRadiusNoitaPx,
			out float minX, out float minY, out float maxX, out float maxY);
		float px = WorldScale.WorldPixelsPerNoitaPixel;
		return new WorldRect(minX * px, minY * px, maxX * px, maxY * px);
	}

	private static void GetAllowedOriginRange(EnvelopeBounds box, int maxTilesX, int maxTilesY,
		out float minOriginX, out float minOriginY, out float maxOriginX, out float maxOriginY)
	{
		WorldRect envBounds = ComputePlayableWorldBounds(maxTilesX, maxTilesY, 0f);
		WorldRect centerBounds = ComputePlayableWorldBounds(maxTilesX, maxTilesY, box.ClearanceRadiusNoitaPx);
		float px = WorldScale.WorldPixelsPerNoitaPixel;
		Vector2 centerOffset = box.CenterOffsetWorld();

		minOriginX = MathF.Max(envBounds.Left - box.Left * px, centerBounds.Left - centerOffset.X);
		maxOriginX = MathF.Min(envBounds.Right - box.Right * px, centerBounds.Right - centerOffset.X);
		minOriginY = MathF.Max(envBounds.Top - box.Top * px, centerBounds.Top - centerOffset.Y);
		maxOriginY = MathF.Min(envBounds.Bottom - box.Bottom * px, centerBounds.Bottom - centerOffset.Y);
	}

	public static Vector2 ClampOriginToPlayableBounds(Vector2 originWorld, EnvelopeBounds box, int maxTilesX, int maxTilesY)
	{
		GetAllowedOriginRange(box, maxTilesX, maxTilesY,
			out float minOriginX, out float minOriginY, out float maxOriginX, out float maxOriginY);
		float x = minOriginX <= maxOriginX
			? Math.Clamp(originWorld.X, minOriginX, maxOriginX)
			: (minOriginX + maxOriginX) * 0.5f;
		float y = minOriginY <= maxOriginY
			? Math.Clamp(originWorld.Y, minOriginY, maxOriginY)
			: (minOriginY + maxOriginY) * 0.5f;
		return new Vector2(x, y);
	}

	public static bool IsOriginInsidePlayableBounds(Vector2 originWorld, EnvelopeBounds box, int maxTilesX, int maxTilesY)
	{
		GetAllowedOriginRange(box, maxTilesX, maxTilesY,
			out float minOriginX, out float minOriginY, out float maxOriginX, out float maxOriginY);
		if (minOriginX > maxOriginX || minOriginY > maxOriginY) {
			WorldRect envBounds = ComputePlayableWorldBounds(maxTilesX, maxTilesY, 0f);
			Vector2 center = originWorld + box.CenterOffsetWorld();
			return center.X >= envBounds.Left && center.X <= envBounds.Right &&
			       center.Y >= envBounds.Top && center.Y <= envBounds.Bottom;
		}
		return originWorld.X >= minOriginX && originWorld.X <= maxOriginX &&
		       originWorld.Y >= minOriginY && originWorld.Y <= maxOriginY;
	}

	public static bool Free(Vector2 origin, EnvelopeBounds box, bool water, bool burrow,
		Func<int, int, int, bool> inWorld, Func<int, int, bool> isSolid, Func<int, int, bool> hasLiquid)
	{
		int left = TileAt(origin.X, box.Left), right = LastTileAt(origin.X, box.Right);
		int top = TileAt(origin.Y, box.Top), bottom = LastTileAt(origin.Y, box.Bottom);
		if (right < left) right = left;
		if (bottom < top) bottom = top;
		int margin = burrow ? 10 : 1;
		if (!inWorld(left, top, margin) || !inWorld(right, bottom, margin)) return false;
		if (burrow) return true;
		int submerged = 0;
		for (int x = left; x <= right; x++) {
			for (int y = top; y <= bottom; y++) {
				if (isSolid(x, y)) return false;
				if (water && hasLiquid(x, y)) submerged++;
			}
		}
		return !water || submerged * 2 >= (right - left + 1) * (bottom - top + 1);
	}

	public static bool TryAt(LiteSpawnPlacementKind kind, EnvelopeBounds box, int x, int y,
		Func<int, int, int, bool> inWorld, Func<int, int, bool> isSolid,
		Func<int, int, bool> supportsStanding, Func<int, int, bool> hasLiquid,
		out Vector2 origin, bool allowWaterless = false, bool allowPlatformSupport = true)
	{
		float rowTop = y * TileSize;
		origin = new Vector2(x * TileSize + TileSize / 2f,
			kind == LiteSpawnPlacementKind.Ground ? rowTop - box.Bottom * WorldScale.WorldPixelsPerNoitaPixel - 1f : rowTop);
		bool requireWater = kind == LiteSpawnPlacementKind.Water && !allowWaterless;
		if (!Free(origin, box, requireWater, kind == LiteSpawnPlacementKind.Burrow, inWorld, isSolid, hasLiquid))
			return false;
		if (kind != LiteSpawnPlacementKind.Ground) return true;
		int startCol = TileAt(origin.X, box.Left), endCol = LastTileAt(origin.X, box.Right);
		if (endCol < startCol) endCol = startCol;
		for (int column = startCol; column <= endCol; column++) {
			if (!inWorld(column, y, 0)) continue;
			if (allowPlatformSupport ? supportsStanding(column, y) : isSolid(column, y))
				return true;
		}
		return false;
	}

	public static bool TryWall(EnvelopeBounds box, int x, int y, int facing,
		Func<int, int, int, bool> inWorld, Func<int, int, bool> isSolid, Func<int, int, bool> hasLiquid,
		out Vector2 origin)
	{
		float center = x * TileSize + TileSize / 2f;
		int wall = facing < 0 ? LastTileAt(center, box.Right) + 1 : TileAt(center, box.Left) - 1;
		float backEdge = facing < 0 ? wall * TileSize : (wall + 1) * TileSize;
		origin = new Vector2(backEdge - (facing < 0 ? box.Right : box.Left) * WorldScale.WorldPixelsPerNoitaPixel + facing, y * TileSize);
		if (!Free(origin, box, water: false, burrow: false, inWorld, isSolid, hasLiquid)) return false;
		int front = facing < 0 ? TileAt(origin.X, box.Left) - 1 : LastTileAt(origin.X, box.Right) + 1;
		bool supported = false;
		for (int row = TileAt(origin.Y, box.Top); row <= LastTileAt(origin.Y, box.Bottom); row++) {
			if (!inWorld(wall, row, 0)) return false;
			supported |= isSolid(wall, row);
			if (!inWorld(front, row, 1) || !inWorld(front + facing, row, 1)
				|| isSolid(front, row) || isSolid(front + facing, row)) return false;
		}
		return supported;
	}

	public static bool TryResolvePlacement(LiteSpawnPlacementKind kind, EnvelopeBounds box, int facing,
		int tileX, int tileY, bool wet,
		Func<int, int, int, bool> inWorld, Func<int, int, bool> isSolid,
		Func<int, int, bool> supportsStanding, Func<int, int, bool> hasLiquid,
		out Vector2 originWorld, bool allowWaterless = false, bool allowPlatformSupport = true)
	{
		originWorld = default;
		if (kind is LiteSpawnPlacementKind.WallLeft or LiteSpawnPlacementKind.WallRight)
			return TryWall(box, tileX, tileY, facing, inWorld, isSolid, hasLiquid, out originWorld);
		if (kind == LiteSpawnPlacementKind.Water && !wet && !allowWaterless)
			return false;
		if (kind is LiteSpawnPlacementKind.Ground or LiteSpawnPlacementKind.Air) {
			foreach (int dy in kind == LiteSpawnPlacementKind.Ground ? GroundOffsets : AirOffsets)
				if (TryAt(kind, box, tileX, tileY + dy, inWorld, isSolid, supportsStanding, hasLiquid,
					out originWorld, allowWaterless, allowPlatformSupport))
					return true;
			return false;
		}
		return TryAt(kind, box, tileX, tileY, inWorld, isSolid, supportsStanding, hasLiquid,
			out originWorld, allowWaterless, allowPlatformSupport);
	}

	public static bool TryResolveBossGroupPlacements(LiteSpawnPlacementKind[] kinds, EnvelopeBounds[] boxes,
		int tileX, int tileY,
		Func<int, int, int, bool> inWorld, Func<int, int, bool> isSolid,
		Func<int, int, bool> supportsStanding, Func<int, int, bool> hasLiquid,
		out Vector2[] origins, bool allowPlatformSupport = false)
	{
		origins = [];
		if (kinds == null || boxes == null || kinds.Length != 4 || boxes.Length != 4)
			return false;
		var locations = new Vector2[4];
		int[] columns = [
			tileX,
			tileX + Gap(boxes[0], boxes[1]),
			tileX - Gap(boxes[2], boxes[0]),
			tileX + Gap(boxes[0], boxes[1]) + Gap(boxes[1], boxes[3]),
		];
		for (int i = 0; i < 4; i++) {
			var kind = kinds[i];
			if (kind is not (LiteSpawnPlacementKind.Ground or LiteSpawnPlacementKind.Air))
				return false;
			bool placed = false;
			foreach (int dy in GroupOffsets) {
				if (TryAt(kind, boxes[i], columns[i], tileY + dy, inWorld, isSolid, supportsStanding, hasLiquid,
					out locations[i], allowWaterless: false, allowPlatformSupport: allowPlatformSupport)) {
					placed = true;
					break;
				}
			}
			if (!placed) return false;
		}
		origins = locations;
		return true;

		static int Gap(EnvelopeBounds left, EnvelopeBounds right) => 2 + (int)MathF.Ceiling(Math.Max(
			(left.Right - left.Left + right.Right - right.Left) / 2f, left.Right - left.Left) / TileSize);
	}

	public static bool TryResolveSummonPlacements(
		LiteSpawnPlacementKind[] kinds,
		EnvelopeBounds[] boxes,
		int[] facings,
		Vector2 playerCenter,
		WorldRect playerHitbox,
		int playerDirection,
		int maxTilesX,
		int maxTilesY,
		Func<int, int, int, bool> inWorld,
		Func<int, int, bool> isSolid,
		Func<int, int, bool> supportsStanding,
		Func<int, int, bool> hasLiquid,
		out Vector2[] origins)
	{
		origins = [];
		if (kinds == null || boxes == null || facings == null || kinds.Length == 0 ||
			boxes.Length != kinds.Length || facings.Length != kinds.Length)
			return false;

		int count = kinds.Length;
		int centerX = (int)MathF.Floor(playerCenter.X / TileSize);
		int centerY = (int)MathF.Floor(playerCenter.Y / TileSize);

		bool IsValidCandidate(Vector2 origin, EnvelopeBounds box) =>
			!box.ToWorldRect(origin).Intersects(playerHitbox) &&
			IsOriginInsidePlayableBounds(origin, box, maxTilesX, maxTilesY);

		// Tier 1: Extended air + platform support + group formation + waterless fish_giga, avoiding playerHitbox.
		foreach (int dx in SummonColumns) {
			foreach (int dy in SummonRows) {
				int x = centerX + dx, y = centerY + dy;
				if (!inWorld(x, y, 1)) continue;
				if (count == 4 && TryResolveBossGroupPlacements(kinds, boxes, x, y,
					inWorld, isSolid, supportsStanding, hasLiquid, out var groupOrigins, allowPlatformSupport: true)) {
					bool allValid = true;
					for (int i = 0; i < 4; i++) {
						if (!IsValidCandidate(groupOrigins[i], boxes[i])) {
							allValid = false;
							break;
						}
					}
					if (allValid) {
						origins = groupOrigins;
						return true;
					}
				}
				else if (count == 1 && TryResolvePlacement(kinds[0], boxes[0], facings[0], x, y, wet: false,
					inWorld, isSolid, supportsStanding, hasLiquid, out var singleOrigin,
					allowWaterless: true, allowPlatformSupport: true) && IsValidCandidate(singleOrigin, boxes[0])) {
					origins = [singleOrigin];
					return true;
				}
			}
		}

		// Tier 2: Split multi-member formations & allow unsupported hover in clear air (>= 4 tiles separation).
		var tier2Origins = new Vector2[count];
		bool tier2Ok = true;
		for (int i = 0; i < count; i++) {
			bool placed = false;
			foreach (var (dx, dy) in Tier2Offsets) {
				int x = centerX + dx, y = centerY + dy;
				if (!inWorld(x, y, 1)) continue;
				var origin = new Vector2(x * TileSize + TileSize / 2f, y * TileSize);
				if (!IsValidCandidate(origin, boxes[i])) continue;
				if (!Free(origin, boxes[i], water: false, burrow: false, inWorld, isSolid, hasLiquid)) continue;
				if (!IsSeparated(origin, boxes[i], tier2Origins, boxes, i, MultiMemberSeparationWorldPx)) continue;
				tier2Origins[i] = origin;
				placed = true;
				break;
			}
			if (!placed) {
				tier2Ok = false;
				break;
			}
		}
		if (tier2Ok) {
			origins = tier2Origins;
			return true;
		}

		// Tier 3: Minimal solid tile occlusion inside playableBounds (dx [-24..24], dy [-16..12] step 2).
		var tier3Origins = new Vector2[count];
		bool tier3Ok = true;
		for (int i = 0; i < count; i++) {
			Vector2 bestSepOrigin = default;
			int bestSepSolids = int.MaxValue;
			float bestSepPenalty = float.MaxValue;
			bool foundSep = false;

			Vector2 bestAnyOrigin = default;
			int bestAnySolids = int.MaxValue;
			float bestAnyPenalty = float.MaxValue;
			bool foundAny = false;

			for (int dx = -24; dx <= 24; dx += 2) {
				for (int dy = -16; dy <= 12; dy += 2) {
					int x = centerX + dx, y = centerY + dy;
					var origin = new Vector2(x * TileSize + TileSize / 2f, y * TileSize);
					if (!IsValidCandidate(origin, boxes[i])) continue;

					int solids = CountSolidTiles(origin, boxes[i], inWorld, isSolid);
					float dist = Vector2.Distance(origin + boxes[i].CenterOffsetWorld(), playerCenter);
					float penalty = MathF.Abs(dist - 160f);

					if (IsSeparated(origin, boxes[i], tier3Origins, boxes, i, MultiMemberSeparationWorldPx)) {
						if (!foundSep || solids < bestSepSolids || (solids == bestSepSolids && penalty < bestSepPenalty)) {
							foundSep = true;
							bestSepOrigin = origin;
							bestSepSolids = solids;
							bestSepPenalty = penalty;
						}
					}
					else if (!SharesOrigin(origin, tier3Origins, i)) {
						if (!foundAny || solids < bestAnySolids || (solids == bestAnySolids && penalty < bestAnyPenalty)) {
							foundAny = true;
							bestAnyOrigin = origin;
							bestAnySolids = solids;
							bestAnyPenalty = penalty;
						}
					}
				}
			}

			if (foundSep) tier3Origins[i] = bestSepOrigin;
			else if (foundAny) tier3Origins[i] = bestAnyOrigin;
			else {
				tier3Ok = false;
				break;
			}
		}
		if (tier3Ok) {
			origins = tier3Origins;
			return true;
		}

		// Tier 4: Deterministic safe offset clamped to playableBounds along player facing side; never returns false.
		float dir = playerDirection < 0 ? -1f : 1f;
		float playerWidth = MathF.Max(TileSize, playerHitbox.Width);
		float playerHeight = MathF.Max(TileSize, playerHitbox.Height);
		var tier4Origins = new Vector2[count];
		for (int i = 0; i < count; i++) {
			float baseOffsetX = boxes[i].WidthWorldPx * 0.5f + playerWidth * 0.5f + Tier4ClearancePx;
			float staggerX = count > 1 ? (i / 2) * Tier4StaggerPx : 0f;
			float staggerY = count > 1 ? (i % 2 == 0 ? -Tier4StaggerPx : Tier4StaggerPx) : 0f;

			Vector2 chosen = ResolveTier4Candidate(boxes[i], playerCenter, maxTilesX, maxTilesY,
				dir * (baseOffsetX + staggerX), staggerY);
			if (boxes[i].ToWorldRect(chosen).Intersects(playerHitbox)) {
				Vector2 opposite = ResolveTier4Candidate(boxes[i], playerCenter, maxTilesX, maxTilesY,
					-dir * (baseOffsetX + staggerX), staggerY);
				if (!boxes[i].ToWorldRect(opposite).Intersects(playerHitbox)) {
					chosen = opposite;
				}
				else {
					float verticalOffset = boxes[i].HeightWorldPx * 0.5f + playerHeight * 0.5f + Tier4ClearancePx;
					Vector2 above = ResolveTier4Candidate(boxes[i], playerCenter, maxTilesX, maxTilesY,
						count > 1 ? dir * ((i - (count - 1) * 0.5f) * Tier4StaggerPx) : 0f, -verticalOffset);
					Vector2 below = ResolveTier4Candidate(boxes[i], playerCenter, maxTilesX, maxTilesY,
						count > 1 ? dir * ((i - (count - 1) * 0.5f) * Tier4StaggerPx) : 0f, verticalOffset);
					if (!boxes[i].ToWorldRect(above).Intersects(playerHitbox)) chosen = above;
					else if (!boxes[i].ToWorldRect(below).Intersects(playerHitbox)) chosen = below;
				}
			}
			tier4Origins[i] = chosen;
		}
		origins = tier4Origins;
		return true;
	}

	private static Vector2 ResolveTier4Candidate(EnvelopeBounds box, Vector2 playerCenter, int maxTilesX, int maxTilesY,
		float offsetX, float offsetY)
	{
		Vector2 targetCenter = new(playerCenter.X + offsetX, playerCenter.Y + offsetY);
		Vector2 rawOrigin = targetCenter - box.CenterOffsetWorld();
		return ClampOriginToPlayableBounds(rawOrigin, box, maxTilesX, maxTilesY);
	}

	private static bool IsSeparated(Vector2 candidateOrigin, EnvelopeBounds candidateBox,
		Vector2[] previousOrigins, EnvelopeBounds[] allBoxes, int count, float minDistancePx)
	{
		float minDistSq = minDistancePx * minDistancePx;
		Vector2 candidateCenter = candidateOrigin + candidateBox.CenterOffsetWorld();
		for (int j = 0; j < count; j++) {
			Vector2 otherCenter = previousOrigins[j] + allBoxes[j].CenterOffsetWorld();
			if (Vector2.DistanceSquared(candidateCenter, otherCenter) < minDistSq)
				return false;
		}
		return true;
	}

	private static bool SharesOrigin(Vector2 candidateOrigin, Vector2[] previousOrigins, int count)
	{
		for (int j = 0; j < count; j++) {
			if (Vector2.DistanceSquared(candidateOrigin, previousOrigins[j]) < 1f)
				return true;
		}
		return false;
	}

	private static int CountSolidTiles(Vector2 origin, EnvelopeBounds box,
		Func<int, int, int, bool> inWorld, Func<int, int, bool> isSolid)
	{
		int left = TileAt(origin.X, box.Left), right = LastTileAt(origin.X, box.Right);
		int top = TileAt(origin.Y, box.Top), bottom = LastTileAt(origin.Y, box.Bottom);
		if (right < left) right = left;
		if (bottom < top) bottom = top;
		int count = 0;
		for (int x = left; x <= right; x++) {
			for (int y = top; y <= bottom; y++) {
				if (!inWorld(x, y, 1) || isSolid(x, y))
					count++;
			}
		}
		return count;
	}
}
