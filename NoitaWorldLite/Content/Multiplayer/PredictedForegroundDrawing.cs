using System;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.GameContent;
using Terraria.GameContent.Drawing;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>GlobalTile.PreDraw never runs for empty host cells. Draw private foregrounds at the native tile
/// loop's active check, in their original solid/non-solid pass, including when a cached target is rebuilt.</summary>
internal sealed class PredictedForegroundDrawing : ModSystem
{
	private static Func<TileDrawing, ushort, bool> _solidLayer;
	private ILHook _draw;
	public override void Load()
	{
		if (Main.dedServ) return;
		const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
		_solidLayer = typeof(TileDrawing).GetMethod("IsTileDrawLayerSolid", flags).CreateDelegate<Func<TileDrawing, ushort, bool>>();
		_draw = new ILHook(typeof(TileDrawing).GetMethod("Draw", flags, null,
			[typeof(bool), typeof(bool), typeof(bool), typeof(int)], null), InsertForeground);
	}
	public override void Unload() { _draw?.Dispose(); _draw = null; _solidLayer = null; }

	private static void InsertForeground(ILContext il)
	{
		var layer = il.Body.Instructions.First(i => i.Operand is MethodReference m && m.Name == "IsTileDrawLayerSolid");
		var active = layer.Previous;
		while (active != null && !(active.Operand is MethodReference m && m.DeclaringType?.FullName == typeof(Tile).FullName && m.Name == "active"))
			active = active.Previous;
		if (active == null) throw new InvalidOperationException("Terraria tile drawing foreground dispatch changed");
		var cursor = new ILCursor(il);
		cursor.Goto(active, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldarg_1);
		active.OpCode = OpCodes.Call;
		active.Operand = il.Method.Module.ImportReference(typeof(PredictedForegroundDrawing).GetMethod(nameof(Active),
			BindingFlags.NonPublic | BindingFlags.Static));
	}

	private static bool Active(ref Tile native, TileDrawing drawing, bool solidLayer)
	{
		if (TerrainPrediction.Count == 0) return native.HasTile;
		int x = Math.DivRem(native.GetHashCode(), Main.tile.Height, out int y);
		if (!TerrainPrediction.TryLocalChange(x, y, out var tile)) return native.HasTile;
		if (!tile.HasTile) { if (solidLayer) TerrainPrediction.Drawn(x, y, 0); return false; }
		bool crystal = tile.Look != null && CrystallizedAppearance.Enabled;
		bool nativeMaterial = crystal || NoitaTileKinds.IsNoitaTile(tile.Type);
		if (native.HasTile && native.TileType == tile.Type && !nativeMaterial) return true;
		if (_solidLayer(drawing, tile.Type) != solidLayer || (tile.Flags & PredictedTileFlags.Invisible) != 0) return false;
		var batch = Main.spriteBatch;
		if (nativeMaterial) {
			if (tile.Look == null && native.HasTile && native.TileType == tile.Type && NoitaTileData.MaterialAt(x, y) == tile.Material)
				NoitaTileRenderer.DrawMask(x, y, tile.Pixels, batch);
			else DrawMaterial(x, y, tile, batch);
		}
		else {
			Main.instance.LoadTiles(tile.Type);
			bool fullbright = (tile.Flags & PredictedTileFlags.Fullbright) != 0;
			var tex = tile.Paint == 0 ? TextureAssets.Tile[tile.Type].Value :
				Main.instance.TilePaintSystem.TryGetTileAndRequestIfNotReady(tile.Type, 0, tile.Paint);
			if (tex != null) GroundBitesTile.DrawPixels(x, y, tile.Type, tile.Paint, fullbright, tile.Pixels, tex, batch);
		}
		TerrainPrediction.Drawn(x, y, tile.Pixels);
		return false;
	}

	private static void DrawMaterial(int x, int y, PredictedTerrainTile tile, SpriteBatch batch)
	{
		ushort material = tile.Material == 0 ? NoitaTileData.MaterialAt(x, y) : tile.Material;
		if (material == 0 || MatterSystem.Rules == null || material >= MatterSystem.Rules.Table.Color.Length) return;
		const int side = WorldScale.NoitaPixelsPerTile, scale = WorldScale.WorldPixelsPerNoitaPixel;
		var offscreen = Main.drawToScreen ? Vector2.Zero : new Vector2(Main.offScreenRange);
		var pos = new Vector2(x * 16, y * 16) - Main.screenPosition + offscreen;
		Color light = Lighting.GetColor(x, y);
		for (int i = 0; i < WorldScale.TileArea; i++) {
			if ((tile.Pixels >> i & 1) == 0) continue;
			int dx = i & WorldScale.TileMask, dy = i >> WorldScale.TileBits;
			uint value = tile.Look?.Made?[i] ?? 0;
			if (value >> 24 == 0) value = MatterRenderer.CellColor(material, x * side + dx, y * side + dy);
			if (tile.Look?.Stain?[i] is > 0 and var stain) value = stain;
			else if (tile.Look?.Fragments?[i] is { IsPresent: true } fragment) value = TileSkins.FragmentColour(fragment, value, out _);
			var color = new Color { PackedValue = value };
			batch.Draw(TextureAssets.MagicPixel.Value, pos + new Vector2(dx * scale, dy * scale),
				new Rectangle(0, 0, 1, 1), color.MultiplyRGB(light), 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
		}
	}
}
