using System;
using System.Numerics;
using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.Fixtures;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Core.Physics;

/// <summary>What kind of Noita surface a Terraria grappling hook is currently anchored to.</summary>
public enum GrappleAnchorKind : byte
{
	None = 0,
	Matter = 1,
	RigidBody = 2,
}

/// <summary>World-pixel origin and angle (radians) of a rigid body or replicated body part.</summary>
public readonly record struct GrapplePose(float OriginWorldX, float OriginWorldY, float Angle)
{
	public bool Valid => float.IsFinite(OriginWorldX) && float.IsFinite(OriginWorldY) && float.IsFinite(Angle);

	/// <summary>Converts a world-pixel point into body-local offset coordinates (world pixels).</summary>
	public (float LocalX, float LocalY) ToLocalOffset(float worldX, float worldY)
	{
		float dx = worldX - OriginWorldX, dy = worldY - OriginWorldY;
		(float sin, float cos) = MathF.SinCos(-Angle);
		return (dx * cos - dy * sin, dx * sin + dy * cos);
	}

	/// <summary>Converts a body-local offset (world pixels) back to world pixels at this pose.</summary>
	public (float WorldX, float WorldY) ToWorldPoint(float localX, float localY)
	{
		(float sin, float cos) = MathF.SinCos(Angle);
		return (OriginWorldX + localX * cos - localY * sin, OriginWorldY + localX * sin + localY * cos);
	}
}

/// <summary>Result of a grappling-hook probe/sweep hitting a Noita matter cell.</summary>
public readonly record struct GrappleMatterHit(
	int CellX,
	int CellY,
	float AnchorWorldX,
	float AnchorWorldY,
	ushort Material,
	float DistanceSquared);

/// <summary>Result of a grappling-hook probe/sweep hitting a Box2D rigid body.</summary>
public readonly record struct GrappleBodyHit(
	Body Body,
	float AnchorWorldX,
	float AnchorWorldY,
	float LocalOffsetX,
	float LocalOffsetY,
	float NormalX,
	float NormalY,
	float DistanceSquared);

/// <summary>Result of a grappling-hook probe/sweep hitting a replicated rigid-body DrawPart.</summary>
public readonly record struct GrapplePartHit(
	float AnchorWorldX,
	float AnchorWorldY,
	float LocalOffsetX,
	float LocalOffsetY,
	float DistanceSquared);

/// <summary>
/// Pure geometry, latch/hold/release rules, body-tracking math, and bounded reaction impulses for
/// Terraria grappling hooks interacting with Noita matter cells and rigid bodies. Zero Terraria/tML dependency.
/// </summary>
public static class GrappleSupport
{
	/// <summary>Matches vanilla <c>AI_007_GrapplingHooks</c>'s 10×10 world-pixel probe box around the hook center.</summary>
	public const float ProbeHalfWorldPx = 5f;

	/// <summary>Maximum per-tick displacement (world px) treated as a continuous flight sweep (guards against teleports).</summary>
	public const float MaxSweepWorldPx = 96f;

	/// <summary>Slight inward embed (Noita px) along the surface normal so rotated edge anchors sit cleanly inside the body.</summary>
	public const float SurfaceEmbedNoitaPx = 0.25f;

	/// <summary>Surface tolerance (Noita px) when verifying that anchored body pixels/fixtures still exist.</summary>
	public const float BodyHoldRadiusNoitaPx = 0.65f;

	/// <summary>Minimum player-to-anchor distance (world px) before applying gentle pull tug to a dynamic body.</summary>
	public const float MinTugDistanceWorldPx = 28f;

	/// <summary>Maximum body speed toward the player (m/s) that grappling-hook tugging will accelerate up to.</summary>
	public const float MaxTugSpeedMeters = 2.5f;

	/// <summary>Maximum velocity delta (m/s) imparted on initial hook impact to a unit-mass dynamic body.</summary>
	public const float MaxImpactDeltaVMeters = 1.5f;

