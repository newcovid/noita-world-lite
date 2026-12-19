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
