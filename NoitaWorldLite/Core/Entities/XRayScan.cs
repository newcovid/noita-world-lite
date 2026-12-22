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

	/// <summary>
	/// Clips the live zoom-adjusted camera viewport (plus <paramref name="offScreenRangePixels"/> and
	/// <paramref name="extraMarginTiles"/>) to the <c>TileLightScanner.ExportTo</c> area so 28–45 tile offscreen lighting
	/// rings outside Terraria's tile/wall render caches are not needlessly lit and drawn.
	/// </summary>
	public static void ComputeViewportTileBounds(
		float screenX, float screenY, int screenWidth, int screenHeight,
		float zoomX, float zoomY, int offScreenRangePixels,
		int areaX, int areaY, int areaWidth, int areaHeight,
		out int lx0, out int ly0, out int lx1, out int ly1,
		int extraMarginTiles = 4)
	{
		if (areaWidth <= 0 || areaHeight <= 0 || screenWidth <= 0 || screenHeight <= 0 ||
			!float.IsFinite(screenX) || !float.IsFinite(screenY)) {
			lx0 = ly0 = 1;
			lx1 = ly1 = 0;
			return;
		}
		float zx = float.IsFinite(zoomX) && zoomX > 0.01f ? zoomX : 1f;
		float zy = float.IsFinite(zoomY) && zoomY > 0.01f ? zoomY : 1f;
		float halfW = screenWidth * 0.5f / zx;
		float halfH = screenHeight * 0.5f / zy;
		float cx = screenX + screenWidth * 0.5f;
		float cy = screenY + screenHeight * 0.5f;
		int pad = Math.Max(0, offScreenRangePixels);
		int margin = Math.Max(0, extraMarginTiles);

		float minWorldX = MathF.Min(screenX, cx - halfW) - pad;
		float maxWorldX = MathF.Max(screenX + screenWidth, cx + halfW) + pad;
		float minWorldY = MathF.Min(screenY, cy - halfH) - pad;
		float maxWorldY = MathF.Max(screenY + screenHeight, cy + halfH) + pad;

		int tx0 = (int)MathF.Floor(minWorldX / 16f) - margin;
		int ty0 = (int)MathF.Floor(minWorldY / 16f) - margin;
		int tx1 = (int)MathF.Ceiling(maxWorldX / 16f) + margin;
		int ty1 = (int)MathF.Ceiling(maxWorldY / 16f) + margin;

		lx0 = Math.Max(0, tx0 - areaX);
		ly0 = Math.Max(0, ty0 - areaY);
		lx1 = Math.Min(areaWidth - 1, tx1 - areaX);
		ly1 = Math.Min(areaHeight - 1, ty1 - areaY);
	}
}
