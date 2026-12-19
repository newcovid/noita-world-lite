using System;

namespace NoitaWorld.Core.Wand;

/// <summary>
/// Pixel-art icon sizing and upscaled-texture coordinates for wands and held sprites drawn under Terraria's smooth-sampled
/// UI and player batches. Native dimensions, source frames, and anchors remain in 1× Noita sprite pixels while uploaded
/// textures are nearest-neighbour pre-upscaled by <see cref="TextureScale"/> so draw scale never magnifies above 1×.
/// </summary>
public static class WandIconMetrics
{
	/// <summary>World/UI pixels per native wand-sprite pixel at standard item size.</summary>
	public const float ItemScale = 2f;

	/// <summary>Nearest-neighbour pre-upscale factor for wand and held-item sprites.</summary>
	public const int TextureScale = 4;

	public readonly record struct IconPlacement(float DrawScale, float OriginX, float OriginY, float CenterX, float CenterY);

	/// <summary>Scales a 1× native sprite source rectangle into pre-upscaled texture coordinates.</summary>
	public static (int X, int Y, int Width, int Height) ScaleSource(int x, int y, int width, int height, int textureScale)
	{
		ArgumentOutOfRangeException.ThrowIfLessThan(textureScale, 1);
		return (x * textureScale, y * textureScale, width * textureScale, height * textureScale);
	}

	/// <summary>Converts a 1× native draw scale into the texture-space draw scale for a pre-upscaled texture.</summary>
	public static float TextureDrawScale(float nativeScale, int textureScale)
	{
		ArgumentOutOfRangeException.ThrowIfLessThan(textureScale, 1);
		return nativeScale / textureScale;
	}

	/// <summary>Fits a sprite into <paramref name="maxSize"/> without exceeding <see cref="ItemScale"/> (in 1× native units).</summary>
	public static float FitIconScale(float nativeWidth, float nativeHeight, float maxSize)
	{
		float longest = MathF.Max(1f, MathF.Max(nativeWidth, nativeHeight));
		return MathF.Min(ItemScale, maxSize / longest);
	}

	/// <summary>
	/// Computes the draw scale, texture-space origin, and integer-snapped center for drawing an icon centered at
	/// (<paramref name="centerX"/>, <paramref name="centerY"/>) within <paramref name="maxSize"/>.
	/// </summary>
	public static IconPlacement PlaceIcon(float nativeWidth, float nativeHeight, float centerX, float centerY, float maxSize, int textureScale = TextureScale)
	{
		ArgumentOutOfRangeException.ThrowIfLessThan(textureScale, 1);
		float nativeScale = FitIconScale(nativeWidth, nativeHeight, maxSize);
		return new IconPlacement(
			DrawScale: nativeScale / textureScale,
			OriginX: nativeWidth * (textureScale * 0.5f),
			OriginY: nativeHeight * (textureScale * 0.5f),
			CenterX: MathF.Round(centerX),
			CenterY: MathF.Round(centerY));
	}
}
