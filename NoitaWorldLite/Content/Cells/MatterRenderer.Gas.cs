using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Core.Cells;
using Terraria;

namespace NoitaWorld.Content.Cells;

public sealed partial class MatterRenderer
{
	private static bool _gasOwnersCaptured;
	private static readonly uint[] GasSources = new uint[CellChunk.Area], GasCodes = new uint[CellChunk.Area];

	internal static bool HasGasSources {
		get {
			foreach (var (key, t) in Textures) {
				if (t.LastDrawn != _frame || !t.HasGas) continue;
				foreach (int i in t.GasCells) {
					byte code = t.GasCodes[i];
					if (code >= 128) return true;
					int tx = ((key.X << CellChunk.Bits) + (i & CellChunk.Mask)) >> WorldScale.TileBits;
					int ty = ((key.Y << CellChunk.Bits) + (i >> CellChunk.Bits)) >> WorldScale.TileBits;
					if (!WorldGen.InWorld(tx, ty)) continue;
					Tile tile = Main.tile[tx, ty];
					if (tile.HasTile && !tile.IsActuated && !tile.IsTileInvisible && !TileSkins.Glows(tile.TileType, tile.IsTileFullbright)) return true;
				}
			}
			return false;
		}
	}

	private static bool CapturedGasSkin(ChunkTex t, int x, int y) => t.GasCodes?[(y << CellChunk.Bits) + x] >= 128;

	private static void PrepareGasSources(View c, ChunkTex t, ReadOnlySpan<ulong> rows, ReadOnlySpan<ulong> rightGas)
	{
		Array.Clear(GasSources); Array.Clear(GasCodes);
		if (t.GasCells != null) {
			foreach (int i in t.GasCells) t.GasCodes[i] = 0;
			t.GasCells.Clear();
		}
		t.HasGas = false;
		var materials = c.Mat;
		for (int y = 0; y < CellChunk.Size; y++) {
			ulong exposed = GasPixelColors.FromEast(rows[y], rightGas[y]) & ~rows[y];
			while (exposed != 0) {
				int x = System.Numerics.BitOperations.TrailingZeroCount(exposed), i = y * CellChunk.Size + x;
				exposed &= exposed - 1;
				if (_pixels[i] != 0 || !materials.IsEmpty && materials[i] != 0) continue;
				int tx = ((c.CX << CellChunk.Bits) + x) >> WorldScale.TileBits;
				int ty = ((c.CY << CellChunk.Bits) + y) >> WorldScale.TileBits;
				if (!WorldGen.InWorld(tx, ty) || CrystallizedAppearance.Draws(tx, ty)) continue;
				ulong east = x == CellChunk.Mask ? rightGas[y] : _gasPixels[i + 1];
				SetGasInput(t, i, east, GasPixelColors.FadeCode(east));
			}
		}
		foreach (var (x, y, skin) in t.Skins) {
			int i = (y << CellChunk.Bits) + x;
			ulong east = x == CellChunk.Mask ? rightGas[y] : _gasPixels[i + 1];
			if (east == 0 || TileSkins.Glows(skin) || !TileSkins.Opaque(skin,
				(c.CX << CellChunk.Bits) + x, (c.CY << CellChunk.Bits) + y)) continue;
			SetGasInput(t, i, east, (byte)(GasPixelColors.FadeCode(east) + 128));
		}
		if (!t.HasGas) {
			ClearGasSources(t);
			return;
		}
		var graphics = Main.instance.GraphicsDevice;
		(t.GasSource ??= new Texture2D(graphics, CellChunk.Size, CellChunk.Size)).SetData(GasSources);
		(t.GasMask ??= new Texture2D(graphics, CellChunk.Size, CellChunk.Size)).SetData(GasCodes);
	}

	private static void SetGasInput(ChunkTex t, int i, ulong source, byte code)
	{
		(t.GasCodes ??= new byte[CellChunk.Area])[i] = code;
		(t.GasCells ??= new()).Add(i);
		GasSources[i] = (uint)source;
		GasCodes[i] = 0xff000000U | (uint)code << 16;
		t.HasGas = true;
	}

	private static Effect _cachedGasEffect;
	private static EffectParameter _gasMaskProjX, _gasMaskProjY;

	private static void ClearGasSources(ChunkTex t)
	{
		t.HasGas = false;
		if (t.GasCells != null) {
			if (t.GasCodes != null)
				foreach (int i in t.GasCells) t.GasCodes[i] = 0;
			t.GasCells.Clear();
		}
	}

	internal static void DrawGasInputs(SpriteBatch batch, bool source)
	{
		for (int n = 0; n < VisibleGasChunks.Count; n++) {
			var (key, t) = VisibleGasChunks[n];
			batch.Draw(source ? t.GasSource : t.GasMask,
				new Rectangle(key.X * CellChunk.WorldSize, key.Y * CellChunk.WorldSize, CellChunk.WorldSize, CellChunk.WorldSize), Color.White);
		}
	}

