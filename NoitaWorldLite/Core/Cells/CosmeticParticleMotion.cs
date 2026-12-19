using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace NoitaWorld.Core.Cells;

/// <summary>A normal, non-carrying grid particle in Noita pixels, pixels/second and seconds.</summary>
public struct CosmeticParticleState
{
	public Vector2 Position, LastCell, Velocity;
	public float Life;
	/// <summary>Noita cell_type: 0 empty, 1 liquid-class (including powder), 2 gas, 3 solid, 4 fire.</summary>
	public byte CellType;
	public bool Bounces;
}

public enum ParticleContactResult : byte { Moved, Bounced, Dead }

/// <summary>Inclusive bounds of the particle update region, in Noita pixels.</summary>
public readonly record struct ParticleUpdateBounds(int Left, int Top, int Right, int Bottom)
{
	public bool Contains(int x, int y) => x >= Left && x <= Right && y >= Top && y <= Bottom;
}

/// <summary>
/// Tracks deterministic once-per-host-update stepping for a cosmetic particle pool across focused and unfocused
/// multiplayer frames, keeping authored native slots and ordinary/fire particles aligned 1:1 with host updates.
/// </summary>
public struct CosmeticPoolCadence
{
	public ulong LastUpdateFrame;
	public ulong LastNativeUpdateFrame;
	public ulong UpdateCount;
	public ulong UnfocusedUpdateCount;

	public static CosmeticPoolCadence Initial => new() {
		LastUpdateFrame = ulong.MaxValue,
		LastNativeUpdateFrame = ulong.MaxValue,
	};

	public bool HasUpdated(ulong hostFrame) => LastUpdateFrame == hostFrame;
	public bool HasUpdatedNative(ulong hostFrame) => LastNativeUpdateFrame == hostFrame;

	public bool TryBeginNativeUpdate(ulong hostFrame)
	{
		if (LastNativeUpdateFrame == hostFrame) return false;
		LastNativeUpdateFrame = hostFrame;
		return true;
	}

	public bool TryBeginUpdate(ulong hostFrame, bool focused = true)
	{
		if (LastUpdateFrame == hostFrame) return false;
		LastUpdateFrame = hostFrame;
		UpdateCount++;
		if (!focused) UnfocusedUpdateCount++;
		return true;
	}

	public void Reset()
	{
		LastUpdateFrame = ulong.MaxValue;
		LastNativeUpdateFrame = ulong.MaxValue;
		UpdateCount = 0;
		UnfocusedUpdateCount = 0;
	}
}

/// <summary>
/// Normal cosmetic contact, Noita. The target is computed before this frame's acceleration; the supplied velocity
/// already includes it. This changes no material cells. Carrying/thrown particles have their own path.
/// </summary>
public static class CosmeticParticleMotion
{
	/// <summary>A decorative ray left the client's synchronized region.</summary>
	public const byte Unavailable = byte.MaxValue;
	/// <summary>Maximum lifetime (host ticks) treated as a short ambient birth eligible for replay catch-up (e.g. Stains.Drip 5–10 ticks).</summary>
	public const float ShortAmbientMaxLifeTicks = 30f;
	/// <summary>First-presentation grace window (host ticks) preserved before aging delayed ambient births.</summary>
	public const int AmbientGraceTicks = 2;
	/// <summary>Upper bound (ms) on packet/queue age used for ambient catch-up.</summary>
	public const double MaxAmbientAgeMs = 5000.0;

	/// <summary>
	/// Effective packet age (ms) combining synchronized server sample age and local main-thread queue wait.
	/// When a synchronized clock sample is present, uses the larger of both so clock skew cannot undercount a stall.
	/// </summary>
	public static double EffectivePacketAgeMs(bool hasClockSample, double estimatedServerAgeMs, double queueWaitMs)
	{
		double wait = double.IsFinite(queueWaitMs) ? Math.Clamp(queueWaitMs, 0.0, MaxAmbientAgeMs) : 0.0;
		if (!hasClockSample)
			return wait;
		double serverAge = double.IsFinite(estimatedServerAgeMs) ? Math.Clamp(estimatedServerAgeMs, 0.0, MaxAmbientAgeMs) : MaxAmbientAgeMs;
		return Math.Max(serverAge, wait);
	}

