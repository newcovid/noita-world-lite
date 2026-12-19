using System;
using System.Collections;
using System.Collections.Generic;

namespace NoitaWorld.Core.WorldGen;

public readonly record struct SkyIslandBounds(int X, int Y, int Width, int Height);

/// <summary>Bounds of actual sky structures connected to a cloud or house seed, including their enclosed air.</summary>
public sealed class SkyIslandProtection
{
	private readonly BitArray _mask;
	private readonly int _width, _height;
	public IReadOnlyList<SkyIslandBounds> Bounds { get; }
	public bool Contains(int x, int y) => x >= 0 && x < _width && y >= 0 && y < _height && _mask[y * _width + x];

	private SkyIslandProtection(int width, int height, List<SkyIslandBounds> bounds)
	{
		_width = width; _height = height; Bounds = bounds;
		_mask = new BitArray(checked(width * height));
		foreach (var b in bounds)
			for (int y = b.Y; y < b.Y + b.Height; y++)
				for (int x = b.X; x < b.X + b.Width; x++) _mask[y * width + x] = true;
	}

	public static SkyIslandProtection Find(int width, int height, Func<int, int, bool> seed, Func<int, int, bool> occupied)
	{
		if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
		var seen = new BitArray(checked(width * height));
		var queue = new Queue<(int x, int y)>();
		var bounds = new List<SkyIslandBounds>();
		for (int y = 0; y < height; y++)
			for (int x = 0; x < width; x++) {
				if (seen[y * width + x] || !seed(x, y) || !occupied(x, y)) continue;
				int left = x, right = x, top = y, bottom = y;
				seen[y * width + x] = true;
				queue.Enqueue((x, y));
				while (queue.Count > 0) {
					var at = queue.Dequeue();
					left = Math.Min(left, at.x); right = Math.Max(right, at.x);
					top = Math.Min(top, at.y); bottom = Math.Max(bottom, at.y);
					for (int dy = -1; dy <= 1; dy++)
						for (int dx = -1; dx <= 1; dx++) {
							int px = at.x + dx, py = at.y + dy;
							if (px < 0 || px >= width || py < 0 || py >= height || seen[py * width + px] || !occupied(px, py)) continue;
							seen[py * width + px] = true;
							queue.Enqueue((px, py));
						}
				}
				// A small clear margin keeps adjoining Noita ground out of a house doorway or lake bank.
				left = Math.Max(0, left - 2); top = Math.Max(0, top - 2);
				right = Math.Min(width - 1, right + 2); bottom = Math.Min(height - 1, bottom + 2);
				bounds.Add(new SkyIslandBounds(left, top, right - left + 1, bottom - top + 1));
			}
		return new SkyIslandProtection(width, height, bounds);
	}
}
