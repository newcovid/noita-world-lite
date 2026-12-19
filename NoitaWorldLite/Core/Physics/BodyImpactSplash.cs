using System;
using System.Numerics;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>Contact-material debris. Positions and output velocities are Noita pixels and px/s.</summary>
internal static class BodyImpactSplash
{
	internal readonly record struct Attempt(Vector2 Position, Vector2 Velocity, bool Force);
	internal readonly record struct Drop(Vector2 Position, Vector2 Velocity, float Lifetime, bool DrawOnGrid);

	private static int Next(ref uint seed) => NoitaRandom.EngineRoll15(ref seed);
	private static float Unit(ref uint seed) => NoitaRandom.EngineUnit(ref seed);

	// The native pass calls to initialise an admitted slot, then selects its life and foreground/grid branch.
	internal static (float Life, bool DrawOnGrid) RollAppearance(ref double particleRandom, float minLife = 5f, float maxLife = 10f)
	{
		NoitaRandom.Step(ref particleRandom);
		float life = NoitaRandom.RangeF(ref particleRandom, minLife, maxLife);
		return (life, NoitaRandom.Range(ref particleRandom, 0, 100) >= 75);
	}

	internal static int Emit(Vector2 point, Vector2 pointVelocity, float bodySpeed, int members,
		int width, int height, Vector4 bounds, float power, ref uint seed, ref double particleRandom,
		Func<Attempt, bool> canCreate, Action<Drop> create)
	{
		if (bodySpeed * 5 <= 1 || members <= 0 || power <= 0) return 0;
		float pointSpeed = pointVelocity.Length();
		if (pointSpeed == 0) return 0;
		Vector2 center = point - pointVelocity / pointSpeed * 2;
		Vector2 velocity = pointVelocity * 5;
		if (velocity.Length() > 25) velocity = Vector2.Normalize(velocity) * 25;
		velocity *= .15f;
		float length = velocity.Length();
		velocity = velocity * length * length;
		length = velocity.Length();
		if (length <= 1) return 0;
		if (length > 25) velocity = velocity / length * 25;
		float speed = velocity.Length();
		float left = MathF.Max(bounds.X, center.X - width * .15f), right = MathF.Min(bounds.Z, center.X + width * .15f);
		float top = MathF.Max(bounds.Y, center.Y - height * .05f), bottom = MathF.Min(bounds.W, center.Y + height * .05f);
		int count = Math.Min(125, (int)((Unit(ref seed) * speed + speed) * (members / 85f) * power));
		velocity.Y = -MathF.Abs(velocity.Y);
		velocity = velocity * .5f * .85f;
		int emitted = 0;
		for (int i = 0; i < count; i++) {
			bool force = Next(ref seed) % 101 < 50;
			float multiplier = Unit(ref seed) * .75f + .5f;
			float angle = Unit(ref seed) * 1.2f - .6f;
			float sin = MathF.Sin(angle), cos = MathF.Cos(angle);
			var direction = new Vector2(cos * velocity.X - sin * velocity.Y, sin * velocity.X + cos * velocity.Y) * 5.5f * multiplier;
			float y = Unit(ref seed) * (bottom - top) + top;
			float x = Unit(ref seed) * (right - left) + left;
			var origin = new Vector2(x, y);
			if (!canCreate(new(origin, direction, force))) continue;
			// The native pass draws appearance, independently of the contact LCG.
			var appearance = RollAppearance(ref particleRandom);
			create(new(origin + new Vector2(.5f), direction, appearance.Life, appearance.DrawOnGrid));
			emitted++;
		}
		return emitted;
	}
}
