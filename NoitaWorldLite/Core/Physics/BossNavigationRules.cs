// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Numerics;
using Point = NoitaWorld.Core.Physics.FlyingPathSearch.Point;

namespace NoitaWorld.Core.Physics;

/// <summary>
/// Open-arena navigation, corridor clearance, bounded flight A*, and unbiased roaming for active Lite bosses.
/// Native Noita bosses rely on enclosed arenas (such as the Pyramid ceiling) and default ground-first/BFS pathing;
/// in an open Terraria world these rules prevent directional drift, floor-crawl stalls, and target loss.
/// </summary>
public static class BossNavigationRules
{
	/// <summary>Tracking envelope (Noita px = 400 Terraria tiles), covering the 320-tile boss retreat range.</summary>
	public const float EngagementRange = 1600f;
	/// <summary>Distance the live target must move from the planned goal before a flight path replans.</summary>
	public const float ReplanDistance = 48f;
	/// <summary>Stationary target arrival distance (MoveTo / MoveAroundNest) where hover braking takes over.</summary>
	public const float ArrivalTolerance = 4f;
	/// <summary>Hard node-expansion cap for bounded boss flight A* (2.5 frames in the shared 1000/frame queue).</summary>
	public const int FlightMaxIterations = 2500;
	public const int FlightMinDepth = 120;
	public const int FlightMaxDepth = 400;
	/// <summary>Playable world border inset in Terraria tiles (Player.BordersMovement stops at 40 tiles; +2 tiles keeps bosses out of solid-void edge bands).</summary>
	public const int HostPlayableMarginTiles = 42;

	/// <summary>
	/// Computes playable boss arena bounds in Noita pixels (4 Noita px per Terraria tile), shrinking gracefully on
	/// miniature synthetic test maps so <paramref name="minX"/> &lt; <paramref name="maxX"/> and <paramref name="minY"/> &lt; <paramref name="maxY"/> always hold.
	/// </summary>
	public static void ComputePlayableBounds(int maxTilesX, int maxTilesY, float clearanceRadiusPx,
		out float minX, out float minY, out float maxX, out float maxY, int marginTiles = HostPlayableMarginTiles)
	{
		float worldW = Math.Max(32, maxTilesX * WorldScale.NoitaPixelsPerTile);
		float worldH = Math.Max(32, maxTilesY * WorldScale.NoitaPixelsPerTile);
		float desiredPad = MathF.Max(8f, Math.Max(2, marginTiles) * WorldScale.NoitaPixelsPerTile + MathF.Max(0f, clearanceRadiusPx));
		float padX = MathF.Min(desiredPad, MathF.Max(4f, worldW * 0.5f - 8f));
		float padY = MathF.Min(desiredPad, MathF.Max(4f, worldH * 0.5f - 8f));
		minX = padX;
		minY = padY;
		maxX = worldW - padX;
		maxY = worldH - padY;
	}

	/// <summary>
	/// Clamps a boss's position (in Noita pixels) into playable bounds and strips any outward velocity component.
	/// Returns true when either position or velocity required clamping.
	/// </summary>
	public static bool ClampPositionAndVelocity(Vector2 positionPx, Vector2 velocity,
		float minX, float minY, float maxX, float maxY,
		out Vector2 clampedPositionPx, out Vector2 clampedVelocity)
	{
		clampedPositionPx = new Vector2(Math.Clamp(positionPx.X, minX, maxX), Math.Clamp(positionPx.Y, minY, maxY));
		clampedVelocity = velocity;
		if (positionPx.X <= minX && clampedVelocity.X < 0f) clampedVelocity.X = 0f;
		else if (positionPx.X >= maxX && clampedVelocity.X > 0f) clampedVelocity.X = 0f;
		if (positionPx.Y <= minY && clampedVelocity.Y < 0f) clampedVelocity.Y = 0f;
		else if (positionPx.Y >= maxY && clampedVelocity.Y > 0f) clampedVelocity.Y = 0f;
		return clampedPositionPx != positionPx || clampedVelocity != velocity;
	}

	private static readonly (int dx, int dy)[] UnstickOffsets = BuildUnstickOffsets();

