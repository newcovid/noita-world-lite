using System.Collections.Generic;
using System.Runtime.InteropServices;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Numerics;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using Terraria;

namespace NoitaWorld.Content.Cells;

internal static partial class BodyCells
{
	private readonly record struct GridTarget(Vector2d Position, double Angle, bool BeforeStep);
	private static readonly Dictionary<Body, GridTarget> GridTargets = new();
	private static PhysicsWorld _targetWorld;
	private static uint _targetFrame;

	internal static void PrepareWorkingSets(Body sample)
	{
		// Use the same closed collection types as the body bridge with isolated storage.
		Prime(new Dictionary<Body, GridTarget>(), sample, CurrentTarget(sample));
		var pixels = new Placed().Pixels;
		Prime(pixels, 0L, default);
		CollectionsMarshal.GetValueRefOrAddDefault(pixels, 0L, out _) = default;
		var previous = new HashSet<long>(CoordinateKeyComparer.Instance);
		previous.UnionWith(pixels.Keys);
		foreach (var pixel in pixels.Values) _ = pixel.Material;
		var index = new BodyTileIndex<Body>();
		index.Add(0, sample, 0);
		index.Add(1, sample, 1);
		index.TryGet(1, out _, out _);
		index.Coverage(0, 0);
		index.Set(1, sample, 0);
		index.Remove(1);
		index.Clear();

		// Prepare the display-only colour resolver on a gap in the isolated index.
		index.Add(Key(0, 0), sample, 1);
		index.Add(Key(1, 0), sample, 2);
		index.Add(Key(2, 0), sample, 1);
		// Four tiles take the local index through its first dictionary growth.
		for (int tile = 1; tile < 4; tile++)
			index.Add(Key(tile * WorldScale.NoitaPixelsPerTile, 0), sample, 1);
		_ = BodyColorGrid.Resolve(index, static _ => true, static (_, _) => 0);

		static void Prime<TKey, TValue>(Dictionary<TKey, TValue> values, TKey key, TValue value)
		{
			values.Add(key, value);
			values.EnsureCapacity(8);
			values.TryGetValue(key, out _);
			foreach (var entry in values) _ = entry.Value;
			values.Remove(key);
			values.TryAdd(key, value);
		}
	}

	/// <summary>Retain a moving body's pre-integration pose; established static bridges keep their recorded pose.</summary>
	internal static void CaptureGridTargets(PhysicsWorld world)
	{
		UseTargetWorld(world);
		GridTargets.Clear();
		_targetFrame = Main.GameUpdateCount;
		if (world == null) return;
		foreach (Body body in world.OwnedBodies) {
			if (body.UserData is not NoitaEntity { Alive: true, Host: null }) continue;
			GridTargets[body] = body.Type() == BodyType.Static && Bodies.TryGetValue(body, out var placed) && placed.HasStepTarget && !placed.Dirty
				? new(placed.PrecisePosition, placed.PreciseAngle, true) : CurrentTarget(body, beforeStep: true);
		}
	}

	private static GridTarget CurrentTarget(Body body, bool beforeStep = false) => new(body.GetPositionPrecise(), body.GetAnglePrecise(), beforeStep);

	private static GridTarget TargetFor(Body body, bool justCaptured)
	{
		UseTargetWorld(PhysicsSystem.World);
		// The early matter step precedes this update's CaptureGridTargets, even when the frame counter still matches.
		// The live transform of a moving body is already the pose before the next physics integration.
		if (!justCaptured && body.Type() != BodyType.Static)
			return CurrentTarget(body, beforeStep: true);
		if (_targetFrame == Main.GameUpdateCount && GridTargets.TryGetValue(body, out var target)) return target;
		// A newly created body can draw its creation pose before its first pre-step target exists.
		return CurrentTarget(body);
	}

	private static void UseTargetWorld(PhysicsWorld world)
	{
		if (ReferenceEquals(_targetWorld, world)) return;
		ClearGridTargets();
		_targetWorld = world;
		if (world != null) world.BodyDestroyed += ForgetGridTarget;
	}

	private static void ForgetGridTarget(Body body) => GridTargets.Remove(body);

	internal static void ClearGridTargets()
	{
		if (_targetWorld != null) _targetWorld.BodyDestroyed -= ForgetGridTarget;
		_targetWorld = null;
		GridTargets.Clear();
		_targetFrame = 0;
	}
}
