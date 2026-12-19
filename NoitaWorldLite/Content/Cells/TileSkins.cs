using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Cells;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.Map;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

/// <summary>
/// How a Terraria block looks where it was cut (drawing only, on the client): its inside, from the three frames Terraria
/// gives a block with neighbours on all four sides, a Noita pixel at a time (each the mean of the 4×4 texels it covers),
/// and its edge colour, the mean of the outer art pixel of the frame for a block on its own. Cells left from a crumbled
/// block (<see cref="CellSkin"/>) take the inside where they are and the edge where they are open, so the cut keeps
/// Terraria's look: one piece inside, an outline round the outside. Blocks Terraria lights (gemspark) or that are coated
/// to show fully lit glow as their block does.
/// </summary>
public static class TileSkins
{
	private sealed class Look
	{
		public readonly uint[] Inside = new uint[3 * WorldScale.TileArea];
		public readonly bool[] Opaque = new bool[3 * WorldScale.TileArea];
		public uint Edge;
	}

	private static readonly Dictionary<int, Look> Looks = new();
	private static readonly ConditionalWeakTable<Texture2D, Color[]> FragmentAtlases = new();
	private static readonly ConditionalWeakTable<Texture2D, Dictionary<(Rectangle Source, SpriteEffects Effect), ushort[]>> OpaqueFrames = new();
	private const int Frame = 18, Side = 16;

	internal static TileFragmentLook CaptureFragment(int x, int y, Tile tile)
	{
		if (tile.IsTileInvisible) return default;
		ushort type = tile.TileType;
		short frameX = tile.TileFrameX, frameY = tile.TileFrameY;
		int addX = 0, addY = (TileLoader.GetTile(type)?.AnimationFrameHeight ?? 0) * Main.tileFrame[type];
		// Normal tiles use the tile atlas. Vanilla plants and special geometry can select a different texture.
		bool ordinary = Main.tileSolid[type] && !Main.tileFrameImportant[type];
		if (ordinary && Main.instance?.TilesRenderer is { } renderer && !Main.dedServ) {
			Main.instance.LoadTiles(type);
			renderer.GetTileDrawData(x, y, tile, type, ref frameX, ref frameY, out int w, out int h, out _, out _,
				out addX, out addY, out _, out _, out _, out _);
			ordinary = w == Side && h == Side;
		}
		return TileFragmentLook.Capture(type, ordinary ? frameX + addX : -1, ordinary ? frameY + addY : -1, tile.TileColor, 0);
	}

	internal static uint FragmentColour(TileFragmentLook look, uint fallback, out bool waiting)
	{
		waiting = false;
		int type = look.TileType;
		if (Main.dedServ || type >= TextureAssets.Tile.Length) return fallback;
		if (look.HasFrame) {
			Main.instance.LoadTiles(type);
			Texture2D atlas = look.Paint == 0 ? TextureAssets.Tile[type].Value :
				Main.instance.TilePaintSystem.TryGetTileAndRequestIfNotReady(type, look.Style, look.Paint);
			waiting = atlas == null && look.Paint != 0;
			const int n = WorldScale.NoitaPixelsPerTile, cell = Side / n;
			if (atlas is { IsDisposed: false } && look.FrameX + Side <= atlas.Width && look.FrameY + Side <= atlas.Height) {
				Color[] pixels = ReadAtlas(atlas);
				uint colour = Mean(pixels, atlas.Width, look.FrameX + look.Pixel % n * cell, look.FrameY + look.Pixel / n * cell, cell, cell, ring: false);
				if (colour != 0) return colour;
			}
		}
		int lookup = MapHelper.TileToLookup(type, 0);
		if (lookup is <= 0 or > ushort.MaxValue) return fallback;
		var sample = MapTile.Create((ushort)lookup, 255, look.Paint);
		return MapHelper.GetMapTileXnaColor(ref sample).PackedValue;
	}

	private static Color[] ReadAtlas(Texture2D atlas) => FragmentAtlases.GetValue(atlas, tex => {
		var data = new Color[tex.Width * tex.Height];
		tex.GetData(data);
		return data;
	});

