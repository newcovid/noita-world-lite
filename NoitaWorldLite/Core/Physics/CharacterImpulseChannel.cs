using System;
using System.Numerics;

namespace NoitaWorld.Core.Physics;

/// <summary>
/// Isolated per-player external Noita impulse channel and homologous host velocity guards. Applies Noita's per-tick
/// character velocity damping and deterministic saturation caps exclusively to velocity contributed by Noita
/// recoil, hooks, black holes, force scripts, and direct <c>CharacterDataComponent.mVelocity</c> writes so native
/// Terraria and modded movement remain undisturbed.
/// </summary>
public static class CharacterImpulseChannel
{
	// Noita character velocity retention per 60 Hz tick: ground/non-flying retains 0.85, airborne flying retains 0.90.
	public const float GroundRetain = 0.85f;
	public const float AirFlyingRetain = 0.90f;
	public const float VerticalRetain = 0.85f;
	public const float DecayEpsilon = 0.05f;

	// Deterministic recoil and saturation bounds in Terraria world px/tick (1 px/tick = 15 Noita px/s).
	// Preserves fast recoil flight and single-shot HOOK launches (800 Noita px/s = 53.33 px/tick) while
	// staying strictly inside CooperativeMovement.SpeedLimit (96 px/tick) and host collision sweep limits.
	public const float MaxSingleShotRecoilNoita = 900f;
	public const float MaxHorizontalSpeed = 56f;
	public const float MaxUpwardSpeed = 32f;
	public const float MaxDownwardSpeed = 56f;
	public const float MaxCombinedSpeed = 60f;
	public const float MaxAbsoluteSetSpeed = 56f;

	// Safety velocity caps for Noita force/attractor writes to host NPCs and dropped items (world px/tick).
	public const float MaxNpcSpeed = 40f;
	public const float MaxItemSpeed = 32f;

	/// <summary>
	/// Deterministic per-cast recoil impulse in world px/tick, computed solely from aim direction and
	/// <c>recoil_knockback</c> (Noita px/s) so client prediction and dedicated-server authority always agree.
	/// </summary>
	public static Vector2 RecoilImpulse(Vector2 direction, float recoilNoita)
	{
		if (!float.IsFinite(recoilNoita) || recoilNoita <= 0f || !IsFinite(direction))
			return Vector2.Zero;
		float lenSq = direction.LengthSquared();
		if (!(lenSq > 0f) || !float.IsFinite(lenSq))
			return Vector2.Zero;
		Vector2 unit = MathF.Abs(lenSq - 1f) <= 1e-4f ? direction : direction / MathF.Sqrt(lenSq);
		float clamped = MathF.Min(recoilNoita, MaxSingleShotRecoilNoita);
		return -unit * (clamped * WorldScale.WorldPixelsPerNoitaPixel * WorldScale.FixedDeltaSeconds);
	}

	/// <summary>
	/// Keeps the tracked Noita impulse component bounded by the host's current velocity on each axis
	/// after host collisions, reversals, teleports, or authoritative corrections.
	/// </summary>
	public static void Reconcile(ref Vector2 tracked, Vector2 hostVelocity)
	{
		if (!IsFinite(tracked)) tracked = Vector2.Zero;
		if (!IsFinite(hostVelocity)) {
			tracked = Vector2.Zero;
			return;
		}
		tracked.X = ReconcileAxis(tracked.X, hostVelocity.X);
		tracked.Y = ReconcileAxis(tracked.Y, hostVelocity.Y);
	}

	/// <summary>
	/// Advances one 60 Hz damping step on the tracked Noita impulse channel. When no Noita impulse is active
	/// (<paramref name="tracked"/> is zero), returns immediately without modifying <paramref name="hostVelocity"/>.
	/// </summary>
	public static void StepDecay(ref Vector2 tracked, ref Vector2 hostVelocity, bool airborneFlying)
	{
		if (tracked == Vector2.Zero)
			return;
		if (!IsFinite(hostVelocity)) {
			tracked = Vector2.Zero;
			return;
		}
		Reconcile(ref tracked, hostVelocity);
		if (tracked == Vector2.Zero)
			return;

		float retainX = airborneFlying ? AirFlyingRetain : GroundRetain;
		float nextX = tracked.X * retainX;
		float nextY = tracked.Y * VerticalRetain;
		if (MathF.Abs(nextX) < DecayEpsilon) nextX = 0f;
		if (MathF.Abs(nextY) < DecayEpsilon) nextY = 0f;

		hostVelocity.X += nextX - tracked.X;
		hostVelocity.Y += nextY - tracked.Y;
		tracked = new Vector2(nextX, nextY);
	}

