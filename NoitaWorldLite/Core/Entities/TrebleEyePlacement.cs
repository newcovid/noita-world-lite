using System;

namespace NoitaWorld.Core.Entities;

internal readonly record struct TrebleEyePlacement(Vec2 Center, Vec2 Right, Vec2 Left)
{
	/// <summary>The four draws used by effect_trip_03.lua before it calls the fungal shift script.</summary>
	internal static bool TryCreate(float x, float y, uint frame, uint worldSeed, out TrebleEyePlacement placement)
	{
		double state = NoitaRandom.Seeded((double)x + frame, y, worldSeed);
		placement = default;
		if (NoitaRandom.RangeF(ref state, 0, 1) <= .5)
			return false;

		// Lua's rand multiplies the float from Random() in double precision. EntityLoad rounds the final coordinates.
		double centerX = x + Offset(ref state, -100, 100);
		double centerY = y + Offset(ref state, -80, 80);
		double radius = Offset(ref state, 0, 30);
		double sideY = centerY + 30 + radius;
		placement = new(new(Snap(centerX), Snap(centerY)), new(Snap(centerX + 40 + radius), Snap(sideY)),
			new(Snap(centerX - 40 - radius), Snap(sideY)));
		return true;
	}

	private static double Offset(ref double state, double low, double high) =>
		low + NoitaRandom.RangeF(ref state, 0, 1) * (high - low);

	private static float Snap(double value) => (float)Math.Round(value);
}
