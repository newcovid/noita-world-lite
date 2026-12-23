using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.Physics;

/// <summary>A native collapse image cut from the terrain round its upward ray hit.</summary>
public sealed record GroundCollapse(int X, int Y, bool[,] Pixels, Dictionary<(int x, int y), ulong> Tiles)
{
	public const int MaxRaySteps = 1024;
	public const int LoosenSectors = 32;
	private static readonly (int dx, int dy)[] CardinalNeighbours = [(-1, 0), (1, 0), (0, -1), (0, 1)];

	/// <summary>Pixel-level terrain cutout and its 1-px four-neighbour release border.</summary>
	public sealed record PixelCutout(int X, int Y, bool[,] Pixels, int Count, List<(int X, int Y)> Border);

	/// <summary>One four-connected island trimmed to its tight opaque bounding box.</summary>
	public sealed record TrimmedIsland(int OffsetX, int OffsetY, bool[,] Pixels, int Count);

	public static bool Allowed(bool nativeGround, float durability, float maximum, bool canKill, bool canExplode) =>
		durability <= maximum && canKill && (nativeGround || canExplode);

	public static Vector2? Trace(Vector2 start, Vector2 end, Func<int, int, ulong> terrain) =>
		TracePixel(start, end, (x, y) =>
			(terrain(x >> WorldScale.TileBits, y >> WorldScale.TileBits) &
				(1UL << ((y & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (x & WorldScale.TileMask)))) != 0);

	/// <summary>
	/// Walks pixel-by-pixel from <paramref name="start"/> towards <paramref name="end"/> starting at step 1
	/// (passing through ineligible cells, capped at <paramref name="maxSteps"/>).
	/// </summary>
	public static Vector2? TracePixel(Vector2 start, Vector2 end, Func<int, int, bool> solid, int maxSteps = MaxRaySteps)
	{
		Vector2 delta = end - start;
		float distSq = delta.LengthSquared();
		int limit = (int)(distSq + 0.5f);
		if (limit <= 0) {
			int ex = (int)MathF.Floor(end.X), ey = (int)MathF.Floor(end.Y);
			return solid(ex, ey) ? new Vector2(ex, ey) : null;
		}
		float dist = MathF.Sqrt(distSq);
		Vector2 dir = dist > 0f ? delta / dist : Vector2.Zero;
		float px = start.X, py = start.Y;
		for (int step = 1; step <= maxSteps; step++) {
			px += dir.X;
			py += dir.Y;
			int x = (int)MathF.Floor(px), y = (int)MathF.Floor(py);
			if (solid(x, y))
				return new Vector2(x, y);
			float dx = px - start.X, dy = py - start.Y;
			if (dx * dx + dy * dy >= limit)
				break;
		}
		return null;
	}

	/// <summary>
	/// Branch-1 surface ray: stops at the first solid/platform/rigid obstacle along the ray and succeeds only if
	/// that first hit pixel itself is eligible for loosening (never penetrates walls or hard rock to loosen behind them).
	/// </summary>
	public static Vector2? TraceSurfaceThenCheck(Vector2 start, Vector2 end, Func<int, int, bool> surfaceObstacle, Func<int, int, bool> eligible, int maxSteps = MaxRaySteps)
	{
		var hit = TracePixel(start, end, surfaceObstacle, maxSteps);
		if (hit == null)
			return null;
		return eligible((int)hit.Value.X, (int)hit.Value.Y) ? hit : null;
	}

	/// <summary>
	/// Resolves a native tile pixel colour without turning a zero texture sentinel into opaque black:
	/// non-zero alpha <paramref name="shownPixel"/> wins (preserving stains/scorches), otherwise falls back to
	/// <paramref name="materialCellColour"/> and finally <paramref name="fallbackColour"/>.
	/// </summary>
	public static uint ResolveNativePixelColour(uint shownPixel, uint materialCellColour, uint fallbackColour)
	{
		if ((shownPixel >> 24) != 0)
			return shownPixel | 0xFF000000;
		if ((materialCellColour >> 24) != 0)
			return materialCellColour | 0xFF000000;
		return fallbackColour | 0xFF000000;
	}

	/// <summary>
	/// Builds the 32-sector irregular patch loosened by LooseGroundComponent branch 1:
	/// each sector draws an integer radius threshold in [<paramref name="minRadius"/>, <paramref name="maxRadius"/>]
	/// from the engine 15-bit stream and includes cells satisfying dx² + dy² ≤ sectorThreshold.
	/// </summary>
	public static List<(int X, int Y)> BuildLoosenPatch(int centerX, int centerY, int minRadius, int maxRadius, Func<int> rollEngine15)
	{
		var points = new List<(int X, int Y)>();
		if (maxRadius < 0 || rollEngine15 == null)
			return points;
		int minR = Math.Max(0, minRadius);
		int maxR = Math.Max(minR, maxRadius);
		int span = maxR - minR + 1;
		Span<int> sectors = stackalloc int[LoosenSectors];
		for (int i = 0; i < LoosenSectors; i++) {
			int roll = rollEngine15() & 0x7fff;
			sectors[i] = minR + roll % span;
		}
		int bound = Math.Min((int)MathF.Ceiling(MathF.Sqrt(maxR)), maxR);
		for (int dy = -bound; dy <= bound; dy++) {
			int dy2 = dy * dy;
			for (int dx = -bound; dx <= bound; dx++) {
				int distSq = dx * dx + dy2;
				if (distSq > maxR)
					continue;
				int sector;
				if (distSq == 0) {
					sector = 0;
				}
				else {
					float angle = MathF.Atan2(dy, dx);
					if (angle < 0f)
						angle += MathF.Tau;
					sector = Math.Clamp((int)(angle / MathF.Tau * LoosenSectors), 0, LoosenSectors - 1);
				}
				if (distSq <= sectors[sector])
					points.Add((centerX + dx, centerY + dy));
			}
		}
		return points;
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

	/// <summary>
	/// Cuts opaque image pixels centred on (<paramref name="hitX"/>, <paramref name="hitY"/>) against an arbitrary
	/// pixel-level predicate (covering both host tiles and loose-matter solids), and collects the unique 1-px
	/// four-neighbour release border around the cut pixels so detached rigid bodies have clearance from surrounding ground.
	/// </summary>
	public static PixelCutout CutPixels(PngImage image, int hitX, int hitY, Func<int, int, bool> eligible, Func<int, int, bool> borderEligible = null)
	{
		int w = image.Width, h = image.Height;
		int x0 = hitX - w / 2, y0 = hitY - h / 2;
		var pixels = new bool[w, h];
		int count = 0;
		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++) {
				if (image.Alpha(x, y) == 0)
					continue;
				if (!eligible(x0 + x, y0 + y))
					continue;
				pixels[x, y] = true;
				count++;
			}
		var border = new List<(int X, int Y)>();
		if (count == 0)
			return new(x0, y0, pixels, 0, border);
		borderEligible ??= eligible;
		var seen = new bool[w + 2, h + 2];
		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++) {
				if (!pixels[x, y])
					continue;
				for (int n = 0; n < CardinalNeighbours.Length; n++) {
					var (ox, oy) = CardinalNeighbours[n];
					int nx = x + ox, ny = y + oy;
					if ((uint)nx < (uint)w && (uint)ny < (uint)h && pixels[nx, ny])
						continue;
					if (seen[nx + 1, ny + 1])
						continue;
					seen[nx + 1, ny + 1] = true;
					int wx = x0 + nx, wy = y0 + ny;
					if (borderEligible(wx, wy))
						border.Add((wx, wy));
				}
			}
		return new(x0, y0, pixels, count, border);
	}

