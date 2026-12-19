using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Content.Cells;

/// <summary>A material chunk plus the source halo used to color its one-cell sampling rim.</summary>
internal sealed class MatterChunkPixels : IDisposable
{
	private const int Size = CellChunk.Size;
	private const int Halo = 2, Stride = Size + 2 * Halo;
	internal const int Extent = Size + 2;
	internal static readonly Rectangle Core = new(1, 1, Size, Size);
	private static long _nextBorderVersion;
	private static readonly uint[] UploadPixels = new uint[Extent * Extent];
	private readonly uint[] _pixels = new uint[Stride * Stride];
	private readonly MatterChunkPixels[] _gutterSources = new MatterChunkPixels[9];
	private readonly long[] _gutterVersions = new long[9];
	private bool _dirty = true;
	private int _dirtyMinY, _dirtyMaxY = Extent - 1;
	private bool _filtered;
	private int _borders;
	private long _borderVersion;
	private bool[] _tileRims;
	internal Texture2D Texture { get; private set; }

	private void MarkPixelsDirty(int minPy, int maxPy)
	{
		int minEy = Math.Max(0, minPy - 2);
		int maxEy = Math.Min(Extent - 1, maxPy);
		if (!_dirty) {
			_dirty = true;
			_dirtyMinY = minEy;
			_dirtyMaxY = maxEy;
		}
		else {
			if (minEy < _dirtyMinY) _dirtyMinY = minEy;
			if (maxEy > _dirtyMaxY) _dirtyMaxY = maxEy;
		}
	}

	internal void SetCore(ReadOnlySpan<uint> source)
	{
		bool borderChanged = false;
		int borders = 0;
		int minPy = int.MaxValue, maxPy = -1;
		for (int y = 0; y < Size; y++) {
			var row = source.Slice(y * Size, Size);
			int py = y + Halo;
			var target = _pixels.AsSpan(py * Stride + Halo, Size);
			if (row[0] >> 24 != 0)
				borders |= 1 << Index(-1, 0);
			if (row[^1] >> 24 != 0)
				borders |= 1 << Index(1, 0);
			if (!row.SequenceEqual(target)) {
				if (py < minPy) minPy = py;
				maxPy = py;
				borderChanged |= y < Halo || y >= Size - Halo ||
					!row[..Halo].SequenceEqual(target[..Halo]) || !row[^Halo..].SequenceEqual(target[^Halo..]);
				row.CopyTo(target);
			}
		}
		borders |= HorizontalBorders(source[..Size], -1) | HorizontalBorders(source[^Size..], 1);
		_borders = borders;
		if (borderChanged)
			_borderVersion = ++_nextBorderVersion;
		if (maxPy >= 0)
			MarkPixelsDirty(minPy, maxPy);
	}

	private static int HorizontalBorders(ReadOnlySpan<uint> row, int y)
	{
		int borders = 0;
		foreach (uint pixel in row) {
			if (pixel >> 24 != 0) {
				borders = 1 << Index(0, y);
				break;
			}
		}
		if (row[0] >> 24 != 0)
			borders |= 1 << Index(-1, y);
		if (row[^1] >> 24 != 0)
			borders |= 1 << Index(1, y);
		return borders;
	}

	internal static int Index(int dx, int dy) => (dy + 1) * 3 + dx + 1;

	internal bool HasBorder(int dx, int dy) => (_borders & (1 << Index(dx, dy))) != 0;

	internal void Prepare(GraphicsDevice device, MatterChunkPixels[] neighbors, bool tileRims)
	{
		if (neighbors != null) {
			for (int dy = -1; dy <= 1; dy++) {
				for (int dx = -1; dx <= 1; dx++) {
					if (dx == 0 && dy == 0)
						continue;
					int i = Index(dx, dy);
					MatterChunkPixels other = neighbors[i];
					long version = other?._borderVersion ?? 0;
					if (ReferenceEquals(_gutterSources[i], other) && _gutterVersions[i] == version)
						continue;
					_gutterSources[i] = other;
					_gutterVersions[i] = version;
					CopyBorder(other, dx, dy);
				}
			}
		}
		if (tileRims && (_dirty || _tileRims == null))
			UpdateTileRims();
		else if (_dirty)
			_tileRims = null;
		bool filtered = neighbors != null;
		bool freshTexture = Texture is not { IsDisposed: false };
		bool fullUpload = freshTexture || _filtered != filtered;
		if (_dirty || fullUpload) {
			if (freshTexture)
				Texture = new Texture2D(device, Extent, Extent);
			int y0 = fullUpload ? 0 : _dirtyMinY;
			int y1 = fullUpload ? Extent - 1 : _dirtyMaxY;
			PrepareUpload(filtered, y0, y1);
			if (y0 == 0 && y1 == Extent - 1)
				Texture.SetData(UploadPixels);
			else {
				int rows = y1 - y0 + 1;
				Texture.SetData(0, new Rectangle(0, y0, Extent, rows), UploadPixels, y0 * Extent, rows * Extent);
			}
			_filtered = filtered;
			_dirty = false;
		}
	}