	/// <summary>
	/// Injects a bounded Noita impulse into <paramref name="hostVelocity"/> and records the applied delta in
	/// <paramref name="tracked"/>. Never decelerates pre-existing higher host/mod speeds and never distorts
	/// orthogonal velocity axes (e.g., Portal Gun terminal fall speed during horizontal recoil).
	/// </summary>
	public static Vector2 ApplyImpulse(ref Vector2 tracked, ref Vector2 hostVelocity, Vector2 delta, float gravDir = 1f)
	{
		if (!IsFinite(delta) || delta == Vector2.Zero)
			return Vector2.Zero;
		if (!IsFinite(hostVelocity)) {
			hostVelocity = Vector2.Zero;
			tracked = Vector2.Zero;
		}
		Reconcile(ref tracked, hostVelocity);

		float maxNegY = gravDir >= 0f ? MaxUpwardSpeed : MaxDownwardSpeed;
		float maxPosY = gravDir >= 0f ? MaxDownwardSpeed : MaxUpwardSpeed;
		Vector2 perAxis = new(
			ClampAxisImpulse(hostVelocity.X, delta.X, MaxHorizontalSpeed, MaxHorizontalSpeed),
			ClampAxisImpulse(hostVelocity.Y, delta.Y, maxNegY, maxPosY));

		Vector2 applied = ClampCombinedImpulse(hostVelocity, perAxis, MaxCombinedSpeed);
		if (applied == Vector2.Zero)
			return Vector2.Zero;

		hostVelocity += applied;
		tracked += applied;
		Reconcile(ref tracked, hostVelocity);
		return applied;
	}

	/// <summary>
	/// Applies a bounded absolute velocity write from a Noita script (such as <c>hook.lua</c> or
	/// <c>CharacterDataComponent.mVelocity</c>), routing the resulting motion into the damped channel.
	/// </summary>
	public static Vector2 SetAbsoluteVelocity(ref Vector2 tracked, ref Vector2 hostVelocity, Vector2 target)
	{
		if (!IsFinite(target))
			return IsFinite(hostVelocity) ? hostVelocity : Vector2.Zero;
		Vector2 clamped = ClampMagnitude(target, MaxAbsoluteSetSpeed);
		hostVelocity = clamped;
		tracked = clamped;
		return clamped;
	}

	/// <summary>
	/// Bounded underwater movement step for <c>BREATH_UNDERWATER</c> (the native pass buoyancy and drag). Preserves
	/// normal swimming responsiveness and 12-frame buoyancy envelopes while damping velocities above the swim envelope
	/// instead of amplifying them exponentially.
	/// </summary>
	public static Vector2 StepWaterBreathing(
		Vector2 velocity,
		float hostGravity,
		float nativeGravityMagnitude,
		float riseSpeedWorld,
		float maxSwimHorizontalSpeed,
		float maxSwimDownSpeed,
		float gravDir,
		bool up,
		bool down,
		bool movingHorizontally,
		int inputDirX,
		bool hasActiveNoitaHorizontalImpulse)
	{
		if (!IsFinite(velocity)) velocity = Vector2.Zero;
		float signG = gravDir < 0f ? -1f : 1f;
		const float dragBoost = 1.01f;
		const float excessDamp = 0.90f;

		float vx = velocity.X;
		float maxX = MathF.Max(maxSwimHorizontalSpeed, 4f);
		if (!hasActiveNoitaHorizontalImpulse) {
			if (MathF.Abs(vx) > maxX) {
				vx *= excessDamp;
				if (MathF.Abs(vx) < maxX)
					vx = MathF.CopySign(maxX, vx);
			}
			else if (movingHorizontally && inputDirX != 0 && MathF.Sign(vx) == inputDirX) {
				vx = Math.Clamp(vx * (dragBoost * dragBoost), -maxX, maxX);
			}
		}

		float vy = velocity.Y - hostGravity * signG;
		float lift = MathF.Abs(riseSpeedWorld);
		if (up)
			vy += (-lift * signG - vy) * 0.25f;

		float buoyancy = down ? 0.14f : up ? 0.18f : 0.72f;
		float nextVy = vy + (1f - buoyancy) * MathF.Abs(nativeGravityMagnitude) * signG;
		float aligned = nextVy * signG;
		float maxUp = MathF.Max(lift * 1.15f, 4f);
		float maxDown = MathF.Max(maxSwimDownSpeed, 4f);

		if (aligned > maxDown)
			aligned = MathF.Max(maxDown, aligned * excessDamp);
		else if (aligned < -maxUp)
			aligned = MathF.Min(-maxUp, aligned * excessDamp);
		else
			aligned = Math.Clamp(aligned * dragBoost, -maxUp, maxDown);

		return new Vector2(vx, aligned * signG);
	}