	private const float CellWorldPx = WorldScale.WorldPixelsPerNoitaPixel;
	private const float ProbeNoitaPx = ProbeHalfWorldPx / CellWorldPx;
	private static readonly (float Ox, float Oy)[] ProbeOffsetsNoita = [
		(0f, 0f),
		(ProbeNoitaPx * 0.5f, 0f), (-ProbeNoitaPx * 0.5f, 0f), (0f, ProbeNoitaPx * 0.5f), (0f, -ProbeNoitaPx * 0.5f),
		(ProbeNoitaPx, 0f), (-ProbeNoitaPx, 0f), (0f, ProbeNoitaPx), (0f, -ProbeNoitaPx),
		(ProbeNoitaPx, ProbeNoitaPx), (-ProbeNoitaPx, ProbeNoitaPx), (ProbeNoitaPx, -ProbeNoitaPx), (-ProbeNoitaPx, -ProbeNoitaPx),
	];

	// ---- Matter cells --------------------------------------------------------------------------------------------------

	/// <summary>
	/// Whether the matter cell at (<paramref name="cellX"/>, <paramref name="cellY"/>) can be grappled:
	/// solid or grappleable powder/sand matter matching <see cref="LooseFooting.Holds(CellWorld, int, int)"/>
	/// (excludes air, liquids, gases, fire, and host-bound liquids such as <c>fusion_honey</c>).
	/// </summary>
	public static bool CanLatchMatterCell(CellWorld world, int cellX, int cellY, out ushort material,
		Func<int, int, CellWorld> viewAt = null)
	{
		material = 0;
		var view = viewAt?.Invoke(cellX, cellY) ?? world;
		if (view == null || !view.InBounds(cellX, cellY))
			return false;
		material = view.Get(cellX, cellY);
		return LooseFooting.Holds(view, material);
	}

	/// <summary>Whether supporting matter remains at the anchored cell (<paramref name="cellX"/>, <paramref name="cellY"/>).</summary>
	public static bool HasMatterAnchorSupport(CellWorld world, int cellX, int cellY, Func<int, int, CellWorld> viewAt = null) =>
		CanLatchMatterCell(world, cellX, cellY, out _, viewAt);

	/// <summary>
	/// Sweeps the hook's flight segment (<paramref name="fromWorldX"/>, <paramref name="fromWorldY"/>) →
	/// (<paramref name="toWorldX"/>, <paramref name="toWorldY"/>) and probes the 10×10 world-pixel box around the endpoint
	/// for the first/closest grappleable Noita matter cell.
	/// </summary>
	public static bool TryFindMatterLatch(CellWorld world, float fromWorldX, float fromWorldY, float toWorldX, float toWorldY,
		out GrappleMatterHit hit, Func<int, int, CellWorld> viewAt = null)
	{
		hit = default;
		if (world == null || !float.IsFinite(fromWorldX) || !float.IsFinite(fromWorldY) ||
			!float.IsFinite(toWorldX) || !float.IsFinite(toWorldY))
			return false;

		float dx = toWorldX - fromWorldX, dy = toWorldY - fromWorldY;
		float moveSq = dx * dx + dy * dy;
		bool sweep = moveSq > 1e-6f && moveSq <= MaxSweepWorldPx * MaxSweepWorldPx;
		if (sweep && TrySweepMatterCells(world, fromWorldX, fromWorldY, toWorldX, toWorldY, out hit, viewAt))
			return true;

		// Probe the vanilla 10×10 world-pixel box around the hook center, picking the closest holding cell.
		int x0 = (int)MathF.Floor((toWorldX - ProbeHalfWorldPx) / CellWorldPx);
		int x1 = (int)MathF.Floor((toWorldX + ProbeHalfWorldPx) / CellWorldPx);
		int y0 = (int)MathF.Floor((toWorldY - ProbeHalfWorldPx) / CellWorldPx);
		int y1 = (int)MathF.Floor((toWorldY + ProbeHalfWorldPx) / CellWorldPx);

		float refX = sweep ? fromWorldX : toWorldX;
		float refY = sweep ? fromWorldY : toWorldY;
		bool found = false;
		float bestToSq = float.PositiveInfinity;
		for (int cy = y0; cy <= y1; cy++) {
			for (int cx = x0; cx <= x1; cx++) {
				if (!CanLatchMatterCell(world, cx, cy, out ushort mat, viewAt))
					continue;
				float ax = (cx + 0.5f) * CellWorldPx;
				float ay = (cy + 0.5f) * CellWorldPx;
				float toDx = ax - toWorldX, toDy = ay - toWorldY;
				float toSq = toDx * toDx + toDy * toDy;
				if (toSq < bestToSq) {
					bestToSq = toSq;
					float rDx = ax - refX, rDy = ay - refY;
					hit = new GrappleMatterHit(cx, cy, ax, ay, mat, rDx * rDx + rDy * rDy);
					found = true;
				}
			}
		}
		return found;
	}

