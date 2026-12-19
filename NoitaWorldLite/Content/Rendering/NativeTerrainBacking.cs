using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.GameContent.Drawing;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Rendering;

/// <summary>Native terrain carries its own pixel coverage; a stock solid-tile black backing would make it opaque.</summary>
internal static class NativeTerrainBacking
{
	private static ILHook _hook, _wallHook;
	private static bool _anchor;
	private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
	internal static bool UsesPixelCoverage => _anchor && MatterRenderer.DrawsLiquids;

	internal static void Install(Mod mod)
	{
		try {
			var draw = typeof(Main).GetMethod("DrawBlack", BindingFlags.Instance | BindingFlags.NonPublic,
				null, [typeof(bool)], null) ?? throw new MissingMethodException("Main.DrawBlack(bool)");
			_hook = new ILHook(draw, Patch);
			if (!_anchor) throw new InvalidOperationException("The stock tile black-backing predicate was not found.");
			var full = typeof(WallDrawing).GetMethod("FullTile", BindingFlags.Instance | BindingFlags.NonPublic,
				null, [typeof(int), typeof(int)], null) ?? throw new MissingMethodException("WallDrawing.FullTile(int,int)");
			_wallHook = new ILHook(full, il => {
				var cursor = new ILCursor(il);
				ILLabel stock = il.DefineLabel();
				cursor.Emit(OpCodes.Ldarg_1);
				cursor.Emit(OpCodes.Ldarg_2);
				cursor.EmitDelegate<Func<int, int, bool>>(HasPixelCoverage);
				cursor.Emit(OpCodes.Brfalse, stock);
				cursor.Emit(OpCodes.Ldc_I4_0);
				cursor.Emit(OpCodes.Ret);
				cursor.MarkLabel(stock);
			});
		}
		catch (Exception error) {
			Uninstall();
			mod.Logger.Warn("Lite could not separate native terrain from the stock black backing.", error);
		}
	}

	internal static void Uninstall()
	{
		_hook?.Dispose();
		_wallHook?.Dispose();
		_hook = null;
		_wallHook = null;
		_anchor = false;
	}

	private static void Patch(ILContext il)
	{
		_anchor = false;
		var ops = il.Body.Instructions;
		var inWorld = ops.Where(op => op.MatchCall(typeof(WorldGen), nameof(WorldGen.InWorld))).ToArray();
		var wall = ops.Where(op => op.MatchLdsfld(typeof(WallID.Sets), nameof(WallID.Sets.Transparent))).ToArray();
		if (inWorld.Length != 1 || wall.Length != 1 ||
			!inWorld[0].Previous.MatchLdcI4(0) || !inWorld[0].Previous.Previous.MatchLdloc(out int y) ||
			!inWorld[0].Previous.Previous.Previous.MatchLdloc(out int x) ||
			!wall[0].Previous.MatchStloc(out int tile) ||
			il.Body.Variables[x].VariableType.MetadataType != MetadataType.Int32 ||
			il.Body.Variables[y].VariableType.MetadataType != MetadataType.Int32 ||
			il.Body.Variables[tile].VariableType.MetadataType != MetadataType.Boolean)
			throw new InvalidOperationException("The stock black-backing coordinates or tile predicate changed.");

		var cursor = new ILCursor(il);
		cursor.Goto(wall[0]);
		int wallLocal = -1;
		if (!cursor.TryGotoNext(MoveType.After, op => op.MatchStloc(out wallLocal)) ||
			il.Body.Variables[wallLocal].VariableType.MetadataType != MetadataType.Boolean)
			throw new InvalidOperationException("The stock wall black-backing predicate changed.");
		ILLabel span = null, stop = null;
		if (!cursor.TryGotoNext(MoveType.Before, op => op.MatchLdloc(wallLocal), op => op.MatchBrtrue(out span),
			op => op.MatchLdloc(tile), op => op.MatchBrfalse(out stop)))
			throw new InvalidOperationException("The stock tile and wall black-backing gate changed.");
		Instruction[] gate = ops.Skip(cursor.Index).Take(4).ToArray();
		var incoming = gate.SelectMany(op => il.GetIncomingLabels(op)).ToArray();
		if (il.GetIncomingLabels(span.Target).SelectMany(label => label.Branches).Any(op => op != gate[1]))
			throw new InvalidOperationException("An additional stock path bypasses the terrain black-backing gate.");
		cursor.RemoveRange(4);
		cursor.Emit(OpCodes.Ldloc, il.Body.Variables[tile]);
		Instruction first = cursor.Prev;
		cursor.Emit(OpCodes.Ldloc, il.Body.Variables[wallLocal]);
		cursor.Emit(OpCodes.Ldloc, il.Body.Variables[x]);
		cursor.Emit(OpCodes.Ldloc, il.Body.Variables[y]);
		cursor.Emit(OpCodes.Call, typeof(NativeTerrainBacking).GetMethod(nameof(KeepsBacking), PrivateStatic));
		cursor.Emit(OpCodes.Brfalse, stop);
		foreach (var label in incoming) label.Target = first;
		_anchor = true;
	}

	private static bool KeepsBacking(bool tileBlocks, bool wallBlocks, int x, int y)
	{
		bool blocks = tileBlocks || wallBlocks;
		if (!blocks || Main.gameMenu) return blocks;
		Tile tile = Main.tile[x, y];
		// The stock gate also treats wall zero as opaque. Keep its real-wall decision independently of the native front.
		bool hasWallBacking = wallBlocks && tile.WallType != WallID.None;
		// A wall-free native slope or half-block already draws its solid silhouette.
		// The blanket black quad would cover its physically empty part when the light drops below the host cutoff.
		if (tile.HasUnactuatedTile && tile.BlockType != BlockType.Solid && !tile.IsTileInvisible &&
			tile.TileType < TileID.Count && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType]) {
			bool keep = hasWallBacking || RuntimeTestHooks.PreserveStockShapedBacking;
			RuntimeTestHooks.ObserveShapedBacking?.Invoke(x, y, keep);
			return keep;
		}
		return hasWallBacking || !HasPixelCoverage(x, y);
	}

	private static bool HasPixelCoverage(int x, int y)
	{
		if (Main.gameMenu || !WorldGen.InWorld(x, y)) return false;
		Tile tile = Main.tile[x, y];
		if (!tile.HasTile) return false;
		return CrystallizedAppearance.Draws(x, y) ||
			NoitaTileKinds.IsNoitaTile(tile.TileType) && NoitaTileData.MaterialAt(x, y) != 0;
	}
}
