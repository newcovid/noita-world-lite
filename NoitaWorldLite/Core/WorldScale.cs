namespace NoitaWorld.Core;

/// <summary>The conversion between native Noita pixels and the host's fixed-size tiles.</summary>
public static class WorldScale
{
	public const int NoitaPixelsPerTile = 4;
	public const int TileWorldPixels = 16;
	public const int WorldPixelsPerNoitaPixel = TileWorldPixels / NoitaPixelsPerTile;
	public const int TileArea = NoitaPixelsPerTile * NoitaPixelsPerTile;
	public const int TileBits = NoitaPixelsPerTile == 8 ? 3 : NoitaPixelsPerTile == 4 ? 2 : NoitaPixelsPerTile == 2 ? 1 : 0;
	public const int TileMask = NoitaPixelsPerTile - 1;
	public const ulong TileRowMask = (1UL << NoitaPixelsPerTile) - 1;
	public const ulong FullTileMask = ulong.MaxValue >> (64 - TileArea);
	public const int LiquidPerPixel = 256 / TileArea;

	public const int TicksPerSecond = 60;
	public const float TicksPerSecondF = TicksPerSecond;
	public const int TicksPerSecondSquared = TicksPerSecond * TicksPerSecond;
	public const float TicksPerSecondSquaredF = TicksPerSecondSquared;
	public const float FixedDeltaSeconds = 1f / TicksPerSecondF;

	// The native entity-system delta. Arithmetic with an authored fixed 1/60 uses its own constant.
	public const float NoitaEntityDelta = 0.01666656695306301f;

	public const int VirtualWidth = 427;
	public const int VirtualHeight = 242;
	public const int PhysicsViewWidth = 431;
	public const int PhysicsViewHeight = 242;
	public const float HalfPhysicsViewWidth = PhysicsViewWidth * 0.5f;
	public const float HalfPhysicsViewHeight = PhysicsViewHeight * 0.5f;
	public const double HalfPhysicsViewWidthD = PhysicsViewWidth * 0.5;
	public const double HalfPhysicsViewHeightD = PhysicsViewHeight * 0.5;
	public const int ReferenceWidth = 1280;
	public const int ReferenceHeight = 720;

	public static void RequireSavedScale(int pixelsPerTile)
	{
		if (pixelsPerTile != NoitaPixelsPerTile)
			throw new System.IO.InvalidDataException($"Noita world scale {pixelsPerTile} pixels per tile does not match {NoitaPixelsPerTile}. Use the build that created this world.");
	}
}
