using System;
using System.Collections.Generic;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>Installed ragdoll lists: every shared opaque pixel is a joint (native).</summary>
public static class ListedRagdoll
{
	public readonly record struct Anchor(int A, int B, int X, int Y);
	public const short CollisionGroup = -1;
	public const float AngularDamping = .05f, MotorTorque = .05f;

	public static IEnumerable<Anchor> Joints(IReadOnlyList<bool[,]> parts)
	{
		for (int a = 0; a < parts.Count; a++)
			for (int b = a + 1; b < parts.Count; b++) {
				if (parts[a] == null || parts[b] == null) continue;
				int width = Math.Min(parts[a].GetLength(0), parts[b].GetLength(0));
				int height = Math.Min(parts[a].GetLength(1), parts[b].GetLength(1));
				for (int y = 0; y < height; y++)
					for (int x = 0; x < width; x++)
						if (parts[a][x, y] && parts[b][x, y]) yield return new(a, b, x, y);
			}
	}

	/// <summary>One engine random roll per corpse chooses friction for every joint; the host owns its random stream.</summary>
	public static bool HasMotor(int roll) => roll / NoitaRandom.LcgScale < .75f;
	public static float BreakForce(float massA, float massB) => Math.Max((massA + massB) * 400f, 200f);
}
