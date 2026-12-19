using NoitaWorld.Core.Entities;

namespace NoitaWorld.Content.Runtime;

/// <summary>Decorative branch of the original high-dose script, timed by each live modifier.</summary>
internal static class TripEyes
{
	internal const string ScriptFile = "data/scripts/status_effects/effect_trip_03.lua";
	internal const string EntityFile = "data/entities/particles/treble_eye.xml";
	internal const string SpriteFile = "data/particles/treble_eye.xml";
	internal const string ImageFile = "data/particles/treble_eye.png";
	internal const int FrameWidth = 64, FrameHeight = 32;
	internal const float Alpha = 0.55f;

	internal static void TrySpawn(TWorld world, float x, float y, uint frame)
	{
		if (!TrebleEyePlacement.TryCreate(x, y, frame, world.Random.Seed, out var eyes))
			return;
		world.Spawn(EntityFile, eyes.Center.X, eyes.Center.Y);
		world.Spawn(EntityFile, eyes.Right.X, eyes.Right.Y);
		world.Spawn(EntityFile, eyes.Left.X, eyes.Left.Y);
	}
}
