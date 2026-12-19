using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.WorldGen;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Rendering;

/// <summary>Client display of the stock forest grass coat on the exposed edge of ordinary Terraria grass.</summary>
internal sealed class NativeForestCoat
{
	private const string Forest = "data/biome/forest.xml";
	private const int MaxCells = 8192;
	private readonly List<Point> _cells = new();
	private BiomeVegetation _grass;
	private Texture2D _texture;
	private bool _read;

	internal bool Prepare(Rectangle view)
	{
		_cells.Clear();
		if (!ModContent.GetInstance<NoitaWorldClientConfig>().NativeForestCoat || !NoitaRuntime.Available)
			return false;
		int startY = Math.Max(1, view.Top * CellChunk.TilesPerSide);
		int endY = Math.Min(Math.Min(Main.maxTilesY - 1, (int)Main.worldSurface + 1), view.Bottom * CellChunk.TilesPerSide);
		if (startY >= endY || !LoadGrass())
			return false;

		int startX = Math.Max(1, view.Left * CellChunk.TilesPerSide);
		int endX = Math.Min(Main.maxTilesX - 1, view.Right * CellChunk.TilesPerSide);
		for (int ty = startY; ty < endY && _cells.Count < MaxCells; ty++)
			for (int tx = startX; tx < endX && _cells.Count < MaxCells; tx++) {
				Tile tile = Main.tile[tx, ty];
				if (!tile.HasTile || tile.TileType != TileID.Grass || tile.IsActuated || tile.IsTileInvisible ||
					tile.IsTileFullbright || tile.TileColor != PaintID.None || GroundBites.TryGetBite(tx, ty, out _))
					continue;
				AddTile(tx, ty, tile);
			}
		return _cells.Count > 0;
	}

	private bool LoadGrass()
	{
		if (!_read) {
			_read = true;
			if (NoitaRuntime.Vfs.TryReadText(Forest, out string xml))
				_grass = BiomeDef.Parse(Forest, xml).Vegetation.FirstOrDefault(v => v.Material == "grass" && v.OnTopOf == "soil" && v.Image.Length == 0);
		}
		if (_grass is not { Probability: > 0 and <= 1, Width: > 0 } || !float.IsFinite(_grass.Width))
			return false;
		if (_texture is not { IsDisposed: false })
			_texture = NoitaRuntime.Texture1x("data/materials_gfx/grass.png") is { IsLoaded: true } asset ? asset.Value : null;
		return _texture != null;
	}

	private void AddTile(int tx, int ty, Tile tile)
	{
		const int size = WorldScale.NoitaPixelsPerTile;
		bool openAbove = !Main.tile[tx, ty - 1].HasTile;
		for (int lx = 0; lx < size && _cells.Count < MaxCells; lx++) {
			int x = tx * size + lx;
			if (Noise.Value(x * 4f / _grass.Width, .5f, _grass.Seed) > _grass.Probability)
				continue;
			int top = 0;
			while (top < size && !TileSolids.Covers(tile.Slope, tile.IsHalfBlock, lx, top))
				top++;
			if (top == size)
				continue;
			int y = ty * size + top;
			// The reference forest frame has mostly one- and two-pixel coats, with occasional three-pixel tufts.
			uint roll = WorldGenerator.Hash(x, y, _grass.Seed, 0) % 100;
			int height = roll < 54 ? 1 : roll < 96 ? 2 : 3;
			for (int rise = 1; rise <= height && _cells.Count < MaxCells; rise++) {
				if (rise > top && !openAbove)
					break;
				_cells.Add(new Point(x, y - rise));
			}
		}
	}

	internal void Draw(bool unlit)
	{
		if (_cells.Count == 0 || _texture is not { IsDisposed: false })
			return;
		const int scale = WorldScale.WorldPixelsPerNoitaPixel;
		var batch = Main.tileBatch;
		batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp,
			DepthStencilState.None, Main.Rasterizer, null, Main.GameViewMatrix.TransformationMatrix);
		try {
			foreach (Point cell in _cells) {
				Color color = unlit ? Color.White : Lighting.GetColor(cell.X >> WorldScale.TileBits, cell.Y >> WorldScale.TileBits);
				var destination = new Vector4(cell.X * scale - Main.screenPosition.X, cell.Y * scale - Main.screenPosition.Y, scale, scale);
				var source = new Rectangle(cell.X % _texture.Width, cell.Y % _texture.Height, 1, 1);
				batch.Draw(_texture, destination, source, color);
			}
		}
		finally { batch.End(); }
	}
}