	internal static ushort[] OpaqueRows(Texture2D atlas, Rectangle source, SpriteEffects effect)
	{
		if (atlas == null || atlas.IsDisposed || source.Width is <= 0 or > Side || source.Height is <= 0 or > Side ||
			!atlas.Bounds.Contains(source))
			return null;
		var frames = OpaqueFrames.GetOrCreateValue(atlas);
		var key = (source, effect);
		if (frames.TryGetValue(key, out ushort[] rows)) return rows;
		rows = new ushort[source.Height];
		Color[] pixels = ReadAtlas(atlas);
		for (int row = 0; row < source.Height; row++)
			for (int col = 0; col < source.Width; col++) {
				int ax = (effect & SpriteEffects.FlipHorizontally) != 0 ? source.Width - 1 - col : col;
				int ay = (effect & SpriteEffects.FlipVertically) != 0 ? source.Height - 1 - row : row;
				if (pixels[(source.Y + ay) * atlas.Width + source.X + ax].A != 0) rows[row] |= (ushort)(1 << col);
			}
		return frames[key] = rows;
	}

	/// <summary>Block <paramref name="type"/> under <paramref name="paint"/>; null until its texture (painted, if so) is ready.</summary>
	private static Look For(int type, int paint)
	{
		int key = type << 5 | paint;
		if (Looks.TryGetValue(key, out Look look))
			return look;
		if (Main.dedServ || type < 0 || type >= TextureAssets.Tile.Length)
			return null;
		Main.instance.LoadTiles(type);
		Texture2D tex = paint != 0 ? Main.instance.TilePaintSystem.TryGetTileAndRequestIfNotReady(type, 0, paint) : TextureAssets.Tile[type].Value;
		if (tex == null || tex.Width < 4 * Frame || tex.Height < 4 * Frame)
			return null;
		Color[] texels = ReadAtlas(tex);
		look = new Look();
		const int n = WorldScale.NoitaPixelsPerTile, px = Side / n;
		for (int v = 0; v < 3; v++)
			for (int cy = 0; cy < n; cy++)
				for (int cx = 0; cx < n; cx++) {
					int fx = Frame * (1 + v) + cx * px, fy = Frame + cy * px;
					look.Inside[v * WorldScale.TileArea + cy * n + cx] = Mean(texels, tex.Width, fx, fy, px, px, ring: false);
					bool opaque = true;
					for (int yy = fy; yy < fy + px; yy++)
						for (int xx = fx; xx < fx + px; xx++)
							opaque &= texels[yy * tex.Width + xx].A == 255;
					look.Opaque[v * WorldScale.TileArea + cy * n + cx] = opaque;
				}
		// the frame of a block with no neighbours: its outer art pixel (2 texels) is the outline
		look.Edge = Mean(texels, tex.Width, 9 * Frame, 3 * Frame, Side, Side, ring: true);
		return Looks[key] = look;
	}

	private static uint Mean(Color[] texels, int width, int x0, int y0, int w, int h, bool ring)
	{
		int r = 0, g = 0, b = 0, count = 0;
		for (int y = y0; y < y0 + h; y++)
			for (int x = x0; x < x0 + w; x++) {
				if (ring && x >= x0 + 2 && x < x0 + w - 2 && y >= y0 + 2 && y < y0 + h - 2)
					continue;
				Color c = texels[y * width + x];
				if (c.A < 128)
					continue;
				r += c.R; g += c.G; b += c.B; count++;
			}
		if (count == 0)
			return 0;
		return new Color(r / count, g / count, b / count).PackedValue;
	}

	/// <summary>Which of the three inside frames tile (i, j) shows (a hash, as Terraria varies them).</summary>
	public static int Variant(int i, int j) => (int)((uint)(i * 73856093 ^ j * 19349663) % 3);

	/// <summary>The block's texture (painted, if so) for a crumbled block's cell; null until ready.</summary>
	public static Texture2D Texture(uint skin)
	{
		int type = CellSkin.TileType(skin), paint = CellSkin.Paint(skin);
		if (For(type, paint) == null)
			return null;
		return paint != 0 ? Main.instance.TilePaintSystem.TryGetTileAndRequestIfNotReady(type, 0, paint) : TextureAssets.Tile[type].Value;
	}

