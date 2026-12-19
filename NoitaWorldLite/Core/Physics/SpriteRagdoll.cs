using System;
using System.Numerics;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>The current sprite frame made into body pixels. Native automatic ragdolls retain its artwork and signed scale.</summary>
public static class SpriteRagdoll
{
	public readonly record struct Pixels(bool[,] Mask, uint[] Rgba, Vector2 Pivot);

	/// <summary>Rasterize a signed unit-scale sprite into the image supplied to the physical body.</summary>
	public static bool TryRotateForBody(Pixels source, Vector2 position, float angle, out Pixels result, out Vector2 origin)
	{
		result = default;
		origin = default;
		if (!float.IsFinite(angle) || !float.IsFinite(position.X) || !float.IsFinite(position.Y)) return false;
		int width = source.Mask.GetLength(0), height = source.Mask.GetLength(1);
		float sin = MathF.Sin(angle), cos = MathF.Cos(angle);
		float x0 = -source.Pivot.X, x1 = width - source.Pivot.X, y0 = -source.Pivot.Y, y1 = height - source.Pivot.Y;
		float left = Math.Min(cos * x0, cos * x1) + Math.Min(-sin * y0, -sin * y1);
		float top = Math.Min(sin * x0, sin * x1) + Math.Min(cos * y0, cos * y1);
		origin = new((int)(position.X + left), (int)(position.Y + top));

		// The corner uses the continuous transform. The image sampler receives the nearest whole SDL degree.
		double degrees = MathF.Atan2(sin, cos) * -57.2957763671875;
		if (degrees < 0) degrees += 360;
		int sampleAngle = (int)(degrees + .5);
		if (sampleAngle == 0) {
			result = source with { Pivot = Vector2.Zero };
			return true;
		}
		double radians = sampleAngle * (Math.PI / 180);
		double sn = Math.Sin(radians), cs = Math.Cos(radians);
		int cx = Math.Max(1, (int)Math.Ceiling(Math.Abs(cs * (width / 2)) + Math.Abs(sn * (height / 2))));
		int cy = Math.Max(1, (int)Math.Ceiling(Math.Abs(sn * (width / 2)) + Math.Abs(cs * (height / 2))));
		int outWidth = 2 * cx, outHeight = 2 * cy;
		if (outWidth > 4096 || outHeight > 4096 || (long)outWidth * outHeight > 4_194_304) return false;
		var mask = new bool[outWidth, outHeight];
		var rgba = new uint[outWidth * outHeight];
		int sin16 = (int)(sn * 65536), cos16 = (int)(cs * 65536);
		for (int y = 0; y < outHeight; y++) {
			int sx = (width << 15) - cx * cos16 - (y - cy) * sin16;
			int sy = (height << 15) - cx * sin16 + (y - cy) * cos16;
			for (int x = 0; x < outWidth; x++, sx += cos16, sy += sin16) {
				int sourceX = sx >> 16, sourceY = sy >> 16;
				if ((uint)sourceX >= width || (uint)sourceY >= height || !source.Mask[sourceX, sourceY]) continue;
				mask[x, y] = true;
				rgba[y * outWidth + x] = source.Rgba[sourceY * width + sourceX];
			}
		}
		result = new(mask, rgba, Vector2.Zero);
		return true;
	}

	/// <summary>Crop the frame before resampling: neighbouring atlas frames never become corpse material.</summary>
	public static bool TryMake(PngImage image, RectAnimation animation, int frame, Vector2 anchor, Vector2 scale, out Pixels result)
	{
		result = default;
		if (image == null || !float.IsFinite(scale.X) || !float.IsFinite(scale.Y) || scale.X == 0 || scale.Y == 0 ||
			!float.IsFinite(anchor.X) || !float.IsFinite(anchor.Y)) return false;
		var rect = animation is { FrameWidth: > 0, FrameHeight: > 0 }
			? animation.Frame(Math.Clamp(frame, 0, animation.FrameCount - 1))
			: (X: 0, Y: 0, W: image.Width, H: image.Height);
		float sx = MathF.Abs(scale.X), sy = MathF.Abs(scale.Y);
		double scaledWidth = Math.Ceiling(rect.W * (double)sx), scaledHeight = Math.Ceiling(rect.H * (double)sy);
		// Bound allocations from dynamically modified component fields before casting dimensions to integers.
		if (scaledWidth < 1 || scaledHeight < 1 || scaledWidth > 4096 || scaledHeight > 4096 ||
			scaledWidth * scaledHeight > 4_194_304) return false;
		int width = (int)scaledWidth, height = (int)scaledHeight;
		var mask = new bool[width, height];
		var rgba = new uint[width * height];
		bool any = false;
		for (int y = 0; y < height; y++) {
			int sourceY = (int)MathF.Floor((y + .5f) / sy);
			if (sourceY >= rect.H) continue;
			if (scale.Y < 0) sourceY = rect.H - 1 - sourceY;
			sourceY += rect.Y;
			if ((uint)sourceY >= image.Height) continue;
			for (int x = 0; x < width; x++) {
				int sourceX = (int)MathF.Floor((x + .5f) / sx);
				if (sourceX >= rect.W) continue;
				if (scale.X < 0) sourceX = rect.W - 1 - sourceX;
				sourceX += rect.X;
				if ((uint)sourceX >= image.Width) continue;
				uint pixel = image.GetPixel(sourceX, sourceY);
				if (pixel >> 24 == 0) continue;
				mask[x, y] = true;
				rgba[y * width + x] = pixel;
				any = true;
			}
		}
		if (!any) return false;
		result = new(mask, rgba, new((scale.X < 0 ? rect.W - anchor.X : anchor.X) * sx,
			(scale.Y < 0 ? rect.H - anchor.Y : anchor.Y) * sy));
		return true;
	}
}
