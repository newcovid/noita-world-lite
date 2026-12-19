using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.World;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using Terraria;
using Terraria.ID;
using BitOperations = System.Numerics.BitOperations;

namespace NoitaWorld.Content.Rendering;

/// <summary>Local sky exposure. Red is filtered light, green is the direct opening and blue packs the raw coarse light.</summary>
internal sealed class NoitaSkylight(GraphicsDevice device) : IDisposable
{
	private const int Size = CellChunk.Size;
	private const int TileSide = WorldScale.NoitaPixelsPerTile;
	private const int Pixel = WorldScale.WorldPixelsPerNoitaPixel;
	private const int RefreshPeriod = 12;
	private const int MaxSamples = 1_048_576;
	private const float Attenuation = 0.0014453f;
	private const float SkyOffsetY = 55f, GrainOffsetY = 56f, SideLightWeight = 0.25f, TemporalBlend = 0.15f;

	private sealed class Column(int rows)
	{
		internal readonly float[] Raw = new float[rows];
		internal readonly float[] Shown = new float[rows];
		internal readonly int[] FirstSurface = new int[Size];
		internal ulong Unseen;
		internal int Scanned;
	}

	private Column[] _columns = Array.Empty<Column>();
	private int _tilesX, _tilesY, _rows;
	private uint _frame;
	private Texture2D _texture;
	private Color[] _pixels = Array.Empty<Color>();
	private float[] _filtered = Array.Empty<float>();
	private byte[] _grain = Array.Empty<byte>();
	private int[] _visibleSurfaces = Array.Empty<int>();
	private Point? _textureOrigin;
	private float _textureSkyOffset;
	private Rectangle _textureGrainBounds;

