using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace NoitaWorld.Content.Runtime;

internal static class SpritePixelFilter
{
	private const int DimensionBase = 4096, FlashMarker = 1 << 23, PixelSpriteMarker = 1 << 24;
	private const int MaxCachedFrames = 16384;
	private static readonly Dictionary<(string File, Rectangle Frame), bool> FrameGuards = new();
	private static Effect _cachedEffect;
	private static EffectParameter _cachedMatrixTransform;
	private static EffectTechnique _cachedCoverageTech, _cachedPixelArtTech;

	internal static (EffectParameter Matrix, EffectTechnique Coverage, EffectTechnique PixelArt) GetHandles(Effect effect)
	{
		if (!ReferenceEquals(_cachedEffect, effect)) {
			_cachedEffect = effect;
			_cachedMatrixTransform = effect.Parameters["MatrixTransform"];
			_cachedCoverageTech = effect.Techniques["SpriteCoverage"];
			_cachedPixelArtTech = effect.Techniques["SpritePixelArt"];
		}
		return (_cachedMatrixTransform, _cachedCoverageTech, _cachedPixelArtTech);
	}

	/// <summary>Keep the same world transform and viewport projection used by FNA SpriteBatch.</summary>
	internal static void SetTransform(Effect effect, Matrix transform, Viewport viewport)
	{
		Matrix projection = Matrix.Identity;
		projection.M11 = 2f / viewport.Width;
		projection.M22 = -2f / viewport.Height;
		projection.M41 = -1f;
		projection.M42 = 1f;
		GetHandles(effect).Matrix.SetValue(transform * projection);
	}

	internal static float Mark(string file, Texture2D texture, Rectangle source)
	{
		if (texture.Width >= DimensionBase || texture.Height >= DimensionBase || !texture.Bounds.Contains(source))
			return 0f;
		if (source != texture.Bounds) {
			var key = (file, source);
			if (!FrameGuards.TryGetValue(key, out bool safe)) {
				if (FrameGuards.Count == MaxCachedFrames)
					return 0f;
				FrameGuards[key] = safe = HasTransparentGuard(file, source);
			}
			if (!safe)
				return 0f;
		}
		// SpriteBatch is deferred with depth disabled. The effect consumes this marker before projecting the quad.
		return -(texture.Width * DimensionBase + texture.Height);
	}

	// Depth is disabled. Values above the layer-depth range identify padded, straight-RGBA body pictures.
	internal static float MarkBody(Texture2D texture) => texture.Width * DimensionBase + texture.Height;

	// Larger atlases and unguarded frames use point-sampled source alpha for flash.
	internal static float MarkFlash(string file, Texture2D texture, Rectangle source) =>
		texture.Width < DimensionBase / 2 ? FlashMarker - Mark(file, texture, source) : FlashMarker;

	// Above 2^24 a float represents even integers exactly up to 2^25.
	internal static float MarkPixelSprite(int width, int height) =>
		width < DimensionBase / 2 && height < DimensionBase ? PixelSpriteMarker + 2 * (width * DimensionBase + height) : 0f;

	internal static float MarkSmooth(string file, Texture2D texture, Rectangle source)
	{
		if (texture.Width >= DimensionBase / 2)
			return 0f;
		float size = Mark(file, texture, source);
		// Packed sizes below 2^23 keep the half-step marker exact in a float.
		return size == 0f ? 0f : size - 0.5f;
	}

	private static bool HasTransparentGuard(string file, Rectangle frame)
	{
		var image = NoitaRuntime.Image(file);
		if (image == null)
			return false;
		bool Clear(int x, int y) => (uint)x >= (uint)image.Width || (uint)y >= (uint)image.Height || image.Alpha(x, y) == 0;
		// Bilinear sampling can touch the next texel at both axes, including the four outer corners.
		for (int x = frame.Left - 1; x <= frame.Right; x++)
			if (!Clear(x, frame.Top - 1) || !Clear(x, frame.Bottom))
				return false;
		for (int y = frame.Top; y < frame.Bottom; y++)
			if (!Clear(frame.Left - 1, y) || !Clear(frame.Right, y))
				return false;
		return true;
	}

	internal static void ClearCache() => FrameGuards.Clear();
}