	internal void DrawGasOwners(SpriteBatch batch)
	{
		const int size = WorldScale.WorldPixelsPerNoitaPixel;
		for (int n = 0; n < VisibleGasChunks.Count; n++) {
			var (key, t) = VisibleGasChunks[n];
			int x0 = key.X << CellChunk.Bits, y0 = key.Y << CellChunk.Bits;
			foreach (int i in t.GasCells) {
				if (t.GasCodes[i] >= 128) continue;
				int x = x0 + (i & CellChunk.Mask), y = y0 + (i >> CellChunk.Bits);
				if (GroundBitesTile.TryGasOwner(x, y, out var texture, out var source, out byte open, out uint edge)) {
					var position = new Vector2(x * size, y * size);
					batch.Draw(texture, position, source, Color.White);
					if (open != 0 && edge != 0) Outline(batch, position, open, new Color { PackedValue = edge });
				}
			}
		}
		foreach (var (c, t) in _visibleSkins) {
			foreach (var (x, y, skin) in t.Skins) {
				if (!CapturedGasSkin(t, x, y) || TileSkins.Texture(skin) is not { } texture) continue;
				int wx = (c.CX << CellChunk.Bits) + x, wy = (c.CY << CellChunk.Bits) + y;
				batch.Draw(texture, new Vector2(wx, wy) * size, TileSkins.Source(wx, wy), Color.White);
			}
			foreach (var (x, y, open, colour, _) in t.Edges)
				if (CapturedGasSkin(t, x, y))
					Outline(batch, new Vector2((c.CX << CellChunk.Bits) + x, (c.CY << CellChunk.Bits) + y) * size,
						open, new Color { PackedValue = colour });
		}
	}

	internal static void DrawGasCoverage(SpriteBatch batch, Effect effect, BlendState blend, Matrix transform, int width, int height)
	{
		if (!ReferenceEquals(_cachedGasEffect, effect)) {
			_cachedGasEffect = effect;
			_gasMaskProjX = effect.Parameters["GasMaskProjectionX"];
			_gasMaskProjY = effect.Parameters["GasMaskProjectionY"];
		}
		batch.Begin(SpriteSortMode.Immediate, blend, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone, effect, transform);
		try {
			for (int n = 0; n < VisibleGasChunks.Count; n++) {
				var (key, t) = VisibleGasChunks[n];
				var origin = Vector2.Transform(new Vector2(key.X, key.Y) * CellChunk.WorldSize, transform);
				var dx = Vector2.TransformNormal(new Vector2(CellChunk.WorldSize, 0), transform);
				var dy = Vector2.TransformNormal(new Vector2(0, CellChunk.WorldSize), transform);
				_gasMaskProjX.SetValue(new Vector3(dx.X / width, dy.X / width, origin.X / width));
				_gasMaskProjY.SetValue(new Vector3(dx.Y / height, dy.Y / height, origin.Y / height));
				batch.Draw(t.GasMask, new Rectangle(key.X * CellChunk.WorldSize, key.Y * CellChunk.WorldSize,
					CellChunk.WorldSize, CellChunk.WorldSize), Color.White);
			}
		}
		finally { batch.End(); }
	}

	internal void ReplayCapturedGasSkins()
	{
		if (!_gasOwnersCaptured || _preparedSerial != Rendering.ScenePostEffects.DrawSerial) return;
		SpriteBatch batch = Main.spriteBatch;
		batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, DepthStencilState.None,
			Main.Rasterizer, null, Main.GameViewMatrix.TransformationMatrix);
		try {
			const int size = WorldScale.WorldPixelsPerNoitaPixel;
			foreach (var (c, t) in _visibleSkins) {
				foreach (var (x, y, skin) in t.Skins) {
					if (!CapturedGasSkin(t, x, y) || TileSkins.Texture(skin) is not { } texture) continue;
					int wx = (c.CX << CellChunk.Bits) + x, wy = (c.CY << CellChunk.Bits) + y;
					batch.Draw(texture, new Vector2(wx, wy) * size - Main.screenPosition, TileSkins.Source(wx, wy),
						TileSkins.Light(skin, wx >> WorldScale.TileBits, wy >> WorldScale.TileBits));
				}
				foreach (var (x, y, open, colour, glows) in t.Edges) {
					if (!CapturedGasSkin(t, x, y)) continue;
					int wx = (c.CX << CellChunk.Bits) + x, wy = (c.CY << CellChunk.Bits) + y;
					Color tint = new() { PackedValue = colour };
					if (!glows) tint = tint.MultiplyRGB(Lighting.GetColor(wx >> WorldScale.TileBits, wy >> WorldScale.TileBits));
					Outline(batch, new Vector2(wx, wy) * size - Main.screenPosition, open, tint);
				}
			}
		}
		finally { batch.End(); }
	}
}