	private static bool TrySweepMatterCells(CellWorld world, float fromWorldX, float fromWorldY, float toWorldX, float toWorldY,
		out GrappleMatterHit hit, Func<int, int, CellWorld> viewAt)
	{
		hit = default;
		float fx = fromWorldX / CellWorldPx, fy = fromWorldY / CellWorldPx;
		float tx = toWorldX / CellWorldPx, ty = toWorldY / CellWorldPx;
		int cx = (int)MathF.Floor(fx), cy = (int)MathF.Floor(fy);
		int endX = (int)MathF.Floor(tx), endY = (int)MathF.Floor(ty);

		if (CanLatchMatterCell(world, cx, cy, out ushort startMat, viewAt)) {
			float ax = (cx + 0.5f) * CellWorldPx, ay = (cy + 0.5f) * CellWorldPx;
			float rDx = ax - fromWorldX, rDy = ay - fromWorldY;
			hit = new GrappleMatterHit(cx, cy, ax, ay, startMat, rDx * rDx + rDy * rDy);
			return true;
		}
		if (cx == endX && cy == endY)
			return false;

		float ddx = tx - fx, ddy = ty - fy;
		int stepX = Math.Sign(ddx), stepY = Math.Sign(ddy);
		float deltaX = stepX != 0 ? MathF.Abs(1f / ddx) : float.PositiveInfinity;
		float deltaY = stepY != 0 ? MathF.Abs(1f / ddy) : float.PositiveInfinity;
		float nextX = stepX > 0 ? (cx + 1 - fx) * deltaX : stepX < 0 ? (fx - cx) * deltaX : float.PositiveInfinity;
		float nextY = stepY > 0 ? (cy + 1 - fy) * deltaY : stepY < 0 ? (fy - cy) * deltaY : float.PositiveInfinity;

		int maxSteps = Math.Abs(endX - cx) + Math.Abs(endY - cy) + 2;
		for (int s = 0; s < maxSteps; s++) {
			if (nextX < nextY) {
				if (nextX > 1f) break;
				cx += stepX;
				nextX += deltaX;
			}
			else {
				if (nextY > 1f) break;
				cy += stepY;
				nextY += deltaY;
			}
			if (CanLatchMatterCell(world, cx, cy, out ushort mat, viewAt)) {
				float ax = (cx + 0.5f) * CellWorldPx, ay = (cy + 0.5f) * CellWorldPx;
				float rDx = ax - fromWorldX, rDy = ay - fromWorldY;
				hit = new GrappleMatterHit(cx, cy, ax, ay, mat, rDx * rDx + rDy * rDy);
				return true;
			}
			if (cx == endX && cy == endY)
				break;
		}
		return false;
	}

	// ---- Box2D rigid bodies (SP / Server / OwnerBodies) ----------------------------------------------------------------

	/// <summary>Live world-pixel pose of a Box2D rigid body.</summary>
	public static GrapplePose BodyPose(Body body)
	{
		Vector2 px = PhysicsWorld.ToPixels(body.GetPositionPrecise());
		return new GrapplePose(px.X * CellWorldPx, px.Y * CellWorldPx, body.GetAngle());
	}