	/// <summary>
	/// The texels of world cell (x, y) in its tile's inside frame (<see cref="Variant"/>): the same a bitten block there
	/// draws, so crumbled cells, bitten blocks and whole ones beside them are one piece.
	/// </summary>
	public static Rectangle Source(int x, int y)
	{
		const int n = WorldScale.NoitaPixelsPerTile, px = Side / n;
		return new Rectangle(Frame * (1 + Variant(x >> WorldScale.TileBits, y >> WorldScale.TileBits)) + (x & (n - 1)) * px, Frame + (y & (n - 1)) * px, px, px);
	}

	/// <summary>The inside colour of a skinned cell made at world cell (x, y); 0 until the block's texture is ready.</summary>
	public static uint Fill(uint skin, int x, int y)
	{
		Look look = For(CellSkin.TileType(skin), CellSkin.Paint(skin));
		if (look == null)
			return 0;
		const int n = WorldScale.NoitaPixelsPerTile;
		int v = Variant(x >> WorldScale.TileBits, y >> WorldScale.TileBits);
		return look.Inside[v * WorldScale.TileArea + (y & (n - 1)) * n + (x & (n - 1))];
	}

	/// <summary>The outline colour of block <paramref name="type"/> under <paramref name="paint"/>; 0 until ready.</summary>
	public static uint Edge(int type, int paint) => For(type, paint)?.Edge ?? 0;

	public static uint Edge(uint skin) => Edge(CellSkin.TileType(skin), CellSkin.Paint(skin));

	internal static bool Opaque(uint skin, int x, int y)
	{
		Look look = For(CellSkin.TileType(skin), CellSkin.Paint(skin));
		return look != null && look.Opaque[Variant(x >> WorldScale.TileBits, y >> WorldScale.TileBits) * WorldScale.TileArea +
			(y & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (x & WorldScale.TileMask)];
	}

	/// <summary>Does the block glow (Terraria lights it, or it is coated to show fully lit)?</summary>
	public static bool Glows(int type, bool fullbright) => fullbright || type >= 0 && type < Main.tileLighted.Length && Main.tileLighted[type];

	public static bool Glows(uint skin) => Glows(CellSkin.TileType(skin), CellSkin.Fullbright(skin));

	/// <summary>
	/// The colour Terraria draws block <paramref name="type"/> in at tile (i, j): Rainbow Brick (and its like) in the
	/// cycling disco colour whatever the light, a glowing or coated block fully lit, others under the light there.
	/// </summary>
	public static Color Light(int type, bool fullbright, int i, int j) =>
		type is TileID.RainbowBrick or TileID.RainbowMossBlock ? new Color(Main.DiscoR, Main.DiscoG, Main.DiscoB)
		: Glows(type, fullbright) ? Color.White : Lighting.GetColor(i, j);

	public static Color Light(uint skin, int i, int j) => Light(CellSkin.TileType(skin), CellSkin.Fullbright(skin), i, j);

	/// <summary>
	/// Is world cell (x, y) filled for an outline's sake: a Terraria block's pixel there, or a cell of matter that is not
	/// liquid, gas or fire?
	/// </summary>
	public static bool Filled(CellWorld cells, int x, int y)
	{
		int i = x >> WorldScale.TileBits, j = y >> WorldScale.TileBits;
		if (TerrainPrediction.Count > 0 && TerrainPrediction.TryCollisionChange(i, j, out var changed)) {
			if (changed.BlocksRay && PixelMasks.Has(changed.Pixels, x & WorldScale.TileMask, y & WorldScale.TileMask)) return true;
		}
		else if (WorldGen.InWorld(i, j) && Main.tile[i, j] is var t && t.HasTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType] && !t.IsActuated &&
			(GroundBites.MaskOf(i, j, t) >> ((y & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (x & WorldScale.TileMask)) & 1) != 0)
			return true;
		if (cells == null || MatterSystem.Rules is not { } rules)
			return false;
		ushort m = cells.Get(x, y);
		return m != 0 && rules.Table.Kind[m] is CellKind.Solid or CellKind.Powder;
	}

	public static void ClearCache() { Looks.Clear(); FragmentAtlases.Clear(); }
}