	/// <summary>Sample in scene coordinates at sceneUV * uvTransform.xy + uvTransform.zw.</summary>
	internal Texture2D Render(int width, int height, Matrix worldToScreen, out Vector4 uvTransform, out Vector4 grainUv,
		bool reduced = false, bool grain = false)
	{
		uvTransform = default;
		grainUv = default;
		if (width <= 0 || height <= 0 || Main.maxTilesX <= 0 || Main.maxTilesY <= 0
			|| MathF.Abs(worldToScreen.M12) > 0.0001f || MathF.Abs(worldToScreen.M21) > 0.0001f)
			return null;

		Matrix inverse = Matrix.Invert(worldToScreen);
		Vector2 first = Vector2.Transform(Vector2.Zero, inverse);
		Vector2 last = Vector2.Transform(new Vector2(width, height), inverse);
		Vector2 min = Vector2.Min(first, last), max = Vector2.Max(first, last);
		Vector2 span = (max - min) / Pixel;
		if (!float.IsFinite(min.X) || !float.IsFinite(min.Y) || !float.IsFinite(span.X) || !float.IsFinite(span.Y)
			|| span.X > MaxSamples || span.Y > MaxSamples)
			return null;
		int w = (int)MathF.Ceiling(span.X) + 3, h = (int)MathF.Ceiling(span.Y) + 3;
		Rectangle grainBounds = default;
		if (grain) {
			float virtualWidth = MathF.Max(1f, MathF.Round(span.X));
			Vector2 range = new(MathF.CopySign(virtualWidth, last.X - first.X),
				MathF.CopySign(virtualWidth * height / width, last.Y - first.Y));
			Vector2 center = (first + last) / (2f * Pixel);
			// Native skylight uses a one-pixel phase and centers both axes on the virtual width.
			Vector2 grainFirst = (center + new Vector2(1f - range.X * 0.5f,
				GrainOffsetY - virtualWidth * 0.5f - Math.Min(range.Y, 0f))) / Size;
			Vector2 grainRange = range / Size;
			Vector2 grainLast = grainFirst + grainRange;
			Vector2 lo = Vector2.Min(grainFirst, grainLast), hi = Vector2.Max(grainFirst, grainLast);
			// The Perlin shift reaches 0.8 of a coarse cell. Keep the adjacent interpolation nodes in the packed region.
			int bx = (int)MathF.Floor(lo.X) - 2, by = (int)MathF.Floor(lo.Y) - 2;
			grainBounds = new Rectangle(bx, by, (int)MathF.Floor(hi.X) + 3 - bx, (int)MathF.Floor(hi.Y) + 3 - by);
			w = Math.Max(w, grainBounds.Width);
			h = Math.Max(h, grainBounds.Height);
			grainUv = new Vector4(grainRange.X / w, grainRange.Y / h,
				(grainFirst.X - bx) / w, (grainFirst.Y - by) / h);
		}
		if ((long)w * h > MaxSamples)
			return null;
		int x0 = (int)MathF.Floor(min.X / Pixel) - 1, y0 = (int)MathF.Floor(min.Y / Pixel) - 1;
		Vector2 origin = new(x0 * (float)Pixel, y0 * (float)Pixel);
		Vector2 extent = new(w * (float)Pixel, h * (float)Pixel);
		uvTransform = new Vector4((last.X - first.X) / extent.X, (last.Y - first.Y) / extent.Y,
			(first.X - origin.X) / extent.X, (first.Y - origin.Y) / extent.Y);

		EnsureWorld();
		_frame++;
		// Noita's final pass centers both axes on its virtual width and adds 55 pixels to Y.
		// Use the host aspect in that projection, keeping the direct roof mask at the actual world position.
		float skyOffset = SkyOffsetY - CellWorld.ViewWidth * (1f - (float)height / width) * 0.5f;
		float skyY0 = y0 - Size / 2 + 0.5f + skyOffset;
		int left = (x0 - Size / 2) >> CellChunk.Bits, top = (int)MathF.Floor(skyY0) >> CellChunk.Bits;
		int right = ((x0 + w - 1 - Size / 2) >> CellChunk.Bits) + 1;
		int bottom = ((int)MathF.Floor(skyY0 + h - 1) >> CellChunk.Bits) + 1;
		if (grain) {
			left = Math.Min(left, grainBounds.Left);
			top = Math.Min(top, grainBounds.Top);
			right = Math.Max(right, grainBounds.Right - 1);
			bottom = Math.Max(bottom, grainBounds.Bottom - 1);
		}
		int directBottom = (y0 + h - 1) >> CellChunk.Bits;
		bool coarseChanged = PrepareCoarse(left, top, right, bottom, directBottom, reduced);
		bool grainChanged = PrepareGrain(grainBounds);
		PrepareTexture(w, h);
		bool surfacesChanged = ReadVisibleSurfaces(x0, w);
		Point originCell = new(x0, y0);
		if (coarseChanged || grainChanged || surfacesChanged || _textureOrigin != originCell || _textureSkyOffset != skyOffset) {
			WritePixels(x0, y0, w, h, left, top, right - left + 1, skyY0);
			for (int y = 0; y < grainBounds.Height; y++)
				for (int x = 0; x < grainBounds.Width; x++)
					_pixels[y * w + x].B = _grain[y * grainBounds.Width + x];
			_texture.SetData(_pixels);
			_textureOrigin = originCell;
			_textureSkyOffset = skyOffset;
			_textureGrainBounds = grainBounds;
		}
		return _texture;
	}

	private void EnsureWorld()
	{
		if (_tilesX == Main.maxTilesX && _tilesY == Main.maxTilesY)
			return;
		_tilesX = Main.maxTilesX;
		_tilesY = Main.maxTilesY;
		int tiles = CellChunk.TilesPerSide;
		_columns = new Column[(_tilesX + tiles - 1) / tiles];
		_rows = (_tilesY + tiles - 1) / tiles;
	}

	private bool PrepareCoarse(int left, int top, int right, int bottom, int directBottom, bool reduced)
	{
		CellWorld cells = MatterSystem.World ?? ClientMatter.World;
		bool remote = Main.netMode == NetmodeID.MultiplayerClient;
		int needed = Math.Clamp(Math.Max(bottom + 2, directBottom + 1), 0, _rows);
		for (int x = Math.Max(left - 3, 0); x <= Math.Min(right + 3, _columns.Length - 1); x++)
			UpdateColumn(x, needed, cells, remote);

		for (int y = Math.Max(top - 1, 0); y <= Math.Min(bottom + 1, _rows - 1); y++) {
			for (int x = Math.Max(left - 1, 0); x <= Math.Min(right + 1, _columns.Length - 1); x++) {
				Column column = _columns[x];
				float sides = Raw(x - 2, y) + Raw(x - 1, y) + Raw(x + 1, y) + Raw(x + 2, y);
				float light = Math.Max(column.Raw[y], sides * SideLightWeight);
				float previous = column.Shown[y];
				column.Shown[y] = float.IsNaN(previous) ? light : previous + (light - previous) * TemporalBlend;
			}
		}

		int stride = right - left + 1;
		int count = stride * (bottom - top + 1);
		if (_filtered.Length < count)
			_filtered = new float[count];
		bool changed = false;
		for (int y = top; y <= bottom; y++) {
			for (int x = left; x <= right; x++) {
				float filtered = Shown(x, y);
				if (!reduced) {
					float axial = Shown(x - 1, y) + Shown(x + 1, y) + Shown(x, y - 1) + Shown(x, y + 1);
					filtered = (filtered + axial * 0.25f) * 0.5f;
				}
				int i = x - left + (y - top) * stride;
				changed |= filtered != _filtered[i];
				_filtered[i] = filtered;
			}
		}
		return changed;
	}

