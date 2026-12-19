using System;
using System.Numerics;
using Box2D.NetStandard.Dynamics.Bodies;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.Cells;

internal static partial class BodyCells
{
	/// <summary>Visits solid character-contact pixels of <paramref name="body"/> overlapping a Boss hitbox in Noita pixel coordinates.</summary>
	internal static void VisitBossHitboxPixels(Body body, int minX, int minY, int maxX, int maxY,
		Action<int, int, Vector2, int, int> onPixel)
	{
		if (MatterSystem.Rules is not { } rules || !Bodies.TryGetValue(body, out Placed placed) || placed.Pixels.Count == 0)
			return;
		Vector2 center = PhysicsWorld.ToPixels(body.GetWorldCenterPrecise());
		float radius = MathF.Max(placed.Width, placed.Height);
		if (center.X + radius < minX || center.X - radius > maxX || center.Y + radius < minY || center.Y - radius > maxY)
			return;
		float scale = PhysicsWorld.PxPerMeter / BodyCellRule.PxPerUnit;
		foreach (var (key, pixel) in placed.Pixels) {
			int px = (int)(key >> 32), py = (int)key;
			if (px < minX || px > maxX || py < minY || py > maxY) continue;
			if (BodyPlatform.Type(rules.Defs[pixel.Material]) != 1) continue;
			Vector2 velocity = body.GetLinearVelocityFromWorldPointPrecise(body.GetWorldPointPrecise(pixel.Local)) * scale;
			onPixel(px, py, velocity, placed.Width, placed.Height);
		}
	}
}
