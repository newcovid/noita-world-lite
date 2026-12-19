using System;
using System.Collections.Generic;
using System.Numerics;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>controls from the preceding PathFinding handle/vector, before that component advances.</summary>
public static class AnimalPathInput
{
	public readonly record struct Ray(bool Hit, Vector2 Point);
	public readonly record struct Input(Vector2 Position, Vector2 Node, Vector2 Delta, Vector2? Previous,
		bool CanFly, bool CanWalk, bool Ground, bool Liquid, float ColumnReachY,
		bool JumpApproach = false, bool DownApproach = false, bool HasHitbox = false,
		float MinX = 0, float MaxX = 0, float MinY = 0);

	public static void Apply(NoitaComponent path, IReadOnlyList<NoitaComponent> controls, Input input,
		long frame, int entityId, Func<Vector2, Vector2, Ray> ray, Func<bool> jump = null)
	{
		if (controls.Count == 0) return;
		NoitaComponent first = controls[0];
		first.Set("mButtonDownUp", false); first.Set("mButtonDownDown", false);
		float dx = MathF.Abs(input.Delta.X);
		if (input.CanFly || input.Ground || input.Liquid) {
			if (dx > 0) AnimalPanicInput.Walk(controls, input.Delta.X < 0 ? -1 : 1, false, frame);
			float reach = input.DownApproach ? 2 : input.JumpApproach ? 8 : input.ColumnReachY;
			if (input.Previous is { } previous && previous.X == input.Node.X && dx < reach)
				AnimalPanicInput.Walk(controls, 0, false, frame);
		}
		if (jump?.Invoke() == true) return;
		if (input.Liquid) {
			first.Set("mButtonDownDown", input.Delta.Y > 5);
			first.Set("mButtonDownUp", input.Delta.Y < -5);
		}
		float correction = 0;
		bool fly = input.CanFly;
		if (fly) {
			bool floor = ray(input.Position, input.Position + new Vector2(0, 10)).Hit;
			if (input.CanWalk && floor && (input.Previous is not { } previous || input.Node.Y >= previous.Y)) fly = false;
			else if ((frame + entityId) % 3 == 0 && input.HasHitbox) {
				float top = input.Position.Y + input.MinY - 16;
				Ray middle = ray(input.Position, new(input.Position.X, top));
				Ray left = ray(input.Position, new(input.Position.X + input.MinX, top));
				Ray right = ray(input.Position, new(input.Position.X + input.MaxX, top));
				if (!input.Ground && (middle.Hit || left.Hit || right.Hit)) {
					float hitY = MathF.Max(middle.Point.Y, MathF.Max(left.Point.Y, right.Point.Y));
					correction = -(top - hitY);
				}
			}
		}
		path.Set("mNodeProximityCheckCorrectionY", correction);
		foreach (var c in controls) {
			if (!c.B("mButtonDownFly")) c.Set("mButtonFrameFly", frame);
			c.Set("mButtonDownFly", fly); c.Set("mFlyingTargetY", input.Node.Y + correction);
		}
	}
}
