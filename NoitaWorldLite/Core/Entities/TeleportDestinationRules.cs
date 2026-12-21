using System;
using System.Numerics;

namespace NoitaWorld.Core.Entities;

/// <summary>
/// Pure destination and playable-bounds rules for teleport bolts (<c>TeleportProjectileComponent</c>)
/// and host actor position relays.
/// </summary>
public static class TeleportDestinationRules
{
	/// <summary>Noita player origin sits 2.1 Noita px above the bottom of its collision box (player_base.xml).</summary>
	public const float FeetBelowOriginNoita = 2.1f;

	/// <summary>Playable Terraria tile margin kept clear of the outer unloaded world border.</summary>
	public const int PlayableBorderTiles = 42;

	/// <summary>Maximum backoff steps along the reverse flight ray.</summary>
	public const int BackoffSteps = 40;

	/// <summary>Step size (world px) for each backoff iteration.</summary>
	public const float BackoffStepWorldPixels = 4f;

	/// <summary>Minimum wall standoff in Noita px.</summary>
	public const float MinWallDistanceNoita = 4f;

	/// <summary>Default wall standoff in Noita px when the component omits min_distance_from_wall.</summary>
	public const float DefaultWallDistanceNoita = 16f;

	/// <summary>
	/// Tiny non-zero vertical velocity used when resetting shooter Y velocity in mid-air so Terraria's next-frame
	/// <c>velocity.Y == 0f</c> ground check does not falsely refill wings, rocket boots, mounts, or extra jumps.
	/// </summary>
	public const float AirborneResetYVelocity = 1e-05f;

	/// <summary>
	/// Computes the post-teleport vertical velocity for <c>reset_shooter_y_vel</c>: exact <c>0f</c> when standing on
	/// ground, or a tiny gravity-signed velocity (<see cref="AirborneResetYVelocity"/>) when airborne.
	/// </summary>
	public static float ResetYVelocity(bool grounded, float gravDir) =>
		grounded ? 0f : AirborneResetYVelocity * (gravDir < 0f ? -1f : 1f);

	/// <summary>Vertical push-outs tried at each candidate spot, nearest first (world px).</summary>
	private static readonly int[] VerticalPushes = [0, -4, 4, -8, 8, -12, 12, -16, 16, -20, 20, -24, 24];

	// Lateral nudges stay strictly within one Terraria tile (16 world px), so a positive-width body on one side of a
	// 1-tile wall can never jump cleanly across to the far side while still escaping vertical shaft / grazing walls.
	private static readonly int[] HorizontalNudgesPositiveFirst = [4, -4, 8, -8, 12, -12, 16, -16];
	private static readonly int[] HorizontalNudgesNegativeFirst = [-4, 4, -8, 8, -12, 12, -16, 16];
	private static readonly int[] HorizontalNudgesPositiveOnly = [4, 8, 12, 16];
	private static readonly int[] HorizontalNudgesNegativeOnly = [-4, -8, -12, -16];

	/// <summary>Returns whether a body top-left fits inside the playable world bounds.</summary>
	public static bool IsWithinPlayableBounds(Vector2 topLeft, int width, int height, int worldTilesX, int worldTilesY)
	{
		if (!float.IsFinite(topLeft.X) || !float.IsFinite(topLeft.Y) || width <= 0 || height <= 0 ||
			worldTilesX <= 0 || worldTilesY <= 0)
			return false;
		GetPlayableBounds(width, height, worldTilesX, worldTilesY, out float minX, out float minY, out float maxX, out float maxY);
		return maxX >= minX && maxY >= minY && topLeft.X >= minX && topLeft.X <= maxX && topLeft.Y >= minY && topLeft.Y <= maxY;
	}

	/// <summary>Clamps a body top-left position into the playable world bounds.</summary>
	public static Vector2 ClampTopLeft(Vector2 topLeft, int width, int height, int worldTilesX, int worldTilesY)
	{
		if (width <= 0 || height <= 0 || worldTilesX <= 0 || worldTilesY <= 0)
			return topLeft;
		GetPlayableBounds(width, height, worldTilesX, worldTilesY, out float minX, out float minY, out float maxX, out float maxY);
		float x = maxX < minX ? minX : Math.Clamp(float.IsFinite(topLeft.X) ? topLeft.X : minX, minX, maxX);
		float y = maxY < minY ? minY : Math.Clamp(float.IsFinite(topLeft.Y) ? topLeft.Y : minY, minY, maxY);
		return new Vector2(x, y);
	}

	/// <summary>Clamps a body center position so its full hitbox remains inside the playable world bounds.</summary>
	public static Vector2 ClampCenter(Vector2 center, int width, int height, int worldTilesX, int worldTilesY)
	{
		if (width <= 0 || height <= 0 || worldTilesX <= 0 || worldTilesY <= 0)
			return center;
		float halfW = width * 0.5f;
		float halfH = height * 0.5f;
		Vector2 topLeft = ClampTopLeft(new Vector2(center.X - halfW, center.Y - halfH), width, height, worldTilesX, worldTilesY);
		return new Vector2(topLeft.X + halfW, topLeft.Y + halfH);
	}

	/// <summary>
	/// Resolves the unit backoff direction from the projectile's live velocity, falling back to its last non-zero
	/// flight velocity (e.g. after a terrain impact zeroed VelocityComponent before death). Returns false for
	/// genuinely stationary projectiles such as Return (<c>TELEPORT_PROJECTILE_STATIC</c>).
	/// </summary>
	public static bool TryResolveBackoffDirection(Vector2 currentVelocity, Vector2 lastVelocity, out Vector2 backoffDirection)
	{
		if (TryInvertUnit(currentVelocity, out backoffDirection))
			return true;
		if (TryInvertUnit(lastVelocity, out backoffDirection))
			return true;
		backoffDirection = default;
		return false;
	}