	public static Vector2 ClampNpcVelocity(Vector2 current, Vector2 target)
	{
		if (!IsFinite(target))
			return IsFinite(current) ? current : Vector2.Zero;
		return ClampMagnitude(target, MaxNpcSpeed);
	}

	/// <summary>
	/// Resolves Terraria's <c>Player.maxFallSpeed</c> when an active downward Noita impulse is present,
	/// raising the host terminal-fall ceiling additively up to <see cref="MaxDownwardSpeed"/> and applying
	/// 3x pre-compensation when passive <c>Player.slowFall</c> division would otherwise truncate the impulse.
	/// </summary>
	public static float ResolveMaxFallSpeed(
		float currentMaxFallSpeed,
		float trackedVelocityY,
		float gravDir,
		bool passiveSlowFallActive)
	{
		if (!float.IsFinite(currentMaxFallSpeed) || currentMaxFallSpeed <= 0f)
			currentMaxFallSpeed = 10f;
		if (!float.IsFinite(trackedVelocityY) || trackedVelocityY == 0f)
			return currentMaxFallSpeed;
		float signG = gravDir < 0f ? -1f : 1f;
		float downwardTracked = trackedVelocityY * signG;
		if (downwardTracked <= 0f)
			return currentMaxFallSpeed;
		float target = MathF.Min(MaxDownwardSpeed, currentMaxFallSpeed + downwardTracked);
		float resolved = MathF.Max(currentMaxFallSpeed, target);
		if (passiveSlowFallActive)
			resolved = MathF.Min(MaxDownwardSpeed * 3f, resolved * 3f);
		return resolved;
	}

	public static Vector2 AddNpcImpulse(Vector2 current, Vector2 delta)
	{
		if (!IsFinite(current)) current = Vector2.Zero;
		if (!IsFinite(delta) || delta == Vector2.Zero) return current;
		return current + ClampCombinedImpulse(current, delta, MaxNpcSpeed);
	}

	public static Vector2 AddItemImpulse(Vector2 current, Vector2 delta)
	{
		if (!IsFinite(current)) current = Vector2.Zero;
		if (!IsFinite(delta) || delta == Vector2.Zero) return current;
		return current + ClampCombinedImpulse(current, delta, MaxItemSpeed);
	}

	public static bool IsFinite(Vector2 v) => float.IsFinite(v.X) && float.IsFinite(v.Y);

	private static float ReconcileAxis(float tracked, float host)
	{
		if (tracked == 0f || host == 0f) return 0f;
		if (MathF.Sign(tracked) != MathF.Sign(host)) return 0f;
		return MathF.Abs(host) < MathF.Abs(tracked) ? host : tracked;
	}

	private static float ClampAxisImpulse(float current, float delta, float maxNeg, float maxPos)
	{
		if (delta > 0f) {
			float room = MathF.Max(0f, maxPos - current);
			return MathF.Min(delta, room);
		}
		if (delta < 0f) {
			float room = MathF.Max(0f, maxNeg + current);
			return -MathF.Min(-delta, room);
		}
		return 0f;
	}

	private static Vector2 ClampCombinedImpulse(Vector2 v0, Vector2 d, float maxCombined)
	{
		if (d == Vector2.Zero) return Vector2.Zero;
		float v0Sq = v0.LengthSquared();
		float cap = MathF.Max(maxCombined, MathF.Sqrt(v0Sq));
		float capSq = cap * cap;
		Vector2 next = v0 + d;
		if (next.LengthSquared() <= capSq)
			return d;
		float a = d.LengthSquared();
		if (!(a > 0f)) return Vector2.Zero;
		float b = 2f * Vector2.Dot(v0, d);
		float c = v0Sq - capSq;
		float disc = MathF.Max(0f, b * b - 4f * a * c);
		float t = Math.Clamp((-b + MathF.Sqrt(disc)) / (2f * a), 0f, 1f);
		return d * t;
	}

	private static Vector2 ClampMagnitude(Vector2 v, float maxSpeed)
	{
		float sq = v.LengthSquared();
		if (sq <= maxSpeed * maxSpeed)
			return v;
		float len = MathF.Sqrt(sq);
		return len > 0f ? v * (maxSpeed / len) : Vector2.Zero;
	}
}