	private void PrepareUpload(bool filtered, int y0, int y1)
	{
		if (!filtered) {
			for (int y = y0; y <= y1; y++) {
				int srcRow = (y + 1) * Stride + 1, dstRow = y * Extent;
				for (int x = 0; x < Extent; x++) {
					uint color = _pixels[srcRow + x];
					UploadPixels[dstRow + x] = color == 0 ? 0u : MatterPixelColors.Premultiply(color);
				}
			}
			return;
		}
		for (int y = y0; y <= y1; y++) {
			int srcRow = (y + 1) * Stride + 1, dstRow = y * Extent;
			for (int x = 0; x < Extent; x++) {
				int i = srcRow + x;
				uint color = _pixels[i];
				if (color >> 24 == 0) {
					uint l = _pixels[i - 1], r = _pixels[i + 1], u = _pixels[i - Stride], d = _pixels[i + Stride];
					color = ((l | r | u | d) >> 24) == 0 ? 0u : MatterPixelColors.ExpandTransparent(l, r, u, d);
				}
				UploadPixels[dstRow + x] = color;
			}
		}
	}

	private void CopyBorder(MatterChunkPixels other, int dx, int dy)
	{
		int x0 = dx < 0 ? 0 : dx > 0 ? Stride - Halo : Halo;
		int y0 = dy < 0 ? 0 : dy > 0 ? Stride - Halo : Halo;
		int sx = dx < 0 ? Size : Halo, sy = dy < 0 ? Size : Halo;
		int width = dx == 0 ? Size : Halo, height = dy == 0 ? Size : Halo;
		int minPy = int.MaxValue, maxPy = -1;
		for (int y = 0; y < height; y++) {
			int py = y0 + y;
			var target = _pixels.AsSpan(py * Stride + x0, width);
			if (other == null) {
				if (target.ContainsAnyExcept(0u)) {
					target.Clear();
					if (py < minPy) minPy = py;
					maxPy = py;
				}
			}
			else {
				var src = other._pixels.AsSpan((sy + y) * Stride + sx, width);
				if (!src.SequenceEqual(target)) {
					src.CopyTo(target);
					if (py < minPy) minPy = py;
					maxPy = py;
				}
			}
		}
		if (maxPy >= 0)
			MarkPixelsDirty(minPy, maxPy);
	}

	private void UpdateTileRims()
	{
		_tileRims ??= new bool[CellChunk.TileCount];
		const int side = WorldScale.NoitaPixelsPerTile;
		for (int by = 0; by < CellChunk.TilesPerSide; by++) {
			for (int bx = 0; bx < CellChunk.TilesPerSide; bx++) {
				int top = (by * side + 1) * Stride + bx * side + 1;
				int bottom = top + (side + 1) * Stride;
				uint color = 0;
				for (int x = 0; x <= side + 1; x++)
					color |= _pixels[top + x] | _pixels[bottom + x];
				for (int y = top + Stride; y < bottom; y += Stride)
					color |= _pixels[y] | _pixels[y + side + 1];
				_tileRims[by * CellChunk.TilesPerSide + bx] = color >> 24 != 0;
			}
		}
	}

	internal bool HasTileRim(int tile) => _tileRims?[tile] == true;

	internal uint ReadVisiblePixel(Rectangle pixel)
	{
		var data = new uint[1];
		Texture.GetData(0, pixel, data, 0, 1);
		return _filtered ? MatterPixelColors.Premultiply(data[0]) : data[0];
	}

	public void Dispose()
	{
		Array.Clear(_gutterSources);
		Array.Clear(_gutterVersions);
		Texture?.Dispose();
	}
}
