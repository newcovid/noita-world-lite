using System;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>Head movement and phase clock from boss dragon pass, in native units.</summary>
internal readonly record struct DragonHeadMotion(Vec2 Direction, float Speed)
{
	internal static bool IsInstalledMaggot(string file, NoitaComponent dragon) =>
		file == "data/entities/animals/maggot_tiny/maggot_tiny.xml" && dragon?.TypeName == "BossDragonComponent";

	internal static (Vec2 Min, Vec2 Max) SegmentBounds(Vec2 offset, float radius) =>
		(new(offset.X - radius, offset.Y - radius), new(offset.X + radius, offset.Y + radius));

	private static readonly (int Mode, int Duration, int Mouth)[] Phases = [
		(0, 120, 0), (1, 120, 0), (0, 120, 0), (0, 30, 1), (2, 30, 0), (0, 30, 2), (0, 120, 0), (0, 30, 1),
		(3, 20, 0), (1, 30, 2), (1, 120, 0), (1, 30, 1), (2, 30, 0), (1, 30, 2), (1, 120, 0), (1, 30, 1),
		(2, 30, 0), (4, 30, 2), (4, 300, 0), (5, 360, 0)
	];

	internal static int NextPhase(int phase) => phase + 1 < Phases.Length ? phase + 1 : 0;
	internal static int Duration(int phase) => Phases[phase].Duration;
	internal static int Mode(int phase) => Phases[phase].Mode;

	internal static string MouthAnimation(int phase, bool inGround)
	{
		if (inGround) return "eat";
		var step = Phases[phase];
		return step.Mouth switch {
			1 => "open_mouth",
			2 => "shut_mouth",
			_ => step.Mode is 2 or 3 ? "mouth_open" : "mouth_shut",
		};
	}

	private const float OrbitRadius = 100f;

	internal static Vec2 PursuitGoal(Vec2 prey, int phase, long frame)
	{
		int mode = Mode(phase);
		switch (mode) {
			case 1: return prey;
			case 4: return new(prey.X, prey.Y + 200f);
			case 5: return new(prey.X, prey.Y - 1024f);
		}
		float clock = frame / WorldScale.TicksPerSecondF;
		float radius = mode == 0 ? MathF.Sin(clock * .5f) * OrbitRadius : OrbitRadius;
		return new(prey.X - MathF.Sin(clock) * radius, prey.Y + MathF.Cos(clock) * radius);
	}

	internal bool PointsUp()
	{
		float length = MathF.Sqrt(Direction.X * Direction.X + Direction.Y * Direction.Y);
		return length > 0f && -Direction.Y / length > .85f;
	}

	internal DragonHeadMotion Advance(Vec2 at, Vec2 goal, float targetSpeed, float acceleration, float turn, out Vec2 next)
	{
		float dx = goal.X - at.X, dy = goal.Y - at.Y;
		float length = MathF.Sqrt(dx * dx + dy * dy);
		var desired = length > 0f ? new Vec2(dx / length, dy / length) : default;
		var direction = new Vec2(Direction.X + (desired.X - Direction.X) * .5f * turn,
			Direction.Y + (desired.Y - Direction.Y) * .5f * turn);
		float speed = Speed + (targetSpeed - Speed) * acceleration * WorldScale.NoitaEntityDelta;
		next = new(at.X + direction.X * speed, at.Y + direction.Y * speed);
		return new(direction, speed);
	}
}