	private static (int dx, int dy)[] BuildUnstickOffsets()
	{
		var offsets = new List<(int dx, int dy)>();
		for (int radius = 4; radius <= 32; radius += 4) {
			offsets.Add((0, -radius));
			offsets.Add((-radius, 0));
			offsets.Add((radius, 0));
			offsets.Add((0, radius));
			offsets.Add((-radius, -radius));
			offsets.Add((radius, -radius));
			offsets.Add((-radius, radius));
			offsets.Add((radius, radius));
		}
		return offsets.ToArray();
	}

	/// <summary>
	/// When a grounded target stands right on top of a floor, lift the boss's flight aim point by at most
	/// <paramref name="halfWidth"/> into clear air above the target so body-radius corridor checks do not trip on the floor.
	/// </summary>
	public static Vector2 LiftAboveFloor(Vector2 target, float halfWidth, Func<Point, bool> solid, Func<Point, bool> available = null)
	{
		if (halfWidth <= 0f) return target;
		int tx = (int)MathF.Floor(target.X), ty = (int)MathF.Floor(target.Y);
		int check = Math.Max(4, (int)MathF.Ceiling(halfWidth));
		int? floorY = null;
		for (int dy = 4; dy <= check + 4; dy += 4) {
			var probe = Point.FromPixel(tx, ty + dy);
			if (available != null && !available(probe)) break;
			if (solid(probe)) { floorY = probe.Y; break; }
		}
		if (!floorY.HasValue) return target;
		float desiredY = MathF.Min(target.Y, floorY.Value - halfWidth - 4f);
		if (desiredY >= target.Y) return target;
		float bestY = target.Y;
		for (float y = target.Y - 4f; y >= desiredY - 0.01f; y -= 4f) {
			var above = Point.FromPixel(tx, (int)MathF.Floor(y));
			var top = Point.FromPixel(tx, (int)MathF.Floor(y - halfWidth));
			if (available != null && (!available(above) || !available(top))) break;
			if (solid(above) || solid(top)) break;
			bestY = MathF.Max(desiredY, y);
		}
		return new(target.X, bestY);
	}

	/// <summary>
	/// Symmetric 4px grid corridor check (centre + perpendicular ±<paramref name="halfWidth"/> rays).
	/// Returns true when a flying boss can steer straight to <paramref name="to"/> without clipping terrain.
	/// </summary>
	public static bool HasClearCorridor(Vector2 from, Vector2 to, float halfWidth, Func<Point, bool> solid, Func<Point, bool> available = null)
	{
		if (!RayClear(from, to, solid, available)) return false;
		Vector2 delta = to - from;
		float length = delta.Length();
		if (halfWidth <= 0f || length < 4f) return true;
		Vector2 perp = new Vector2(-delta.Y / length, delta.X / length) * halfWidth;
		return RayClear(from + perp, to + perp, solid, available) && RayClear(from - perp, to - perp, solid, available);
	}

	private static bool RayClear(Vector2 a, Vector2 b, Func<Point, bool> solid, Func<Point, bool> available)
	{
		float length = Vector2.Distance(a, b);
		int steps = Math.Max(1, (int)MathF.Ceiling(length / 2f));
		Point? previous = null;
		for (int i = 0; i <= steps; i++) {
			float t = i / (float)steps;
			var point = Point.FromPixel((int)MathF.Floor(a.X + (b.X - a.X) * t), (int)MathF.Floor(a.Y + (b.Y - a.Y) * t));
			if (previous == point) continue;
			previous = point;
			if (available != null && !available(point)) return false;
			if (solid(point)) return false;
		}
		return true;
	}

	/// <summary>
	/// Weighted flight cost paired with FlyingPathSearch's Manhattan*10 heuristic (40 per 4px step).
	/// Base cost 10 (+10 fixed edge = 20) guides A* tightly around walls while keeping gentle clearance from roofs and floors.
	/// </summary>
	public static float FlightNodeCost(byte belowClearance, bool solid, bool solidBelow, bool dangerBelow,
		bool solidAbove, bool solidLeft, bool solidRight)
	{
		if (solid) return 5000f;
		float cost = 10f;
		if (belowClearance < 2) cost += (2 - belowClearance) * 10f;
		if (solidBelow) cost += 12f;
		if (solidAbove) cost += 10f;
		if (solidLeft) cost += 10f;
		if (solidRight) cost += 10f;
		if (dangerBelow) cost += 200f;
		return cost;
	}