	/// <summary>Converts effective packet age (ms) into catch-up host ticks while keeping the 2-tick grace window.</summary>
	public static uint AmbientCatchUpTicks(double effectiveAgeMs)
	{
		double clamped = double.IsFinite(effectiveAgeMs) ? Math.Clamp(effectiveAgeMs, 0.0, MaxAmbientAgeMs) : MaxAmbientAgeMs;
		int ticks = (int)(clamped * 60.0 / 1000.0) - AmbientGraceTicks;
		return (uint)Math.Max(0, ticks);
	}

	/// <summary>
	/// Catch-up ticks for a replayed replica particle: short unkeyed non-native births (such as authoritative wet-shedding
	/// drips) age by <paramref name="ambientCatchUpTicks"/>; cast-stamped, native-slot, or longer-lived births use 0.
	/// </summary>
	public static uint ReplicaElapsedTicks(bool hasCastStamp, bool nativeSlot, float lifeTicks, uint ambientCatchUpTicks) =>
		!hasCastStamp && !nativeSlot && lifeTicks > 0f && lifeTicks <= ShortAmbientMaxLifeTicks ? ambientCatchUpTicks : 0u;

	public interface IParticleCellLookup
	{
		byte CellTypeAt(int x, int y);
	}

	public interface IParticleCorridorLookup : IParticleCellLookup
	{
		bool IsEmptyCorridor(int minX, int minY, int maxX, int maxY);
	}

	public interface IParticleRandom
	{
		float Range(float min, float max);
	}