	/// <summary>
	/// Tests whether the hook's flight segment or probe box hits any eligible dynamic or static rigid body in
	/// <paramref name="physics"/>.
	/// </summary>
	public static bool TryFindPhysicsBodyLatch(PhysicsWorld physics, float fromWorldX, float fromWorldY, float toWorldX, float toWorldY,
		Func<Body, bool> accept, out GrappleBodyHit hit)
	{
		hit = default;
		if (physics == null || physics.OwnedBodies.Count == 0 || accept == null ||
			!float.IsFinite(fromWorldX) || !float.IsFinite(fromWorldY) ||
			!float.IsFinite(toWorldX) || !float.IsFinite(toWorldY))
			return false;

		float dx = toWorldX - fromWorldX, dy = toWorldY - fromWorldY;
		float moveSq = dx * dx + dy * dy;
		bool sweep = moveSq > 1e-6f && moveSq <= MaxSweepWorldPx * MaxSweepWorldPx;
		float fromNoitaX = fromWorldX / CellWorldPx, fromNoitaY = fromWorldY / CellWorldPx;
		float toNoitaX = toWorldX / CellWorldPx, toNoitaY = toWorldY / CellWorldPx;

		// 1. If the sweep starts already inside a body fixture, Box2D's RayCast ignores that fixture — test start point first.
		if (sweep && TryFindBodyContainingPoint(physics, fromNoitaX, fromNoitaY, accept, out Body startBody)) {
			GrapplePose pose = BodyPose(startBody);
			var (lx, ly) = pose.ToLocalOffset(fromWorldX, fromWorldY);
			hit = new GrappleBodyHit(startBody, fromWorldX, fromWorldY, lx, ly, 0f, 0f, 0f);
			return true;
		}

		// 2. Continuous Box2D raycast along the flight step (includes dynamic AND static owned bodies).
		if (sweep && physics.RayCast(new Vector2(fromNoitaX, fromNoitaY), new Vector2(toNoitaX, toNoitaY), accept,
			out Body rayBody, out Vector2 rayAtNoita, out Vector2 rayNormal, includeStatic: true)) {
			float anchorNoitaX = rayAtNoita.X, anchorNoitaY = rayAtNoita.Y;
			// Slightly embed along -normal when the nudged point stays inside the body, preventing boundary rounding misses.
			float nLen = rayNormal.Length();
			if (nLen > 1e-4f) {
				float nx = rayNormal.X / nLen, ny = rayNormal.Y / nLen;
				float embeddedX = anchorNoitaX - nx * SurfaceEmbedNoitaPx;
				float embeddedY = anchorNoitaY - ny * SurfaceEmbedNoitaPx;
				if (BodyContainsNoitaPoint(rayBody, embeddedX, embeddedY)) {
					anchorNoitaX = embeddedX;
					anchorNoitaY = embeddedY;
				}
			}
			float ax = anchorNoitaX * CellWorldPx, ay = anchorNoitaY * CellWorldPx;
			GrapplePose pose = BodyPose(rayBody);
			if (pose.Valid) {
				var (lx, ly) = pose.ToLocalOffset(ax, ay);
				float rDx = ax - fromWorldX, rDy = ay - fromWorldY;
				hit = new GrappleBodyHit(rayBody, ax, ay, lx, ly, rayNormal.X, rayNormal.Y, rDx * rDx + rDy * rDy);
				return true;
			}
		}

		// 3. Probe box around endpoint (matching vanilla's 10×10 world-pixel probe box).
		var query = new AABB(
			PhysicsWorld.ToMetersPrecise(toNoitaX - ProbeNoitaPx, toNoitaY - ProbeNoitaPx),
			PhysicsWorld.ToMetersPrecise(toNoitaX + ProbeNoitaPx, toNoitaY + ProbeNoitaPx));

		Body bestBody = null;
		float bestWorldX = 0f, bestWorldY = 0f;
		float bestToSq = float.PositiveInfinity;

		physics.B2.QueryAABB(fixture => {
			Body candidate = fixture.Body;
			if (!physics.Owns(candidate) || !accept(candidate))
				return true;
			for (int i = 0; i < ProbeOffsetsNoita.Length; i++) {
				float sx = toNoitaX + ProbeOffsetsNoita[i].Ox, sy = toNoitaY + ProbeOffsetsNoita[i].Oy;
				float wx = sx * CellWorldPx, wy = sy * CellWorldPx;
				float ddx = wx - toWorldX, ddy = wy - toWorldY;
				float sq = ddx * ddx + ddy * ddy;
				if (sq >= bestToSq)
					continue;
				if (fixture.TestPoint(PhysicsWorld.ToMetersPrecise(sx, sy))) {
					bestToSq = sq;
					bestBody = candidate;
					bestWorldX = wx;
					bestWorldY = wy;
					if (sq == 0f)
						return false;
				}
			}
			return true;
		}, query);

		if (bestBody == null)
			return false;
		GrapplePose bestPose = BodyPose(bestBody);
		if (!bestPose.Valid)
			return false;
		var (localX, localY) = bestPose.ToLocalOffset(bestWorldX, bestWorldY);
		float refX = sweep ? fromWorldX : toWorldX;
		float refY = sweep ? fromWorldY : toWorldY;
		float fDx = bestWorldX - refX, fDy = bestWorldY - refY;
		hit = new GrappleBodyHit(bestBody, bestWorldX, bestWorldY, localX, localY, 0f, 0f, fDx * fDx + fDy * fDy);
		return true;
	}

