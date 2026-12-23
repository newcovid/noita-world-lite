using System;
using System.IO;
using System.Reflection;
using Microsoft.Xna.Framework;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

/// <summary>ImproveGame's framed and fixed-range blast wands also clear diggable matter in their empty tiles.</summary>
public sealed class ImproveGameMining : ModSystem
{
	private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
	private ILHook _selection, _fixed;
	private Type _wand;
	private FieldInfo _tileMode, _extraRange, _killSize;

	public override void PostSetupContent()
	{
		if (!ModLoader.TryGetMod("ImproveGame", out Mod improveGame) || improveGame.Code is not { } code) return;
		try {
			_wand = code.GetType("ImproveGame.Content.Items.MagickWand", throwOnError: true);
			_tileMode = code.GetType("ImproveGame.Common.ModSystems.WandSystem", throwOnError: true).GetField("TileMode", Members)
				?? throw new MissingFieldException("ImproveGame.Common.ModSystems.WandSystem", "TileMode");
			_extraRange = _wand.GetField("ExtraRange", Members)
				?? throw new MissingFieldException(_wand.FullName, "ExtraRange");
			_killSize = _wand.GetField("KillSize", Members)
				?? throw new MissingFieldException(_wand.FullName, "KillSize");
			MethodInfo modifySelected = _wand.GetMethod("ModifySelectedTiles", Members)
				?? throw new MissingMethodException(_wand.FullName, "ModifySelectedTiles");
			_selection = new ILHook(modifySelected, IncludeSelection);
			if (!Main.dedServ) {
				MethodInfo fixedAction = _wand.GetMethod("FixedModeAction", Members)
					?? throw new MissingMethodException(_wand.FullName, "FixedModeAction");
				_fixed = new ILHook(fixedAction, IncludeFixedRange);
			}
		}
		catch (Exception error) {
			Unload();
			Mod.Logger.Warn("Could not attach ImproveGame blast wand mining compatibility.", error);
		}
	}

	public override void Unload()
	{
		_fixed?.Dispose();
		_selection?.Dispose();
		_fixed = _selection = null;
		_wand = null;
		_tileMode = _extraRange = _killSize = null;
	}

	private void IncludeSelection(ILContext il)
	{
		var cursor = new ILCursor(il);
		// Tile Mode is already true at this test. Leave native foreground and wall actions to ImproveGame,
		// and also clear diggable Noita matter/rigid bodies on empty tiles and non-solid/actuated overlap tiles.
		if (!cursor.TryGotoNext(MoveType.After, op => op.MatchCall(typeof(Tile), "get_HasTile")))
			throw new InvalidOperationException("Unexpected ImproveGame ModifySelectedTiles layout.");
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldarg_1);
		cursor.Emit(OpCodes.Ldarg_2);
		cursor.Emit(OpCodes.Ldarg_3);
		cursor.EmitDelegate<Func<bool, ModItem, Player, int, int, bool>>((occupied, wand, player, x, y) => {
			if (CanMine(player, wand) && (!occupied || (WorldGen.InWorld(x, y, 1) && LooseDigging.AllowsForegroundOverlap(Main.tile[x, y]))))
				LooseDigging.Dig(player, x, y, PickPower(player));
			return occupied;
		});
	}

	private void IncludeFixedRange(ILContext il)
	{
		var cursor = new ILCursor(il);
		if (!cursor.TryGotoNext(MoveType.After, op => op.MatchCall(_wand, "GetRectangle")))
			throw new InvalidOperationException("Unexpected ImproveGame FixedModeAction layout.");
		cursor.Emit(OpCodes.Dup);
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldarg_1);
		cursor.EmitDelegate<Action<Rectangle, ModItem, Player>>(MineFixedRange);
	}

	private static int PickPower(Player player) => player.GetBestPickaxe()?.pick ?? 5;
	private bool CanMine(Player player, ModItem wand) => player.active && !player.dead && !player.noBuilding &&
		ReferenceEquals(player.HeldItem.ModItem, wand) && _wand?.IsInstanceOfType(wand) == true;

	private void MineFixedRange(Rectangle area, ModItem wand, Player player)
	{
		if (_tileMode?.GetValue(null) is not true || !CanMine(player, wand)) return;
		if (Main.netMode == NetmodeID.SinglePlayer)
			DigArea(player, area);
		else if (NetworkSession.Ready && LooseDigging.HasAnyMatterOrBodies(LooseDigging.ActiveWorld)) {
			CellWorld activeWorld = LooseDigging.ActiveWorld;
			Func<int, int, CellWorld> viewAt = LooseDigging.ActiveViewAt;
			int pick = PickPower(player);
			for (int y = area.Top; y < area.Bottom; y++)
				for (int x = area.Left; x < area.Right; x++)
					if (LooseDigging.HasTarget(activeWorld, x, y, pick, viewAt)) {
						Point center = area.Center;
						NetworkSession.Send(NetworkSession.Client, PacketKind.BlastWandDig, w => {
							w.Write(center.X);
							w.Write(center.Y);
						});
						return;
					}
		}
	}

	internal static void Receive(NetworkPeer peer, BinaryReader reader)
	{
		int x = reader.ReadInt32(), y = reader.ReadInt32();
		Protocol.End(reader);
		Player player = Main.player[peer.Guard.Sender];
		var bridge = ModContent.GetInstance<ImproveGameMining>();
		ModItem wand = player.HeldItem.ModItem;
		if (!bridge.CanMine(player, wand) || !WorldReplication.InteractionReady(peer) || !WorldGen.InWorld(x, y, 1)) return;
		Point at = player.Center.ToTileCoordinates();
		Point extra = (Point)bridge._extraRange.GetValue(wand);
		Point size = (Point)bridge._killSize.GetValue(wand);
		// ImproveGame clamps the centre to range before applying the footprint. Allow two tiles of position latency.
		if (Math.Abs(at.X - x) > Player.tileRangeX + extra.X + 1 || Math.Abs(at.Y - y) > Player.tileRangeY + extra.Y + 1) return;
		var digging = player.GetModPlayer<LooseDigging>();
		if (!digging.AcceptBlastWandUse()) return;
		bridge.DigArea(player, new Rectangle(x - size.X / 2, y - size.Y / 2, size.X, size.Y));
	}

	private void DigArea(Player player, Rectangle area)
	{
		int pick = PickPower(player);
		for (int y = area.Top; y < area.Bottom; y++)
			for (int x = area.Left; x < area.Right; x++)
				LooseDigging.Dig(player, x, y, pick);
	}
}