	/// <summary>
	/// Finds a valid, playable-bounds, non-solid top-left landing position for a teleport bolt's shooter.
	/// </summary>
	public static Vector2? TryFindDestination(
		Vector2 targetWorld,
		Vector2 currentVelocity,
		Vector2 lastVelocity,
		float minDistanceFromWallNoita,
		int width,
		int height,
		int worldTilesX,
		int worldTilesY,
		Func<float, float, bool> isSolid)
	{
		if (isSolid == null || !float.IsFinite(targetWorld.X) || !float.IsFinite(targetWorld.Y) ||
			width <= 0 || height <= 0 || worldTilesX <= 0 || worldTilesY <= 0)
			return null;

		float halfWidth = width * 0.5f;
		float feetOffsetY = FeetBelowOriginNoita * WorldScale.WorldPixelsPerNoitaPixel - height;

		bool TryVerticalColumn(float spotX, float spotY, out Vector2 found)
		{
			float left = spotX - halfWidth;
			float baseTop = spotY + feetOffsetY;
			for (int i = 0; i < VerticalPushes.Length; i++) {
				var candidate = new Vector2(left, baseTop + VerticalPushes[i]);
				if (IsWithinPlayableBounds(candidate, width, height, worldTilesX, worldTilesY) &&
					!isSolid(candidate.X, candidate.Y)) {
					found = candidate;
					return true;
				}
			}
			found = default;
			return false;
		}

		if (TryResolveBackoffDirection(currentVelocity, lastVelocity, out Vector2 back)) {
			float wallNoita = float.IsFinite(minDistanceFromWallNoita)
				? MathF.Max(MinWallDistanceNoita, minDistanceFromWallNoita)
				: DefaultWallDistanceNoita;
			float wallWorld = wallNoita * WorldScale.WorldPixelsPerNoitaPixel;
			Vector2 start = targetWorld + back * wallWorld;

			// Pass 1: reverse flight-line backoff (preserves open-air landing and backs cleanly off walls/ceilings).
			for (int k = 0; k < BackoffSteps; k++) {
				Vector2 spot = start + back * (k * BackoffStepWorldPixels);
				if (TryVerticalColumn(spot.X, spot.Y, out Vector2 found))
					return found;
			}

			// Pass 2: non-tunneling lateral nudges (<= 1 tile) for near-vertical wall-grazing shaft shots,
			// keeping outer k so the landing stays as close to the impact point as possible.
			int[] nudges = back.X >= 0.5f ? HorizontalNudgesPositiveOnly
				: back.X <= -0.5f ? HorizontalNudgesNegativeOnly
				: back.X > 0f ? HorizontalNudgesPositiveFirst
				: HorizontalNudgesNegativeFirst;
			for (int k = 0; k < BackoffSteps; k++) {
				Vector2 spot = start + back * (k * BackoffStepWorldPixels);
				for (int j = 0; j < nudges.Length; j++) {
					if (TryVerticalColumn(spot.X + nudges[j], spot.Y, out Vector2 found))
						return found;
				}
			}
			return null;
		}

		// Stationary bolts (e.g. Return / TELEPORT_PROJECTILE_STATIC): test exact anchor first so low ceilings
		// stay valid, then small non-tunneling horizontal clearance, then upward escape if buried.
		if (TryVerticalColumn(targetWorld.X, targetWorld.Y, out Vector2 inPlace))
			return inPlace;
		for (int j = 0; j < HorizontalNudgesNegativeFirst.Length; j++) {
			if (TryVerticalColumn(targetWorld.X + HorizontalNudgesNegativeFirst[j], targetWorld.Y, out Vector2 local))
				return local;
		}
		for (int k = 1; k <= BackoffSteps; k++) {
			if (TryVerticalColumn(targetWorld.X, targetWorld.Y - k * BackoffStepWorldPixels, out Vector2 above))
				return above;
		}
		return null;
	}

	private static bool TryInvertUnit(Vector2 velocity, out Vector2 unit)
	{
		if (float.IsFinite(velocity.X) && float.IsFinite(velocity.Y)) {
			float lengthSquared = velocity.LengthSquared();
			if (lengthSquared > 1e-8f && float.IsFinite(lengthSquared)) {
				float inv = -1f / MathF.Sqrt(lengthSquared);
				unit = new Vector2(velocity.X * inv, velocity.Y * inv);
				return true;
			}
		}
		unit = default;
		return false;
	}

	private static void GetPlayableBounds(int width, int height, int worldTilesX, int worldTilesY,
		out float minX, out float minY, out float maxX, out float maxY)
	{
		float worldWidth = worldTilesX * (float)WorldScale.TileWorldPixels;
		float worldHeight = worldTilesY * (float)WorldScale.TileWorldPixels;
		float borderX = worldTilesX > PlayableBorderTiles * 2 ? PlayableBorderTiles * (float)WorldScale.TileWorldPixels : 0f;
		float borderY = worldTilesY > PlayableBorderTiles * 2 ? PlayableBorderTiles * (float)WorldScale.TileWorldPixels : 0f;
		minX = borderX;
		minY = borderY;
		maxX = worldWidth - borderX - width;
		maxY = worldHeight - borderY - height;
	}
}