	/// <summary>
	/// Updates the world position of a hook anchored to <paramref name="body"/> at local offset
	/// (<paramref name="localX"/>, <paramref name="localY"/>). Returns false when the body is gone, ineligible,
	/// has non-finite pose, or its anchored fixtures/pixels were cut away.
	/// </summary>
	public static bool TryFollowPhysicsBody(PhysicsWorld physics, Body body, float localX, float localY,
		Func<Body, bool> accept, out float worldX, out float worldY,
		Func<Body, float, float, bool> hasIntactMaskAt = null)
	{
		worldX = worldY = 0f;
		if (physics == null || !physics.Owns(body) || !accept(body) || body.GetFixtureList() == null ||
			!float.IsFinite(localX) || !float.IsFinite(localY))
			return false;

		GrapplePose pose = BodyPose(body);
		if (!pose.Valid)
			return false;
		(worldX, worldY) = pose.ToWorldPoint(localX, localY);
		if (!float.IsFinite(worldX) || !float.IsFinite(worldY))
			return false;

		float noitaX = worldX / CellWorldPx, noitaY = worldY / CellWorldPx;
		if (hasIntactMaskAt != null)
			return hasIntactMaskAt(body, noitaX, noitaY);
		return HasFixtureNearNoitaPoint(body, noitaX, noitaY, BodyHoldRadiusNoitaPx);
	}

	/// <summary>Whether any fixture of <paramref name="body"/> contains or lies within <paramref name="radiusNoitaPx"/> of the point.</summary>
	public static bool HasFixtureNearNoitaPoint(Body body, float noitaX, float noitaY, float radiusNoitaPx = BodyHoldRadiusNoitaPx)
	{
		if (body == null)
			return false;
		if (BodyContainsNoitaPoint(body, noitaX, noitaY))
			return true;
		if (radiusNoitaPx <= 0f)
			return false;
		return BodyContainsNoitaPoint(body, noitaX + radiusNoitaPx, noitaY) ||
			BodyContainsNoitaPoint(body, noitaX - radiusNoitaPx, noitaY) ||
			BodyContainsNoitaPoint(body, noitaX, noitaY + radiusNoitaPx) ||
			BodyContainsNoitaPoint(body, noitaX, noitaY - radiusNoitaPx);
	}

	/// <summary>Whether an image pixel mask at (<paramref name="pivotX"/>, <paramref name="pivotY"/>) has an intact opaque pixel near the world-pixel point.</summary>
	public static bool HasMaskPixelNear(bool[,] mask, float pivotX, float pivotY, GrapplePose pose, float worldX, float worldY,
		float radiusNoitaPx = BodyHoldRadiusNoitaPx)
	{
		if (mask == null || !pose.Valid)
			return false;
		int w = mask.GetLength(0), h = mask.GetLength(1);
		var (localX, localY) = pose.ToLocalOffset(worldX, worldY);
		float fx = localX / CellWorldPx + pivotX;
		float fy = localY / CellWorldPx + pivotY;
		int x0 = Math.Max(0, (int)MathF.Floor(fx - radiusNoitaPx));
		int x1 = Math.Min(w - 1, (int)MathF.Floor(fx + radiusNoitaPx));
		int y0 = Math.Max(0, (int)MathF.Floor(fy - radiusNoitaPx));
		int y1 = Math.Min(h - 1, (int)MathF.Floor(fy + radiusNoitaPx));
		for (int y = y0; y <= y1; y++)
			for (int x = x0; x <= x1; x++)
				if (mask[x, y])
					return true;
		return false;
	}

	private static bool TryFindBodyContainingPoint(PhysicsWorld physics, float noitaX, float noitaY, Func<Body, bool> accept, out Body found)
	{
		found = null;
		var p = PhysicsWorld.ToMetersPrecise(noitaX, noitaY);
		var query = new AABB(
			PhysicsWorld.ToMetersPrecise(noitaX - 0.5f, noitaY - 0.5f),
			PhysicsWorld.ToMetersPrecise(noitaX + 0.5f, noitaY + 0.5f));
		Body hitBody = null;
		physics.B2.QueryAABB(fixture => {
			Body candidate = fixture.Body;
			if (!physics.Owns(candidate) || !accept(candidate))
				return true;
			if (fixture.TestPoint(p)) {
				hitBody = candidate;
				return false;
			}
			return true;
		}, query);
		found = hitBody;
		return found != null;
	}

