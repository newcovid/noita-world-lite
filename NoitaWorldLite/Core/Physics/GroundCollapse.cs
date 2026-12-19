using System;
using System.Collections.Generic;
using System.Numerics;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.Physics;

/// <summary>A native collapse image cut from the terrain round its upward ray hit.</summary>
public sealed record GroundCollapse(int X, int Y, bool[,] Pixels, Dictionary<(int x, int y), ulong> Tiles)
{
	public static bool Allowed(bool nativeGround, float durability, float maximum, bool canKill, bool canExplode) =>
		durability <= maximum && (nativeGround || canKill && canExplode);

	public static Vector2? Trace(Vector2 start, Vector2 end, Func<int, int, ulong> terrain)
	{
		int steps = Math.Max(1, (int)MathF.Ceiling(Vector2.Distance(start, end)));
		for (int step = 0; step <= steps; step++) {
			Vector2 p = Vector2.Lerp(start, end, (float)step / steps);
			int x = (int)MathF.Floor(p.X), y = (int)MathF.Floor(p.Y);
			if ((terrain(x >> WorldScale.TileBits, y >> WorldScale.TileBits) & (1UL << ((y & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (x & WorldScale.TileMask)))) != 0) return new(x, y);
		}
		return null;
	}

	/// <summary>
	/// The image's pixels over the terrain, the image centred on the hit (vanilla, measured 2026-10-24: a ceiling piece
	/// loaded inside a 17 px rock band or under it cuts the band through, as wide as the image's middle rows).
	/// </summary>
	public static GroundCollapse Cut(PngImage image, int hitX, int hitY, Func<int, int, ulong> terrain)
	{
		int x0 = hitX - image.Width / 2, y0 = hitY - image.Height / 2;
		var pixels = new bool[image.Width, image.Height];
		var tiles = new Dictionary<(int x, int y), ulong>();
		var sampled = new Dictionary<(int x, int y), ulong>();
		for (int y = 0; y < image.Height; y++) for (int x = 0; x < image.Width; x++) {
			if (image.Alpha(x, y) == 0) continue;
			int wx = x0 + x, wy = y0 + y;
			var tile = (wx >> WorldScale.TileBits, wy >> WorldScale.TileBits);
			if (!sampled.TryGetValue(tile, out ulong ground)) sampled[tile] = ground = terrain(tile.Item1, tile.Item2);
			ulong bit = 1UL << ((wy & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (wx & WorldScale.TileMask));
			if ((ground & bit) == 0) continue;
			tiles[tile] = tiles.GetValueOrDefault(tile) | bit;
			pixels[x, y] = true;
		}
		return new(x0, y0, pixels, tiles);
	}
}
