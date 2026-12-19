using System;

namespace NoitaWorld.Core.Cells;

internal static class SnowParticle
{
	// The weather emitter samples both axes in the inclusive range 0..32.
	internal const int PaletteSide = 33;
	internal const int PaletteSize = PaletteSide * PaletteSide;

	internal static ushort Sample(uint random) => (ushort)(1 + (random & 0xFFFF) % PaletteSide +
		(random >> 16) % PaletteSide * PaletteSide);

	internal static (int X, int Y) Texel(ushort sample) => ((sample - 1) % PaletteSide, (sample - 1) / PaletteSide);

	internal static bool Streaks(int worldId) => new Random(worldId).Next(2) == 0;

	internal static bool Slush(int worldId, int storm) => (CellWorld.Hash(worldId, storm, 0x7350) & 3) == 0;
}