	private static bool BodyContainsNoitaPoint(Body body, float noitaX, float noitaY)
	{
		var p = PhysicsWorld.ToMetersPrecise(noitaX, noitaY);
		for (Fixture f = body.GetFixtureList(); f != null; f = f.GetNext())
			if (f.TestPoint(p))
				return true;
		return false;
	}

	// ---- Replicated DrawPart rigid bodies (MP Client EntityReplica) ----------------------------------------------------

	/// <summary>
	/// Tests a single replicated rigid-body <see cref="DrawPart"/> against the hook's flight segment and probe box,
	/// using exact rotated image-pixel occupancy from <paramref name="opaque"/>.
	/// </summary>
	public static bool TryFindDrawPartLatch(in DrawPart part, Func<int, int, bool> opaque,
		float fromWorldX, float fromWorldY, float toWorldX, float toWorldY, out GrapplePartHit hit)
	{
		hit = default;
		if (opaque == null || part.Width == 0 || part.Height == 0 ||
			MathF.Abs(part.ScaleX) < 1e-4f || MathF.Abs(part.ScaleY) < 1e-4f)
			return false;

		var pose = new GrapplePose(part.X, part.Y, part.Rotation);
		if (!pose.Valid)
			return false;

		float reach = (part.Width + MathF.Abs(part.OriginX)) * MathF.Abs(part.ScaleX) +
			(part.Height + MathF.Abs(part.OriginY)) * MathF.Abs(part.ScaleY) + ProbeHalfWorldPx;
		float minX = MathF.Min(fromWorldX, toWorldX) - reach, maxX = MathF.Max(fromWorldX, toWorldX) + reach;
		float minY = MathF.Min(fromWorldY, toWorldY) - reach, maxY = MathF.Max(fromWorldY, toWorldY) + reach;
		if (part.X < minX || part.X > maxX || part.Y < minY || part.Y > maxY)
			return false;

		float dx = toWorldX - fromWorldX, dy = toWorldY - fromWorldY;
		float moveSq = dx * dx + dy * dy;
		bool sweep = moveSq > 1e-6f && moveSq <= MaxSweepWorldPx * MaxSweepWorldPx;

		if (sweep) {
			var (l0x, l0y) = pose.ToLocalOffset(fromWorldX, fromWorldY);
			var (l1x, l1y) = pose.ToLocalOffset(toWorldX, toWorldY);
			float ix0 = l0x / part.ScaleX + part.OriginX, iy0 = l0y / part.ScaleY + part.OriginY;
			float ix1 = l1x / part.ScaleX + part.OriginX, iy1 = l1y / part.ScaleY + part.OriginY;
			if (TrySweepImagePixels(part, pose, opaque, ix0, iy0, ix1, iy1, fromWorldX, fromWorldY, out hit))
				return true;
		}

		// Probe the rotated 10×10 world-pixel box around (toWorldX, toWorldY) in image-pixel space.
		var (clx, cly) = pose.ToLocalOffset(toWorldX, toWorldY);
		float cix = clx / part.ScaleX + part.OriginX;
		float ciy = cly / part.ScaleY + part.OriginY;
		float rx = MathF.Ceiling((ProbeHalfWorldPx * 1.42f) / MathF.Abs(part.ScaleX));
		float ry = MathF.Ceiling((ProbeHalfWorldPx * 1.42f) / MathF.Abs(part.ScaleY));
		int x0 = Math.Max(0, (int)MathF.Floor(cix - rx));
		int x1 = Math.Min(part.Width - 1, (int)MathF.Floor(cix + rx));
		int y0 = Math.Max(0, (int)MathF.Floor(ciy - ry));
		int y1 = Math.Min(part.Height - 1, (int)MathF.Floor(ciy + ry));
		if (x0 > x1 || y0 > y1)
			return false;

		float refX = sweep ? fromWorldX : toWorldX;
		float refY = sweep ? fromWorldY : toWorldY;
		bool found = false;
		float bestToSq = float.PositiveInfinity;
		float halfScaleX = MathF.Abs(part.ScaleX) * 0.5f, halfScaleY = MathF.Abs(part.ScaleY) * 0.5f;
		float maxProbeX = ProbeHalfWorldPx + halfScaleX, maxProbeY = ProbeHalfWorldPx + halfScaleY;
		for (int py = y0; py <= y1; py++) {
			for (int px = x0; px <= x1; px++) {
				if (!opaque(px, py))
					continue;
				float localX = (px + 0.5f - part.OriginX) * part.ScaleX;
				float localY = (py + 0.5f - part.OriginY) * part.ScaleY;
				var (wx, wy) = pose.ToWorldPoint(localX, localY);
				float adx = wx - toWorldX, ady = wy - toWorldY;
				if (MathF.Abs(adx) > maxProbeX || MathF.Abs(ady) > maxProbeY)
					continue;
				float toSq = adx * adx + ady * ady;
				if (toSq < bestToSq) {
					bestToSq = toSq;
					float rdx = wx - refX, rdy = wy - refY;
					hit = new GrapplePartHit(wx, wy, localX, localY, rdx * rdx + rdy * rdy);
					found = true;
				}
			}
		}
		return found;
	}

