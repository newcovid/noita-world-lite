using System;

namespace NoitaWorld.Core.Entities;

/// <summary>A bounded, resumable visit of tile centres inside a reveal circle.</summary>
public sealed class XRayScan
{
	private readonly float _x, _y, _radiusSquared;
	private readonly int _left, _right, _bottom;
	private int _column, _row;
	public bool Complete => _row > _bottom || _left > _right;

	public XRayScan(float x, float y, float radius, int width, int height)
	{
		_x = x; _y = y; _radiusSquared = radius * radius;
		_left = _column = Math.Max(0, (int)MathF.Floor(x - radius));
		_right = Math.Min(width - 1, (int)MathF.Floor(x + radius));
		_row = Math.Max(0, (int)MathF.Floor(y - radius));
		_bottom = Math.Min(height - 1, (int)MathF.Floor(y + radius));
	}

	/// <summary>Budget counts every visited bounding-box cell, including cells outside the circle.</summary>
	public int Advance(int budget, Action<int, int> reveal)
	{
		int visited = 0;
		while (!Complete && visited < budget) {
			float dx = _column + 0.5f - _x, dy = _row + 0.5f - _y;
			if (dx * dx + dy * dy <= _radiusSquared) reveal(_column, _row);
			visited++;
			if (++_column > _right) { _column = _left; _row++; }
		}
		return visited;
	}
}

/// <summary>
/// Uniform brightness-floor lighting rules for All-Seeing Eye (both the <c>REMOVE_FOG_OF_WAR</c> perk viewport and the
/// <c>X_RAY</c> spell circle). Applied directly to Terraria's tile <c>LightMap</c> before blur so solid rock never
/// suffers exponential <c>0.56^n</c> checkerboard black patches while natural bright lights remain brighter.
/// </summary>
public static class XRayLightRules
{
	/// <summary>Uniform light-map floor (~0.96 screen brightness at default GlobalBrightness 1.2) inside revealed terrain.</summary>
	public const float BrightnessFloor = 0.80f;

	/// <summary>Smooth outer fade band (3 Terraria tiles) at the rim of an <c>X_RAY</c> spell circle.</summary>
	public const float EdgeFeatherWorldPixels = 48f;

	/// <summary>Computes the smoothstep brightness floor for a tile centre at (<paramref name="tileCenterX"/>, <paramref name="tileCenterY"/>).</summary>
	public static float CircleFloor(float tileCenterX, float tileCenterY, float sourceX, float sourceY, float radius)
	{
		if (!(radius > 0f) || !float.IsFinite(radius) || !float.IsFinite(tileCenterX) || !float.IsFinite(tileCenterY))
			return 0f;
		float dx = tileCenterX - sourceX, dy = tileCenterY - sourceY;
		float d2 = dx * dx + dy * dy;
		float r2 = radius * radius;
		if (d2 >= r2) return 0f;
		float inner = MathF.Max(0f, radius - EdgeFeatherWorldPixels);
		if (d2 <= inner * inner) return BrightnessFloor;
		float d = MathF.Sqrt(d2);
		float t = Math.Clamp((radius - d) / MathF.Max(1e-4f, radius - inner), 0f, 1f);
		return t * t * (3f - 2f * t) * BrightnessFloor;
	}

	/// <summary>Clips the world-pixel circle (<paramref name="sourceX"/>, <paramref name="sourceY"/>, <paramref name="radius"/>) to an inclusive tile rectangle.</summary>
	public static void ComputeCircleTileBounds(float sourceX, float sourceY, float radius,
		int minX, int minY, int maxX, int maxY,
		out int x0, out int y0, out int x1, out int y1)
	{
		if (!(radius > 0f) || !float.IsFinite(radius)) {
			x0 = y0 = 1;
			x1 = y1 = 0;
			return;
		}
		x0 = Math.Max(minX, (int)MathF.Floor((sourceX - radius) / 16f));
		y0 = Math.Max(minY, (int)MathF.Floor((sourceY - radius) / 16f));
		x1 = Math.Min(maxX, (int)MathF.Floor((sourceX + radius) / 16f));
		y1 = Math.Min(maxY, (int)MathF.Floor((sourceY + radius) / 16f));
	}
}