	private readonly struct DelegateCellLookup(Func<int, int, byte> fn) : IParticleCellLookup
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public byte CellTypeAt(int x, int y) => fn(x, y);
	}

	private readonly struct DelegateRandom(Func<float, float, float> fn) : IParticleRandom
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public float Range(float min, float max) => fn(min, max);
	}

	public static ParticleContactResult Move(ref CosmeticParticleState particle, Vector2 target,
		ParticleUpdateBounds bounds, bool collide, Func<int, int, byte> cellTypeAt, Func<float, float, float> random) =>
		Move(ref particle, target, bounds, collide, new DelegateCellLookup(cellTypeAt), new DelegateRandom(random));

	public static ParticleContactResult MoveWithCorridor<TCell, TRandom>(ref CosmeticParticleState particle, Vector2 target,
		ParticleUpdateBounds bounds, bool collide, TCell cellLookup, TRandom random)
		where TCell : struct, IParticleCorridorLookup
		where TRandom : struct, IParticleRandom =>
		MoveWithCorridor(ref particle, target, bounds, collide, ref cellLookup, random);

	public static ParticleContactResult MoveWithCorridor<TCell, TRandom>(ref CosmeticParticleState particle, Vector2 target,
		ParticleUpdateBounds bounds, bool collide, ref TCell cellLookup, TRandom random)
		where TCell : struct, IParticleCorridorLookup
		where TRandom : struct, IParticleRandom
	{
		if (!bounds.Contains((int)target.X, (int)target.Y))
			return ParticleContactResult.Dead;
		if (!collide) {
			particle.Position = target;
			return ParticleContactResult.Moved;
		}
		float dx = target.X - particle.LastCell.X;
		float dy = target.Y - particle.LastCell.Y;
		float distSq = dx * dx + dy * dy;
		if (distSq < 0.25f) {
			particle.Position = target;
			return ParticleContactResult.Moved;
		}
		if (distSq <= 3600f &&
			MathF.Abs(particle.Position.X - particle.LastCell.X) <= 1.5f &&
			MathF.Abs(particle.Position.Y - particle.LastCell.Y) <= 1.5f) {
			int px = (int)particle.Position.X, py = (int)particle.Position.Y;
			int tx = (int)target.X, ty = (int)target.Y;
			int minX = (px < tx ? px : tx) - 2;
			int maxX = (px > tx ? px : tx) + 2;
			int minY = (py < ty ? py : ty) - 2;
			int maxY = (py > ty ? py : ty) + 2;
			if (cellLookup.IsEmptyCorridor(minX, minY, maxX, maxY)) {
				particle.LastCell = new Vector2(tx, ty);
				particle.Position = target;
				return ParticleContactResult.Moved;
			}
		}
		return Move(ref particle, target, bounds, collide, ref cellLookup, random);
	}

	public static ParticleContactResult Move<TCell, TRandom>(ref CosmeticParticleState particle, Vector2 target,
		ParticleUpdateBounds bounds, bool collide, TCell cellLookup, TRandom random)
		where TCell : struct, IParticleCellLookup
		where TRandom : struct, IParticleRandom =>
		Move(ref particle, target, bounds, collide, ref cellLookup, random);

	public static ParticleContactResult Move<TCell, TRandom>(ref CosmeticParticleState particle, Vector2 target,
		ParticleUpdateBounds bounds, bool collide, ref TCell cellLookup, TRandom random)
		where TCell : struct, IParticleCellLookup
		where TRandom : struct, IParticleRandom
	{
		if (!bounds.Contains((int)target.X, (int)target.Y))
			return ParticleContactResult.Dead;
		if (!collide) {
			particle.Position = target;
			return ParticleContactResult.Moved;
		}
		Vector2 delta = target - particle.LastCell;
		float distance = MathF.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
		int steps = Math.Min(60, (int)(distance + 0.5f));
		if (steps > 0) {
			Vector2 step = delta / distance;
			Vector2 at = particle.Position;
			int lastPx = (int)at.X, lastPy = (int)at.Y;
			int lastCellX = 0, lastCellY = 0;
			bool updated = false;
			for (int i = 0; i < steps; i++) {
				at += step;
				int x = (int)at.X, y = (int)at.Y;
				if (i > 0 && x == lastPx && y == lastPy)
					continue;
				byte kind = cellLookup.CellTypeAt(x, y);
				if (kind == Unavailable) {
					if (updated) particle.LastCell = new Vector2(lastCellX, lastCellY);
					return ParticleContactResult.Dead;
				}
				if (kind is 1 or 3) {
					if (updated) particle.LastCell = new Vector2(lastCellX, lastCellY);
					if (!particle.Bounces || particle.CellType == 1)
						return ParticleContactResult.Dead;
					Bounce(ref particle, step, random);
					return ParticleContactResult.Bounced;
				}
				particle.Position = at;
				lastPx = x;
				lastPy = y;
				lastCellX = x;
				lastCellY = y;
				updated = true;
			}
			if (updated)
				particle.LastCell = new Vector2(lastCellX, lastCellY);
		}
		particle.Position = target;
		return ParticleContactResult.Moved;
	}

	private static void Bounce<TRandom>(ref CosmeticParticleState particle, Vector2 step, TRandom random)
		where TRandom : struct, IParticleRandom
	{
		if (MathF.Abs(step.X) > MathF.Abs(step.Y))
			particle.Velocity.X = -particle.Velocity.X;
		else
			particle.Velocity.Y = -particle.Velocity.Y;
		if (MathF.Abs(particle.Velocity.X) < 10)
			particle.Velocity.X += random.Range(-10, 10);
		particle.Velocity *= random.Range(0.1f, 0.3f);
		float speedSquared = particle.Velocity.X * particle.Velocity.X + particle.Velocity.Y * particle.Velocity.Y;
		if (particle.Life > 1 && speedSquared < 1600)
			particle.Life = random.Range(0.5f, 1.5f);
		if (speedSquared < 100)
			particle.Bounces = false;
	}
}