	private static bool TrySweepImagePixels(in DrawPart part, GrapplePose pose, Func<int, int, bool> opaque,
		float fx, float fy, float tx, float ty, float fromWorldX, float fromWorldY, out GrapplePartHit hit)
	{
		hit = default;
		int cx = (int)MathF.Floor(fx), cy = (int)MathF.Floor(fy);
		int endX = (int)MathF.Floor(tx), endY = (int)MathF.Floor(ty);
		int w = part.Width, h = part.Height;
		float originX = part.OriginX, originY = part.OriginY, scaleX = part.ScaleX, scaleY = part.ScaleY;

		if (Check(cx, cy, out hit))
			return true;
		if (cx == endX && cy == endY)
			return false;

		float ddx = tx - fx, ddy = ty - fy;
		int stepX = Math.Sign(ddx), stepY = Math.Sign(ddy);
		float deltaX = stepX != 0 ? MathF.Abs(1f / ddx) : float.PositiveInfinity;
		float deltaY = stepY != 0 ? MathF.Abs(1f / ddy) : float.PositiveInfinity;
		float nextX = stepX > 0 ? (cx + 1 - fx) * deltaX : stepX < 0 ? (fx - cx) * deltaX : float.PositiveInfinity;
		float nextY = stepY > 0 ? (cy + 1 - fy) * deltaY : stepY < 0 ? (fy - cy) * deltaY : float.PositiveInfinity;

		int maxSteps = Math.Abs(endX - cx) + Math.Abs(endY - cy) + 2;
		for (int s = 0; s < maxSteps; s++) {
			if (nextX < nextY) {
				if (nextX > 1f) break;
				cx += stepX;
				nextX += deltaX;
			}
			else {
				if (nextY > 1f) break;
				cy += stepY;
				nextY += deltaY;
			}
			if (Check(cx, cy, out hit))
				return true;
			if (cx == endX && cy == endY)
				break;
		}
		return false;

		bool Check(int ix, int iy, out GrapplePartHit found)
		{
			found = default;
			if ((uint)ix >= (uint)w || (uint)iy >= (uint)h || !opaque(ix, iy))
				return false;
			float localX = (ix + 0.5f - originX) * scaleX;
			float localY = (iy + 0.5f - originY) * scaleY;
			var (wx, wy) = pose.ToWorldPoint(localX, localY);
			float rdx = wx - fromWorldX, rdy = wy - fromWorldY;
			found = new GrapplePartHit(wx, wy, localX, localY, rdx * rdx + rdy * rdy);
			return true;
		}
	}

