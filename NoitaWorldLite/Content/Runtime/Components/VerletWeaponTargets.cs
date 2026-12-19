using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Content.Runtime;

/// <summary>The mortal hitboxes and velocity pass origins sampled once for verlet weapon pass.</summary>
internal sealed class VerletWeaponTargets
{
	internal readonly record struct Box(NoitaEntity Entity, Vector2 Min, Vector2 Max);
	private readonly List<Box> _mortals = new();
	private readonly List<(NoitaComponent Velocity, Vector2 Position)> _moving = new();
	private long _frame = -1;
	internal IReadOnlyList<Box> Mortals => _mortals;

	internal void Update(SpellWorld world)
	{
		if (_frame == world.Frame) return;
		_frame = world.Frame;
		_mortals.Clear();
		_moving.Clear();
		foreach (var entity in world.Entities) {
			if (!entity.Alive || entity.Dying) continue;
			Vector2 position = new(entity.X, entity.Y);
			if (entity.First("VelocityComponent") is { } velocity) _moving.Add((velocity, position));
			if (!entity.HasTag("mortal")) continue;
			foreach (var box in entity.Components) {
				if (box.TypeName != "HitboxComponent" || !box.Enabled) continue;
				TileRay.HitboxBounds(entity, box, out var min, out var max);
				_mortals.Add(new(entity, min, max));
			}
		}
	}

	internal void Whip(Vector2 point, float radius, Vector2 step, ProjectileBehaviour projectile)
	{
		var velocity = new Vec2(step.X * NoitaScale.TicksPerSecondF, step.Y * NoitaScale.TicksPerSecondF);
		foreach (var (component, position) in _moving) {
			var target = component.Entity;
			if (target is not { Alive: true, Dying: false } || !component.Enabled ||
				target == projectile.Shooter || target == projectile.Entity.Parent) continue;
			var distance = position - point;
			if (MathF.Abs(distance.X) <= radius && MathF.Abs(distance.Y) <= radius) {
				component.Set("mVelocity", velocity);
				if (target.World is OwnerSpellWorld && CastEvents.Current is { } whip &&
					Multiplayer.CastPredictionBridge.TryKey(target, out var affected)) OwnerCastReconciliation.ReadFrom(whip, affected);
			}
		}
	}
}