	/// <summary>Keep airborne boss endpoints in the air; only nudge endpoints that sit inside solid terrain.</summary>
	public static Point ProjectOpenNode(Point point, Func<Point, bool> solid, Func<Point, bool> available = null)
	{
		if ((available == null || available(point)) && !solid(point)) return point;
		foreach (var (dx, dy) in UnstickOffsets) {
			var candidate = new Point(point.X + dx, point.Y + dy);
			if ((available == null || available(candidate)) && !solid(candidate)) return candidate;
		}
		return point;
	}

	public static int FlightDepthLimit(Point start, Point end) =>
		Math.Clamp(start.Manhattan(end) / 4 * 3 + 64, FlightMinDepth, FlightMaxDepth);

	public static bool ShouldReplan(Vector2 plannedGoal, Vector2 currentGoal, long frame, long nextSearchFrame) =>
		frame >= nextSearchFrame && Vector2.DistanceSquared(plannedGoal, currentGoal) > ReplanDistance * ReplanDistance;

	/// <summary>
	/// Uniform 360-degree roam target bounded around <paramref name="anchor"/>, replacing native open-air BFS
	/// roaming which deterministically marches up-and-west (-X, -Y) when unconstrained by a ceiling.
	/// </summary>
	public static Vector2 PickRoamGoal(Vector2 anchor, Vector2 current, float minRadius, float maxRadius,
		Func<float> randomUnit, Func<Point, bool> solid, Func<Point, bool> available = null)
	{
		float lo = MathF.Max(0f, MathF.Min(minRadius, maxRadius));
		float hi = MathF.Max(lo, maxRadius);
		Vector2? openFallback = null;
		for (int attempt = 0; attempt < 12; attempt++) {
			float angle = randomUnit() * MathF.Tau;
			float radius = lo + (hi - lo) * randomUnit();
			Vector2 candidate = anchor + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * radius;
			var node = Point.FromPixel((int)MathF.Floor(candidate.X), (int)MathF.Floor(candidate.Y));
			if (available != null && !available(node)) continue;
			if (solid(node)) continue;
			if (HasClearCorridor(current, candidate, 0f, solid, available)) return candidate;
			openFallback ??= candidate;
		}
		if (openFallback.HasValue) return openFallback.Value;
		var anchorNode = Point.FromPixel((int)MathF.Floor(anchor.X), (int)MathF.Floor(anchor.Y));
		return (available == null || available(anchorNode)) && !solid(anchorNode) ? anchor : current;
	}
}

/// <summary>
/// Single-mode flight-only A* wrapper for active flying bosses. Caps total expanded nodes so sealed bunkers fail
/// quickly instead of blocking the shared path queue, and records the closest reachable point to the goal.
/// </summary>
public sealed class BossFlightSearch : IPathSearch
{
	private readonly FlyingPathSearch _inner;
	private readonly Point _goal;
	private readonly int _maxIterations;
	private int _expanded;
	private long _closestDistanceSquared;

	public bool Finished { get; private set; }
	public int NativeIterations => _inner.NativeIterations;
	public IReadOnlyList<Point> Path => _inner.Path;
	public Point ClosestPoint { get; private set; }
	public bool Reached => _inner.Path.Count > 0;

	public BossFlightSearch(Point start, Point goal, Func<Point, Point, bool> pass, Func<Point, float> cost,
		Func<Point, bool> expand = null, Func<Point, float> edgeCost = null, int maxIterations = BossNavigationRules.FlightMaxIterations)
	{
		_goal = goal;
		_maxIterations = Math.Max(1, maxIterations);
		ClosestPoint = start;
		_closestDistanceSquared = DistanceSquared(start, goal);
		int depth = BossNavigationRules.FlightDepthLimit(start, goal);
		_inner = new FlyingPathSearch(start, goal, depth, pass, _ => false, cost, expand, edgeCost);
	}

	public bool AdvanceWorker(int sharedIterations)
	{
		if (Finished) return true;
		_inner.Advance(1, RecordExpanded);
		if (_inner.Finished || _expanded >= _maxIterations) Finished = true;
		return true;
	}

	private void RecordExpanded(Point point)
	{
		_expanded++;
		long d2 = DistanceSquared(point, _goal);
		if (d2 < _closestDistanceSquared) {
			_closestDistanceSquared = d2;
			ClosestPoint = point;
		}
	}

	private static long DistanceSquared(Point a, Point b)
	{
		long dx = a.X - b.X, dy = a.Y - b.Y;
		return dx * dx + dy * dy;
	}
}
