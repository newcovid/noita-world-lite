using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.World;
using NoitaWorld.Core;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Rendering;

/// <summary>World-aligned native dust density sampled from ordinary Terraria biome tile counts.</summary>
internal sealed class BiomeDustGrid(IReadOnlyDictionary<string, BiomeAppearance> appearance) : IDisposable
{
	private const int Cell = 32 * WorldScale.WorldPixelsPerNoitaPixel;
	private const int TilesPerCell = Cell / WorldScale.TileWorldPixels;
	private const int Halo = 2, Subdivision = PostFxFogFilter.Subdivision, MaxCells = 40, RefreshTicks = 15;
	private const int FineCell = Cell / Subdivision;
	private Rectangle _cells;
	private Vector2 _first, _last;
	private ulong _scannedAt;
	private readonly BiomeRegionScan _regions = new();
	private float[] _coarse = [];
	private readonly PostFxFogFilter _filter = new();
	private Color[] _pixels = [];
	private Texture2D _texture;
	private bool _dirty, _reduced;
	internal bool HasDensity { get; private set; }

	internal bool Prepare(int width, int height, Matrix worldToScreen)
	{
		// Remix uses separate biome depth rules.
		if (Main.netMode == NetmodeID.Server || width <= 0 || height <= 0
			|| worldToScreen.M12 != 0f || worldToScreen.M21 != 0f)
			return false;
		// Solve the axis-aligned transform directly, preserving the draw's subpixel UV phase.
		_first = new Vector2(-worldToScreen.M41 / worldToScreen.M11, -worldToScreen.M42 / worldToScreen.M22);
		_last = new Vector2((width - worldToScreen.M41) / worldToScreen.M11, (height - worldToScreen.M42) / worldToScreen.M22);
		Vector2 min = Vector2.Min(_first, _last), max = Vector2.Max(_first, _last);
		if (!float.IsFinite(min.X) || !float.IsFinite(min.Y) || !float.IsFinite(max.X) || !float.IsFinite(max.Y)
			|| min.X < -MaxCells * Cell || min.Y < -MaxCells * Cell
			|| max.X > Main.maxTilesX * WorldScale.TileWorldPixels + MaxCells * Cell
			|| max.Y > Main.maxTilesY * WorldScale.TileWorldPixels + MaxCells * Cell)
			return false;
		int left = CellIndex(min.X) - Halo, top = CellIndex(min.Y) - Halo;
		var cells = new Rectangle(left, top, CellIndex(max.X) + Halo + 1 - left, CellIndex(max.Y) + Halo + 1 - top);
		if (cells.Width > MaxCells || cells.Height > MaxCells)
			return false;
		Rectangle points = new(cells.Left * TilesPerCell, cells.Top * TilesPerCell,
			(cells.Width - 1) * TilesPerCell + 1, (cells.Height - 1) * TilesPerCell + 1);
		if (!BiomeRegionScan.TryGetArea(points, out Rectangle area)) {
			_cells = default;
			HasDensity = false;
			return false;
		}
		ulong tick = Main.GameUpdateCount;
		if (cells != _cells || tick - _scannedAt >= RefreshTicks) {
			Scan(cells, area);
			_cells = cells;
			_scannedAt = tick;
		}
		return true;
	}

	// Terraria's composed matrix can round an integer camera edge down by a few world subpixels.
	// Apply a 1/32 world-pixel tolerance to cache bounds only. The halo covers the sampled interval.
	private static int CellIndex(float world) => (int)MathF.Floor(world / Cell + 1f / 4096f);

	private void Scan(Rectangle cells, Rectangle area)
	{
		_regions.Scan(area);
		if (_coarse.Length < cells.Width * cells.Height)
			_coarse = new float[cells.Width * cells.Height];
		_dirty |= cells.Width != _cells.Width || cells.Height != _cells.Height;
		HasDensity = false;
		for (int y = 0; y < cells.Height; y++)
			for (int x = 0; x < cells.Width; x++) {
				var region = _regions.At((cells.Left + x) * TilesPerCell, (cells.Top + y) * TilesPerCell);
				string biome = BiomeAtmosphereProfile.ZoneName(region);
				byte dust = biome != null && appearance.TryGetValue(biome, out var value) ? (byte)(value.Dust * 255f) : (byte)0;
				int i = y * cells.Width + x;
				_dirty |= _coarse[i] != dust;
				_coarse[i] = dust;
				HasDensity |= dust != 0;
			}
	}

	internal Texture2D Texture(GraphicsDevice device, out Vector4 uv, bool reduced = false)
	{
		int width = _cells.Width * Subdivision, height = _cells.Height * Subdivision;
		Vector2 anchor = new((_cells.Left + 0.5f) * Cell, (_cells.Top + 0.5f) * Cell);
		Vector2 size = new(width, height);
		Vector2 scale = (_last - _first) / (size * FineCell);
		Vector2 offset = ((_first - anchor) / FineCell + new Vector2(0.5f)) / size;
		uv = new Vector4(scale.X, scale.Y, offset.X, offset.Y);
		if (!_dirty && _reduced == reduced && _texture is { IsDisposed: false })
			return _texture;
		bool changed = _texture == null || _texture.IsDisposed || _texture.Width != width || _texture.Height != height;
		if (changed) {
			_texture?.Dispose();
			_texture = new Texture2D(device, width, height);
			_pixels = new Color[width * height];
		}
		var density = _filter.Apply(_coarse.AsSpan(0, _cells.Width * _cells.Height), _cells.Width,
			0, 0, width, height, reduced);
		for (int i = 0; i < density.Length; i++) {
			Color pixel = new((int)MathF.Round(density[i]), 0, 0);
			changed |= pixel != _pixels[i];
			_pixels[i] = pixel;
		}
		if (changed)
			_texture.SetData(_pixels);
		_dirty = false;
		_reduced = reduced;
		return _texture;
	}

	public void Dispose() => _texture?.Dispose();
}
