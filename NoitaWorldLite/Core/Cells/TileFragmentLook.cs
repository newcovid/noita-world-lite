namespace NoitaWorld.Core.Cells;

/// <summary>The source atlas and local texel group of a host terrain fragment, independent of its material.</summary>
public readonly record struct TileFragmentLook(ulong Packed)
{
	private const ulong Present = 1UL << 63;
	private const int MissingFrame = 0x7fff;
	public bool IsPresent => (Packed & Present) != 0;
	public bool IsValid => Packed == 0 || IsPresent && Pixel < WorldScale.TileArea;
	public ushort TileType => (ushort)Packed;
	public int FrameX => (int)(Packed >> 16 & MissingFrame);
	public int FrameY => (int)(Packed >> 31 & MissingFrame);
	public byte Paint => (byte)(Packed >> 46 & 31);
	public int Pixel => (int)(Packed >> 51 & 15);
	public int Style => (int)(Packed >> 55 & 255);
	public bool HasFrame => FrameX != MissingFrame && FrameY != MissingFrame;

	public static TileFragmentLook Capture(ushort type, int frameX, int frameY, byte paint, int style)
	{
		if ((uint)frameX >= MissingFrame || (uint)frameY >= MissingFrame || (uint)style > byte.MaxValue) {
			frameX = frameY = MissingFrame;
			style = 0;
		}
		return new(Present | type | (ulong)frameX << 16 | (ulong)frameY << 31 | (ulong)(paint & 31) << 46 | (ulong)style << 55);
	}

	public TileFragmentLook At(int pixel) => IsPresent ? new((Packed & ~(15UL << 51)) | (ulong)(pixel & 15) << 51) : default;
}