	private float Raw(int x, int y) => (uint)x < (uint)_columns.Length ? _columns[x].Raw[y] : 0f;

	private float Shown(int x, int y)
	{
		if ((uint)x >= (uint)_columns.Length || y >= _rows)
			return 0f;
		return y < 0 ? 1f : _columns[x].Shown[y];
	}

	private bool PrepareGrain(Rectangle bounds)
	{
		int count = bounds.Width * bounds.Height;
		if (_grain.Length < count)
			_grain = new byte[count];
		bool changed = _textureGrainBounds != bounds;
		for (int y = 0; y < bounds.Height; y++)
			for (int x = 0; x < bounds.Width; x++) {
				byte raw = (byte)(Shown(bounds.Left + x, bounds.Top + y) * 255f + 0.5f);
				int i = y * bounds.Width + x;
				changed |= raw != _grain[i];
				_grain[i] = raw;
			}
		return changed;
	}

	private void UpdateColumn(int x, int needed, CellWorld cells, bool remote)
	{
		Column column = _columns[x];
		if (column == null) {
			_columns[x] = column = new Column(_rows);
			Array.Fill(column.Shown, float.NaN);
			ResetColumn(x, column);
		}
		else if (_frame % RefreshPeriod == x % RefreshPeriod) {
			ResetColumn(x, column);
		}

		float light = column.Scanned > 0 ? column.Raw[column.Scanned - 1] : 1f;
		while (column.Scanned < needed) {
			int y = column.Scanned;
			if (light <= 0f && column.Unseen == 0) {
				Array.Clear(column.Raw, y, _rows - y);
				column.Scanned = _rows;
				break;
			}
			int count = CountBlock(x, y, column, cells, remote);
			int occupancy = Math.Max(0, count / 16 - 1);
			light = Math.Max(0f, light - occupancy * Attenuation);
			column.Raw[column.Scanned++] = light;
		}
	}

	private void ResetColumn(int x, Column column)
	{
		int valid = Math.Min(Size, _tilesX * TileSide - x * Size);
		column.Unseen = ulong.MaxValue >> (Size - valid);
		Array.Fill(column.FirstSurface, int.MaxValue);
		column.Scanned = 0;
	}

