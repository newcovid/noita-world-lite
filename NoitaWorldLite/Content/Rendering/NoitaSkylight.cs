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
	private const float ZeroByteThreshold = 0.499f / 255f;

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
	private Texture2D _texture, _zeroTexture;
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
		bool coarseChanged = PrepareCoarse(left, top, right, bottom, directBottom, reduced, out bool anyCoarse);
		bool grainChanged = PrepareGrain(grainBounds, out bool anyGrain);
		bool surfacesChanged = ReadVisibleSurfaces(x0, w, out int maxSurface);
		if (!anyCoarse && !anyGrain && (y0 > maxSurface || y0 >= _tilesY * TileSide)) {
			uvTransform = Vector4.Zero;
			if (grain)
				grainUv = new Vector4(0f, 0f, 0.5f, 0.5f);
			_textureOrigin = null;
			return EnsureZeroTexture();
		}
		PrepareTexture(w, h);
		Point originCell = new(x0, y0);
		if (coarseChanged || grainChanged || surfacesChanged || _textureOrigin != originCell || _textureSkyOffset != skyOffset) {
			WritePixels(x0, y0, w, h, left, top, right - left + 1, skyY0, maxSurface);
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

	private bool PrepareCoarse(int left, int top, int right, int bottom, int directBottom, bool reduced, out bool anyCoarse)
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
		anyCoarse = false;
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
				anyCoarse |= !(filtered < ZeroByteThreshold);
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

	private bool PrepareGrain(Rectangle bounds, out bool anyGrain)
	{
		int count = bounds.Width * bounds.Height;
		if (_grain.Length < count)
			_grain = new byte[count];
		bool changed = _textureGrainBounds != bounds;
		anyGrain = false;
		for (int y = 0; y < bounds.Height; y++)
			for (int x = 0; x < bounds.Width; x++) {
				byte raw = (byte)(Shown(bounds.Left + x, bounds.Top + y) * 255f + 0.5f);
				int i = y * bounds.Width + x;
				changed |= raw != _grain[i];
				_grain[i] = raw;
				anyGrain |= raw != 0;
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
		if (right <= tx0 || bottom <= ty0)
			return 0;

		bool singleSectionLoaded = !remote;
		if (remote) {
			bool singleSection = Netplay.GetSectionX(tx0) == Netplay.GetSectionX(right - 1) &&
				Netplay.GetSectionY(ty0) == Netplay.GetSectionY(bottom - 1);
			if (singleSection) {
				singleSectionLoaded = Main.sectionManager.TileLoaded(tx0, ty0);
				if (!singleSectionLoaded) {
					double surface = Main.worldSurface;
					int firstSolidY = surface <= ty0 ? ty0 : surface >= bottom ? bottom : (int)Math.Ceiling(surface);
					if (firstSolidY >= bottom)
						return 0;
					for (int tx = tx0; tx < right; tx++) {
						int lx = (tx - tx0) * TileSide;
						if (((column.Unseen >> lx) & WorldScale.TileRowMask) != 0)
							MarkFirstSurface(column, WorldScale.FullTileMask, lx, firstSolidY * TileSide);
					}
					return (bottom - firstSolidY) * (right - tx0) * WorldScale.TileArea;
				}
			}
		}

		CellChunk chunk = cells?.GetChunk(x, y);
		// Reading Mat on a compacted chunk would inflate its simulation storage just to draw an overlay.
		ushort[] mat = chunk is { Population: > 0, IsCompacted: false } ? chunk.Mat : null;
		NoitaTileData.Chunk noitaChunk = NoitaTileData.GetChunk(tx0 >> NoitaTileData.Bits, ty0 >> NoitaTileData.Bits);
		ushort[] noitaMat = noitaChunk?.Mat;
		ulong[] noitaPx = noitaChunk?.Px;
		bool predicting = TerrainPrediction.Simulating;
		ushort barrierType = TileSolids.BarrierType;
		int count = 0;

		if (!remote && mat == null && !predicting) {
			for (int tx = tx0; tx < right; tx++) {
				int lx = (tx - tx0) * TileSide;
				bool needDirect = ((column.Unseen >> lx) & WorldScale.TileRowMask) != 0;
				int noitaX = tx & NoitaTileData.ChunkMask;
				for (int ty = ty0; ty < bottom; ty++) {
					Tile t = Main.tile[tx, ty];
					if (!t.HasTile || t.IsActuated) {
						byte amount = t.LiquidAmount;
						if (amount != 0)
							count += HostLiquid.Cells(amount);
						continue;
					}
					ushort type = t.TileType;
					ulong solid;
					if (NoitaTileKinds.IsNoitaTile(type)) {
						int nIdx = ((ty & NoitaTileData.ChunkMask) << NoitaTileData.Bits) | noitaX;
						ushort m = noitaMat != null ? noitaMat[nIdx] : (ushort)0;
						World.NoitaTileKind kind = NoitaTileKinds.Of(m);
						if (kind is World.NoitaTileKind.Plant or World.NoitaTileKind.Cloud)
							solid = 0;
						else
							solid = m != 0 ? noitaPx[nIdx] : WorldScale.FullTileMask;
					}
					else if (!Main.tileSolid[type] || Main.tileSolidTop[type] || (barrierType != 0 && type == barrierType)) {
						solid = 0;
					}
					else if (GroundBites.TryGetBite(tx, ty, out ulong bite)) {
						solid = bite;
					}
					else {
						ulong open = NativeTerrainMasks.ForMatter(tx, ty, t);
						solid = GroundBites.ShapeMask(t) & ~(open != 0 && !CrystallizedAppearance.Draws(tx, ty) ? open : 0);
					}
					if (solid == WorldScale.FullTileMask) {
						count += WorldScale.TileArea;
						if (needDirect) {
							if (noitaMat == null || noitaMat[((ty & NoitaTileData.ChunkMask) << NoitaTileData.Bits) | noitaX] == 0) {
								MarkFirstSurface(column, WorldScale.FullTileMask, lx, ty * TileSide);
								needDirect = false;
							}
						}
						continue;
					}
					int filled = solid != 0 ? BitOperations.PopCount(solid) : 0;
					byte liq = t.LiquidAmount;
					if (liq != 0)
						filled += Math.Min(WorldScale.TileArea - filled, HostLiquid.Cells(liq));
					count += filled;
					if (solid != 0 && needDirect) {
						if (noitaMat == null || noitaMat[((ty & NoitaTileData.ChunkMask) << NoitaTileData.Bits) | noitaX] == 0) {
							MarkFirstSurface(column, solid, lx, ty * TileSide);
							needDirect = ((column.Unseen >> lx) & WorldScale.TileRowMask) != 0;
						}
					}
				}
			}
			return count;
		}

		for (int tx = tx0; tx < right; tx++) {
			int lx = (tx - tx0) * TileSide;
			bool needDirect = ((column.Unseen >> lx) & WorldScale.TileRowMask) != 0;
			int noitaX = tx & NoitaTileData.ChunkMask;
			for (int ty = ty0; ty < bottom; ty++) {
				bool loaded = singleSectionLoaded || Main.sectionManager.TileLoaded(tx, ty);
				// Until a section arrives, keep open sky above the host surface and do not light unseen underground.
				ulong solid = loaded ? TileSolids.SolidMaskOnly(tx, ty) : ty < Main.worldSurface ? 0 : WorldScale.FullTileMask;
				// Native cells attenuate the coarse map, without an additional vertical ray shadow. Settling into a host tile
				// must keep that lighting ownership; ordinary host terrain keeps its roof mask.
				ulong direct = needDirect && solid != 0 && (!loaded || noitaMat == null || noitaMat[((ty & NoitaTileData.ChunkMask) << NoitaTileData.Bits) | noitaX] == 0) ? solid : 0;
				ulong occupied = solid;
				if (mat != null && loaded && (solid != WorldScale.FullTileMask || direct != 0)) {
					int ly = (ty - ty0) * TileSide;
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
				int filled = occupied == WorldScale.FullTileMask ? WorldScale.TileArea : occupied != 0 ? BitOperations.PopCount(occupied) : 0;
				if (loaded && filled < WorldScale.TileArea) {
					byte amount = Main.tile[tx, ty].LiquidAmount;
					if (remote)
						ClientMatter.ShownLiquid(tx, ty, out amount);
					if (amount != 0)
						filled += Math.Min(WorldScale.TileArea - filled, HostLiquid.Cells(amount));
				}
				count += filled;
				if (direct != 0) {
					MarkFirstSurface(column, direct, lx, ty * TileSide);
					needDirect = ((column.Unseen >> lx) & WorldScale.TileRowMask) != 0;
				}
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

	private Texture2D EnsureZeroTexture()
	{
		if (_zeroTexture is { IsDisposed: false })
			return _zeroTexture;
		_zeroTexture?.Dispose();
		_zeroTexture = new Texture2D(device, 1, 1);
		_zeroTexture.SetData([new Color(0, 0, 0, 255)]);
		return _zeroTexture;
	}

	private void PrepareTexture(int width, int height)
	{
		if (_texture != null && !_texture.IsDisposed && _texture.Width == width && _texture.Height == height)
			return;
		_texture?.Dispose();
		_texture = new Texture2D(device, width, height);
		_pixels = new Color[width * height];
		_textureOrigin = null;
	}

	private bool ReadVisibleSurfaces(int x0, int width, out int maxSurface)
	{
		bool changed = false;
		if (_visibleSurfaces.Length < width) {
			_visibleSurfaces = new int[width];
			changed = true;
		}
		int worldWidth = _tilesX * TileSide;
		int max = int.MinValue;
		for (int x = 0; x < width; x++) {
			int px = x0 + x;
			int surface = (uint)px < (uint)worldWidth
				? _columns[px >> CellChunk.Bits].FirstSurface[px & CellChunk.Mask] : int.MinValue;
			changed |= surface != _visibleSurfaces[x];
			_visibleSurfaces[x] = surface;
			if (surface > max) max = surface;
		}
		maxSurface = max;
		return changed;
	}

	private void WritePixels(int x0, int y0, int w, int h, int left, int top, int stride, float skyY0, int maxSurface)
	{
		int worldHeight = _tilesY * TileSide;
		const float invSize = 1f / Size;
		float[] filtered = _filtered;
		int[] surfaces = _visibleSurfaces;
		Color[] pixels = _pixels;
		for (int y = 0; y < h; y++) {
			int py = y + y0;
			float gy = y + skyY0;
			int blockY = (int)MathF.Floor(gy) >> CellChunk.Bits;
			int row = (blockY - top) * stride;
			float fy = (gy - blockY * Size) * invSize;
			bool rowHasDirect = py < worldHeight && py <= maxSurface;
			int dstRow = y * w;
			int x = 0;
			while (x < w) {
				int gx = x + x0 - Size / 2;
				int blockX = gx >> CellChunk.Bits;
				int localStart = gx & CellChunk.Mask;
				int spanEnd = Math.Min(w, x + (Size - localStart));
				int i = row + blockX - left;
				float f00 = filtered[i], f10 = filtered[i + 1];
				float f01 = filtered[i + stride], f11 = filtered[i + stride + 1];
				float leftVal = f00 + (f01 - f00) * fy;
				float rightVal = f10 + (f11 - f10) * fy;
				if (leftVal == rightVal) {
					uint basePacked = 0xFF000000u | (uint)(byte)(leftVal * 255f + 0.5f);
					if (!rowHasDirect) {
						for (; x < spanEnd; x++)
							pixels[dstRow + x].PackedValue = basePacked;
					}
					else {
						uint directPacked = basePacked | 0x0000FF00u;
						for (; x < spanEnd; x++)
							pixels[dstRow + x].PackedValue = py <= surfaces[x] ? directPacked : basePacked;
					}
				}
				else {
					float slope = (rightVal - leftVal) * invSize;
					float val = leftVal + (localStart + 0.5f) * slope;
					if (!rowHasDirect) {
						for (; x < spanEnd; x++, val += slope)
							pixels[dstRow + x].PackedValue = 0xFF000000u | (uint)(byte)(val * 255f + 0.5f);
					}
					else {
						for (; x < spanEnd; x++, val += slope) {
							uint r = (byte)(val * 255f + 0.5f);
							pixels[dstRow + x].PackedValue = 0xFF000000u | r | (py <= surfaces[x] ? 0x0000FF00u : 0u);
						}
					}
				}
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
		_zeroTexture?.Dispose();
		_zeroTexture = null;
		_pixels = Array.Empty<Color>();
		_filtered = Array.Empty<float>();
		_grain = Array.Empty<byte>();
		_visibleSurfaces = Array.Empty<int>();
	}
}
