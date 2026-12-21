using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace NoitaWorld.Core.Entities;

/// <summary>Levitation pass's source control, gravity cancellation and first capture.</summary>
public static class LevitationRules
{
	/// <summary>a non-player source sways upward, stopping each axis when the next path node is tighter.</summary>
	public static Vector2 NonPlayerControl(float seconds, byte? clearance, byte? above, byte? left, byte? right)
	{
		if (!clearance.HasValue) return Vector2.Zero;
		float x = (float)Math.Sin(seconds) * 10f, y = -10f;
		if (above.HasValue && clearance.Value > above.Value) y = 0;
		byte? side = x < 0 ? left : right;
		if (side.HasValue && clearance.Value > side.Value) x = 0;
		return new Vector2(x * 10f, y * 10f);
	}

	public static Vector2 Velocity(Vector2 aim, float force, Vector2 gravity, float dt) => aim * force - gravity * dt;
	public static Vector2 BodyForce(Vector2 aim, float force, Vector2 gravity, float mass, float pixelsPerUnit) =>
		(aim * force / pixelsPerUnit - gravity) * mass;

	/// <summary>A capture lives independently of its field and preserves its first caster, force and expiry.</summary>
	public sealed class Captures<TTarget, TSource>
	{
		public readonly record struct Entry(TSource Source, float Force, long Until);
		private readonly Dictionary<TTarget, Entry> _entries = new();
		public IEnumerable<KeyValuePair<TTarget, Entry>> Entries => _entries;
		public bool Capture(TTarget target, TSource source, float force, long frame, int lifetime) =>
			_entries.TryAdd(target, new Entry(source, force, frame + lifetime));
		public bool TryGet(TTarget target, long frame, out Entry entry) =>
			_entries.TryGetValue(target, out entry) && frame <= entry.Until;
		public void Prune(long frame, Func<TTarget, bool> targetAlive, Func<TSource, bool> sourceAlive)
		{
			foreach (var (target, entry) in _entries.ToArray())
				if (frame > entry.Until || !targetAlive(target) || !sourceAlive(entry.Source)) _entries.Remove(target);
		}
		public void Clear() => _entries.Clear();
	}
}