	/// <summary>Trims an island mask to its tight non-empty bounding box.</summary>
	public static TrimmedIsland TrimIsland(bool[,] piece)
	{
		int w = piece.GetLength(0), h = piece.GetLength(1);
		int minX = w, minY = h, maxX = -1, maxY = -1, count = 0;
		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++) {
				if (!piece[x, y])
					continue;
				if (x < minX) minX = x;
				if (x > maxX) maxX = x;
				if (y < minY) minY = y;
				if (y > maxY) maxY = y;
				count++;
			}
		if (count == 0)
			return null;
		int tw = maxX - minX + 1, th = maxY - minY + 1;
		var trimmed = new bool[tw, th];
		for (int y = 0; y < th; y++)
			for (int x = 0; x < tw; x++)
				trimmed[x, y] = piece[minX + x, minY + y];
		return new(minX, minY, trimmed, count);
	}

	/// <summary>
	/// Prepares an image for Lua <c>LooseChunk(x, y, image_filename, max_durability)</c>:
	/// images 100 px or wider/taller are trimmed to their opaque alpha bounding box while preserving top-left alignment.
	/// </summary>
	public static (PngImage Image, int OffsetX, int OffsetY)? PrepareLuaChunkImage(PngImage source)
	{
		if (source == null || source.Width <= 0 || source.Height <= 0)
			return null;
		if (source.Width < 100 && source.Height < 100)
			return (source, 0, 0);
		int w = source.Width, h = source.Height;
		int minX = w, minY = h, maxX = -1, maxY = -1;
		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++) {
				if (source.Alpha(x, y) == 0)
					continue;
				if (x < minX) minX = x;
				if (x > maxX) maxX = x;
				if (y < minY) minY = y;
				if (y > maxY) maxY = y;
			}
		if (minX > maxX || minY > maxY)
			return null;
		int tw = maxX - minX + 1, th = maxY - minY + 1;
		var rgba = new byte[tw * th * 4];
		for (int y = 0; y < th; y++)
			Buffer.BlockCopy(source.Rgba, ((minY + y) * w + minX) * 4, rgba, y * tw * 4, tw * 4);
		return (new PngImage(tw, th, rgba), minX, minY);
	}

	/// <summary>Resolves <c>$[min-max]</c> variant tokens using the engine 15-bit random stream.</summary>
	public static string ResolveVariantPath(string path, Func<int> rollEngine15)
	{
		if (string.IsNullOrEmpty(path))
			return path;
		int at = path.IndexOf("$[", StringComparison.Ordinal);
		if (at < 0)
			return path;
		var sb = new StringBuilder(path.Length);
		int cursor = 0;
		while (at >= 0) {
			sb.Append(path, cursor, at - cursor);
			int minStart = at + 2, dash = minStart;
			while (dash < path.Length && char.IsAsciiDigit(path[dash]))
				dash++;
			if (dash > minStart && dash < path.Length && path[dash] == '-') {
				int maxStart = dash + 1, close = maxStart;
				while (close < path.Length && char.IsAsciiDigit(path[close]))
					close++;
				if (close > maxStart && close < path.Length && path[close] == ']' &&
					int.TryParse(path.AsSpan(minStart, dash - minStart), out int min) &&
					int.TryParse(path.AsSpan(maxStart, close - maxStart), out int max) &&
					max >= min) {
					long span = (long)max - min + 1L;
					int pick = (int)(min + (((rollEngine15?.Invoke() ?? 0) & 0x7fff) % span));
					sb.Append(pick);
					cursor = close + 1;
					at = path.IndexOf("$[", cursor, StringComparison.Ordinal);
					continue;
				}
			}
			sb.Append("$[");
			cursor = at + 2;
			at = path.IndexOf("$[", cursor, StringComparison.Ordinal);
		}
		sb.Append(path, cursor, path.Length - cursor);
		return sb.ToString();
	}
}