	private int CountBlock(int x, int y, Column column, CellWorld cells, bool remote)
	{
		const int tiles = CellChunk.TilesPerSide;
		int tx0 = x * tiles, ty0 = y * tiles;
		int right = Math.Min(tx0 + tiles, _tilesX), bottom = Math.Min(ty0 + tiles, _tilesY);
		CellChunk chunk = cells?.GetChunk(x, y);
		// Reading Mat on a compacted chunk would inflate its simulation storage just to draw an overlay.
		ushort[] mat = chunk is { Population: > 0, IsCompacted: false } ? chunk.Mat : null;
		int count = 0;
		for (int ty = ty0; ty < bottom; ty++) {
			for (int tx = tx0; tx < right; tx++) {
				bool loaded = !remote || Main.sectionManager.TileLoaded(tx, ty);
				// Until a section arrives, keep open sky above the host surface and do not light unseen underground.
				ulong solid = loaded ? TileSolids.SolidMask(tx, ty, out _) : ty < Main.worldSurface ? 0 : WorldScale.FullTileMask;
				// Native cells attenuate the coarse map, without an additional vertical ray shadow. Settling into a host tile
				// must keep that lighting ownership; ordinary host terrain keeps its roof mask.
				ulong direct = loaded && NoitaTileData.MaterialAt(tx, ty) != 0 ? 0 : solid;
				int lx = (tx - tx0) * TileSide, ly = (ty - ty0) * TileSide;
				ulong occupied = solid;
				if (mat != null && loaded && (solid != WorldScale.FullTileMask || direct != 0)) {
					for (int bit = 0; bit < WorldScale.TileArea; bit++) {
						int i = lx + (bit & WorldScale.TileMask) + (ly + (bit >> WorldScale.TileBits)) * Size;
						ushort material = mat[i];
						if (material == 0)
							continue;
						ulong flag = 1UL << bit;
						occupied |= flag;
						direct &= ~flag;
					}
				}
				int filled = BitOperations.PopCount(occupied);
				if (loaded && filled < WorldScale.TileArea) {
					byte amount = Main.tile[tx, ty].LiquidAmount;
					if (remote)
						ClientMatter.ShownLiquid(tx, ty, out amount);
					filled += Math.Min(WorldScale.TileArea - filled, HostLiquid.Cells(amount));
				}
				count += filled;
				if (direct != 0 && ((column.Unseen >> lx) & WorldScale.TileRowMask) != 0)
					MarkFirstSurface(column, direct, lx, ty * TileSide);
			}
		}
		return count;
	}

	private static void MarkFirstSurface(Column column, ulong solid, int x, int y)
	{
		for (int dy = 0; dy < TileSide; dy++) {
			ulong hit = ((solid >> (dy * TileSide)) & WorldScale.TileRowMask) << x & column.Unseen;
			column.Unseen &= ~hit;
			while (hit != 0) {
				int columnIndex = BitOperations.TrailingZeroCount(hit);
				column.FirstSurface[columnIndex] = y + dy;
				hit &= hit - 1;
			}
		}
	}

	private void PrepareTexture(int width, int height)
	{
		if (_texture != null && _texture.Width == width && _texture.Height == height)
			return;
		_texture?.Dispose();
		_texture = new Texture2D(device, width, height);
		_pixels = new Color[width * height];
		_visibleSurfaces = new int[width];
		_textureOrigin = null;
	}

	private bool ReadVisibleSurfaces(int x0, int width)
	{
		int worldWidth = _tilesX * TileSide;
		bool changed = false;
		for (int x = 0; x < width; x++) {
			int px = x0 + x;
			int surface = (uint)px < (uint)worldWidth
				? _columns[px >> CellChunk.Bits].FirstSurface[px & CellChunk.Mask] : int.MinValue;
			changed |= surface != _visibleSurfaces[x];
			_visibleSurfaces[x] = surface;
		}
		return changed;
	}

	private void WritePixels(int x0, int y0, int w, int h, int left, int top, int stride, float skyY0)
	{
		int worldHeight = _tilesY * TileSide;
		for (int y = 0; y < h; y++) {
			int py = y + y0;
			float gy = y + skyY0;
			int blockY = (int)MathF.Floor(gy) >> CellChunk.Bits;
			int row = (blockY - top) * stride;
			float fy = (gy - blockY * Size) / Size;
			for (int x = 0; x < w; x++) {
				int px = x + x0, gx = px - Size / 2;
				int i = row + (gx >> CellChunk.Bits) - left;
				float fx = ((gx & CellChunk.Mask) + 0.5f) / Size;
				float a = MathHelper.Lerp(_filtered[i], _filtered[i + 1], fx);
				float b = MathHelper.Lerp(_filtered[i + stride], _filtered[i + stride + 1], fx);
				float sky = MathHelper.Lerp(a, b, fy);
				bool direct = py < worldHeight && py <= _visibleSurfaces[x];
				_pixels[x + y * w] = new Color((byte)(sky * 255f + 0.5f), direct ? (byte)255 : (byte)0, (byte)0, (byte)255);
			}
		}
	}

	internal void Reset()
	{
		_columns = Array.Empty<Column>();
		_tilesX = _tilesY = _rows = 0;
		_frame = 0;
		_textureOrigin = null;
		_textureGrainBounds = default;
	}

	public void Dispose()
	{
		Reset();
		_texture?.Dispose();
		_texture = null;
		_pixels = Array.Empty<Color>();
		_filtered = Array.Empty<float>();
		_grain = Array.Empty<byte>();
	}
}
