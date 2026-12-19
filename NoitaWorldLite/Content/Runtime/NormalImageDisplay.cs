using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Rendering;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Physics;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>Pose-dependent RGBA8 images derived from retained source normals, with reusable upload buffers.</summary>
internal sealed class NormalImageDisplay : IDisposable
{
	private readonly int _width, _height, _stride, _colorWidth;
	private readonly uint[] _source, _color, _glow;
	private readonly int[] _cells;
	private readonly ulong[] _colorOccupied;
	private readonly NormalImageSurface _surface;
	private readonly System.Numerics.Vector2[] _normals;
	private Texture2D _colorTexture, _glowTexture;
	private Texture2D _premultipliedTexture;
	private uint[] _premultiplied;
	private bool _premultipliedReady;
	private bool _ready;
	private bool _hasGlow;
	private int _dirtyColorRows, _cpuDirtyGlowRows, _gpuDirtyGlowRows;
	private const int NoSweepHit = -1;
	private (NormalBodyStyle Style, int SweepHit, ImageGridPose Pose, float ShadingAngle, int FireFrame) _key;
	private ImageGridPose _pose;
	private NormalBodyVisibility _visibility;
	private bool _projected;
	internal ImageGridBounds GridBounds { get; private set; }
	internal ReadOnlySpan<int> SourceCells => _cells;
	internal Vector2 WorldPosition => new(GridBounds.X * NoitaScale.Px, GridBounds.Y * NoitaScale.Px);
	internal Vector2 ColorOrigin => new(3, 1);

	internal NormalImageDisplay(int width, int height, uint[] source, NormalImageSurface surface)
	{
		if (!surface.Valid(width * height)) throw new ArgumentException("normal image surface");
		_width = width; _height = height; _stride = NormalImageProjection.CanvasSide(width, height); _source = source; _surface = surface;
		_colorWidth = _stride + 2;
		_color = new uint[_colorWidth * _stride]; _colorOccupied = new ulong[(_color.Length + 63) / 64];
		_glow = new uint[_stride * _stride]; _cells = new int[_glow.Length];
		if (surface.Normals.AsSpan().ContainsAnyExcept((byte)0)) {
			_normals = new System.Numerics.Vector2[source.Length];
			for (int i = 0; i < source.Length; i++)
				if (surface.Encoded(i)) _normals[i] = NormalMappedImage.Normal(source[i]);
		}
	}

	internal Texture2D ColorTexture => _colorTexture;
	internal Texture2D GlowTexture => _hasGlow ? _glowTexture : null;
	internal ReadOnlySpan<uint> ColorPixels => _color;
	internal ReadOnlySpan<uint> GlowPixels => _glow;
	internal Texture2D Texture(bool straight)
	{
		if (straight) return _colorTexture;
		if (!_ready) return null;
		if (!_premultipliedReady) {
			_premultiplied ??= new uint[_color.Length];
			int totalPixels = _dirtyColorRows * _colorWidth;
			for (int i = 0; i < totalPixels; i++) {
				uint c = _color[i], a = c >> 24;
				_premultiplied[i] = a == 0 ? 0u : a == 255 ? c
					: (c & 255) * a / 255 | ((c >> 8 & 255) * a / 255) << 8 | ((c >> 16 & 255) * a / 255) << 16 | a << 24;
			}
			if (totalPixels < _premultiplied.Length)
				Array.Clear(_premultiplied, totalPixels, _premultiplied.Length - totalPixels);
			_premultipliedTexture ??= new Texture2D(Main.instance.GraphicsDevice, _colorWidth, _stride);
			_premultipliedTexture.SetData(_premultiplied); _premultipliedReady = true;
		}
		return _premultipliedTexture;
	}