	/// <summary>
	/// Follows a replicated rigid-body <see cref="DrawPart"/> at (<paramref name="localX"/>, <paramref name="localY"/>)
	/// and verifies that opaque image pixels remain at the anchor point.
	/// </summary>
	public static bool TryFollowDrawPart(in DrawPart part, Func<int, int, bool> opaque, float localX, float localY,
		out float worldX, out float worldY)
	{
		worldX = worldY = 0f;
		if (opaque == null || part.Width == 0 || part.Height == 0 ||
			MathF.Abs(part.ScaleX) < 1e-4f || MathF.Abs(part.ScaleY) < 1e-4f ||
			!float.IsFinite(localX) || !float.IsFinite(localY))
			return false;

		var pose = new GrapplePose(part.X, part.Y, part.Rotation);
		if (!pose.Valid)
			return false;
		(worldX, worldY) = pose.ToWorldPoint(localX, localY);
		if (!float.IsFinite(worldX) || !float.IsFinite(worldY))
			return false;

		float fx = localX / part.ScaleX + part.OriginX;
		float fy = localY / part.ScaleY + part.OriginY;
		int x0 = Math.Max(0, (int)MathF.Floor(fx - BodyHoldRadiusNoitaPx));
		int x1 = Math.Min(part.Width - 1, (int)MathF.Floor(fx + BodyHoldRadiusNoitaPx));
		int y0 = Math.Max(0, (int)MathF.Floor(fy - BodyHoldRadiusNoitaPx));
		int y1 = Math.Min(part.Height - 1, (int)MathF.Floor(fy + BodyHoldRadiusNoitaPx));
		for (int y = y0; y <= y1; y++)
			for (int x = x0; x <= x1; x++)
				if (opaque(x, y))
					return true;
		return false;
	}

	// ---- Bounded reaction impulses (Box2D N·s) -------------------------------------------------------------------------

	/// <summary>
	/// Computes a small, bounded impact impulse (Box2D N·s) when a grappling hook strikes a dynamic rigid body.
	/// Returns zero for non-positive/non-finite mass or zero velocity.
	/// </summary>
	public static (float Ix, float Iy) ComputeImpactImpulse(float hookVelWorldX, float hookVelWorldY, float bodyMass)
	{
		if (!float.IsFinite(bodyMass) || bodyMass <= 0f ||
			!float.IsFinite(hookVelWorldX) || !float.IsFinite(hookVelWorldY))
			return (0f, 0f);
		float speedWorld = MathF.Sqrt(hookVelWorldX * hookVelWorldX + hookVelWorldY * hookVelWorldY);
		if (speedWorld < 1e-4f)
			return (0f, 0f);
		// Convert world px/frame -> Noita m/s: (speedWorld / 4) * 60 / 10 = speedWorld * 1.5
		float speedMeters = speedWorld * (WorldScale.TicksPerSecondF / (CellWorldPx * PhysicsWorld.PxPerMeter));
		float deltaV = MathF.Min(speedMeters * 0.05f, MaxImpactDeltaVMeters);
		float effectiveMass = MathF.Min(bodyMass, 1.2f);
		float scale = deltaV * effectiveMass / speedWorld;
		return (hookVelWorldX * scale, hookVelWorldY * scale);
	}

	/// <summary>
	/// Computes a gentle, speed-capped per-tick reaction impulse (Box2D N·s) tugging a dynamic rigid body
	/// toward the grappled player without causing instability, NaN, or lethal kinetic self-hits.
	/// </summary>
	public static (float Ix, float Iy) ComputeTugImpulse(
		float anchorWorldX, float anchorWorldY,
		float playerWorldX, float playerWorldY,
		float bodyVelMetersX, float bodyVelMetersY,
		float bodyMass)
	{
		if (!float.IsFinite(bodyMass) || bodyMass <= 0f ||
			!float.IsFinite(anchorWorldX) || !float.IsFinite(anchorWorldY) ||
			!float.IsFinite(playerWorldX) || !float.IsFinite(playerWorldY) ||
			!float.IsFinite(bodyVelMetersX) || !float.IsFinite(bodyVelMetersY))
			return (0f, 0f);

		float dx = playerWorldX - anchorWorldX, dy = playerWorldY - anchorWorldY;
		float distSq = dx * dx + dy * dy;
		if (distSq <= MinTugDistanceWorldPx * MinTugDistanceWorldPx)
			return (0f, 0f);

		float dist = MathF.Sqrt(distSq);
		float dirX = dx / dist, dirY = dy / dist;
		float along = bodyVelMetersX * dirX + bodyVelMetersY * dirY;
		if (along >= MaxTugSpeedMeters)
			return (0f, 0f);

		float deficit = MaxTugSpeedMeters - MathF.Max(0f, along);
		float deltaV = MathF.Min(0.12f, deficit * 0.25f);
		float effectiveMass = MathF.Min(bodyMass, 1.5f);
		float mag = deltaV * effectiveMass;
		return (dirX * mag, dirY * mag);
	}
}