	internal void Prepare(float angle, NormalBodyStyle style, Vector2 position, Vector2 pivot)
	{
		if (Main.dedServ) return;
		if (style.ColorMap is { } map && map.PixelCount != _source.Length) throw new ArgumentException("body colour dimensions");
		if (style.Fire is { } fire && fire.PixelCount != _source.Length) throw new ArgumentException("body fire dimensions");
		bool sweep = (style.Flags & NormalBodyStyle.Specular) != 0;
		int origin = 0, phase = 0;
		if (sweep) {
			int width = (int)(Main.screenWidth / Main.GameViewMatrix.Zoom.X / NoitaScale.Px) + 5;
			float center = (Main.screenPosition.X + Main.screenWidth * 0.5f) / NoitaScale.Px;
			origin = (int)MathF.Truncate(center - width * 0.5f) - 2;
			phase = NormalMappedImage.SweepColumn(WorldVisualClock.Seconds, width);
		}
		double physicalAngle = style.Pose?.Angle ?? angle;
		var pose = NormalImageProjection.FromAnchor(position.X + (style.Pose?.OffsetX ?? 0),
			position.Y + (style.Pose?.OffsetY ?? 0), physicalAngle, pivot.X, pivot.Y);
		if (!_projected || pose != _pose || !Equals(_visibility, style.Visibility)) {
			GridBounds = NormalImageProjection.Rasterize(_source, _width, _height, pose, _cells, _stride);
			if (style.Visibility is { } visible) {
				if (visible.PixelCount != _source.Length) throw new ArgumentException("body visibility dimensions");
				for (int i = 0; i < _cells.Length; i++)
					if (_cells[i] != 0 && !visible.Contains(_cells[i] - 1)) _cells[i] = 0;
			}
			_visibility = style.Visibility;
			_pose = pose; _projected = true;
			_ready = false;
		}
		int minCol = GridBounds.X - origin, maxCol = GridBounds.X + GridBounds.Width - 1 - origin;
		int sweepHit = sweep && GridBounds.Width > 0 && GridBounds.Height > 0 && phase >= minCol && phase <= maxCol + 1
			? phase - minCol : NoSweepHit;
		int fireFrame = style.Fire != null ? BitConverter.SingleToInt32Bits(WorldVisualClock.Seconds) : 0;
		var key = (style, sweepHit, pose, angle, fireFrame);
		if (_ready && _key == key) return;

		float sin = (float)Math.Sin(angle), cos = (float)Math.Cos(angle);
		if (_dirtyColorRows > 0) {
			int clearColorLen = _dirtyColorRows * _colorWidth;
			Array.Clear(_color, 0, clearColorLen);
			Array.Clear(_colorOccupied, 0, Math.Min(_colorOccupied.Length, (clearColorLen + 63) >> 6));
		}
		if (_cpuDirtyGlowRows > 0)
			Array.Clear(_glow, 0, _cpuDirtyGlowRows * _stride);

		int right = GridBounds.Width + 1, bottom = GridBounds.Height + 1;
		bool anyGlow = false;
		for (int y = 1; y < bottom; y++) {
			int sourceRow = y * _stride, colorRow = y * _colorWidth;
			for (int x = 1; x < right; x++) {
				int dest = sourceRow + x, i = _cells[dest] - 1;
				if (i < 0) continue;
				uint pixel = _source[i];
				uint color;
				if (_surface.Encoded(i)) {
					bool columnSwept = sweepHit != NoSweepHit && (x - 1 == sweepHit || x - 1 == sweepHit - 1);
					var made = NormalMappedImage.ShadeNormal(pixel, _normals == null ? default : _normals[i], style.Color != 0 ? style.Color : _surface.Colors[i], sin, cos,
						style.Spin, sweep, (style.Flags & NormalBodyStyle.White) != 0, columnSwept);
					color = made.Color;
					if (pixel >> 24 != 0) {
						_glow[dest] = made.Glow | 0xFF000000;
						anyGlow = true;
					}
				}
				else color = pixel;
				if (style.Fire?.Row(i) is int row and >= 0 && BodyFireVisual.Palette is { } palette) {
					// The native renderer draws a fresh palette column. The host uses its stable per-cell/frame stream.
					uint random = CellWorld.Hash(GridBounds.X + x - 1, GridBounds.Y + y - 1, fireFrame);
					color = palette.Sample(row, random);
					_glow[dest] = CellFirePalette.Glow(color) | 0xff000000;
					anyGlow = true;
				}
				byte writes = style.ColorMap?.Flags(i) ?? (byte)1;
				for (int distance = 0; distance <= 2; distance++)
					if ((writes & (1 << distance)) != 0) {
						int target = colorRow + x + 2 - distance;
						_color[target] = color;
						_colorOccupied[target >> 6] |= 1UL << (target & 63);
					}
			}
		}
		ExpandBorder(right, bottom);
		int newColorRows = Math.Min(_stride, bottom + 1);
		int uploadColorRows = Math.Max(_dirtyColorRows, newColorRows);
		var device = Main.instance.GraphicsDevice;
		if (_colorTexture == null) {
			_colorTexture = new Texture2D(device, _colorWidth, _stride);
			_colorTexture.SetData(_color);
		}
		else if (uploadColorRows > 0) {
			_colorTexture.SetData(0, new Rectangle(0, 0, _colorWidth, uploadColorRows), _color, 0, uploadColorRows * _colorWidth);
		}
		_dirtyColorRows = newColorRows;

		int newGlowRows = anyGlow ? Math.Min(_stride, bottom) : 0;
		_cpuDirtyGlowRows = newGlowRows;
		if (anyGlow) {
			int uploadGlowRows = Math.Max(_gpuDirtyGlowRows, newGlowRows);
			if (_glowTexture == null) {
				_glowTexture = new Texture2D(device, _stride, _stride);
				_glowTexture.SetData(_glow);
			}
			else if (uploadGlowRows > 0) {
				_glowTexture.SetData(0, new Rectangle(0, 0, _stride, uploadGlowRows), _glow, 0, uploadGlowRows * _stride);
			}
			_gpuDirtyGlowRows = newGlowRows;
		}
		_hasGlow = anyGlow;
		_premultipliedReady = false;
		_key = key; _ready = true;
	}

	private void ExpandBorder(int right, int bottom)
	{
		// Final colour ownership includes display-only fills; transparent neighbours never feed each other.
		uint At(int x, int y)
		{
			if ((uint)x >= (uint)_colorWidth || (uint)y >= (uint)_stride) return 0;
			int index = y * _colorWidth + x;
			return HasColour(index) ? _color[index] : 0;
		}
		// Colour writes keep up to two columns of offset, followed by one transparent neighbour.
		int rows = Math.Min(_stride, bottom + 1), columns = Math.Min(_colorWidth, right + 3);
		for (int y = 0; y < rows; y++)
			for (int x = 0; x < columns; x++) {
				int dest = y * _colorWidth + x;
				if (HasColour(dest)) continue;
				_color[dest] = MatterPixelColors.ExpandTransparent(At(x - 1, y), At(x + 1, y), At(x, y - 1), At(x, y + 1));
			}
	}

	private bool HasColour(int index) => (_colorOccupied[index >> 6] & (1UL << (index & 63))) != 0;

	public void Dispose()
	{
		_gpuDirtyGlowRows = 0;
		var color = _colorTexture; var glow = _glowTexture; var premultiplied = _premultipliedTexture;
		_colorTexture = _glowTexture = _premultipliedTexture = null;
		if (color != null || glow != null || premultiplied != null)
			Main.QueueMainThreadAction(() => { color?.Dispose(); glow?.Dispose(); premultiplied?.Dispose(); });
	}
}
