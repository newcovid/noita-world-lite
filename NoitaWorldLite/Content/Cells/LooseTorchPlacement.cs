using System;
using System.Collections.Generic;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Cells;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

public sealed class LooseTorchPlacement : GlobalTile
{
	public override bool CanPlace(int i, int j, int type) => !Blocked(i, j, type);

	internal static bool IsFallingTile(int type) =>
		type >= 0 &&
		((uint)type < (uint)TileID.Sets.Falling.Length && TileID.Sets.Falling[type] ||
		 (uint)type < (uint)Main.tileSand.Length && Main.tileSand[type]);

	private static bool IsTorch(int type) =>
		type >= 0 && (uint)type < (uint)TileID.Sets.Torch.Length && TileID.Sets.Torch[type];

	internal static Func<int, int, CellWorld> ClientViewAt() =>
		Main.netMode == NetmodeID.MultiplayerClient && TerrainPrediction.PlayerMatterAt != null
			? TerrainPrediction.PlayerCellWorld
			: null;

	internal static bool Blocked(int x, int y, int type) =>
		(IsTorch(type) || IsFallingTile(type)) &&
		LooseFootingContacts.World is { } world && LooseFooting.OccupiesTile(world, x, y, ClientViewAt());

	/// <summary>
	/// Prevents a landing falling-block projectile from overwriting Noita physical matter (which would violently evict it)
	/// or placing a falling tile directly over shallow non-supporting Noita matter (which would re-fall in an infinite loop).
	/// Returning true causes <c>WorldGen.PlaceTile</c> to fail so vanilla <c>Projectile.Kill</c> cleanly drops the block item.
	/// </summary>
	internal static bool ShouldBlockFallingLanding(int x, int y, int type)
	{
		if (!WorldGen.InWorld(x, y) || LooseFootingContacts.World is not { } world)
			return false;
		Func<int, int, CellWorld> viewAt = ClientViewAt();
		if (LooseFooting.OccupiesTile(world, x, y, viewAt))
			return true;
		return IsFallingTile(type) && WorldGen.InWorld(x, y + 1) &&
			LooseFooting.OccupiesTile(world, x, y + 1, viewAt) &&
			WorldGen.BlockBelowMakesSandFall(x, y);
	}

	// Vanilla broadcasts placement messages even when its server-side placement fails.
	// Return the authoritative tile to the placing player before that broadcast.
	internal static bool RejectPlacement(MessageBuffer buffer, int start, int length)
	{
		ReadOnlySpan<byte> packet = buffer.readBuffer.AsSpan(start, length);
		int offset;
		if (packet.Length >= 9 && packet[0] == MessageID.TileManipulation && packet[1] is 1 or 21)
			offset = 2;
		else if (packet.Length >= 12 && packet[0] == MessageID.PlaceObject)
			offset = 1;
		else return false;
		int x = BitConverter.ToInt16(packet[offset..]), y = BitConverter.ToInt16(packet[(offset + 2)..]);
		int type = BitConverter.ToInt16(packet[(offset + 4)..]);
		if (!WorldGen.InWorld(x, y, 10) || !Blocked(x, y, type)) return false;
		if (Netplay.Clients[buffer.whoAmI].TileSections[Netplay.GetSectionX(x), Netplay.GetSectionY(y)])
			NetMessage.SendTileSquare(buffer.whoAmI, x, y);
		return true;
	}
}

public sealed class LooseTorchCursor : ModSystem
{
	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	public override void Load()
	{
		IL_SmartCursorHelper.Step_Torch += FilterTorchCandidates;
		IL_SmartCursorHelper.Step_BlocksLines += FilterFallingBlockCandidates;
		IL_SmartCursorHelper.Step_BlocksFilling += FilterFallingBlockCandidates;
	}

	public override void Unload()
	{
		IL_SmartCursorHelper.Step_Torch -= FilterTorchCandidates;
		IL_SmartCursorHelper.Step_BlocksLines -= FilterFallingBlockCandidates;
		IL_SmartCursorHelper.Step_BlocksFilling -= FilterFallingBlockCandidates;
	}

	private static void FilterTorchCandidates(ILContext il)
	{
		// Step_Torch has finished checking reach, liquid, supports and torch spacing here.
		// Filter the list before Terraria chooses its nearest candidate, including its empty-list path.
		var cursor = new ILCursor(il);
		cursor.GotoNext(MoveType.After, i => i.MatchLdsfld(typeof(SmartCursorHelper), "_targets") &&
			i.Next?.Operand is MethodReference { Name: "get_Count" });
		cursor.Emit(OpCodes.Dup);
		cursor.EmitDelegate<Action<List<Tuple<int, int>>>>(targets => targets.RemoveAll(Occupied));
	}

	private static void FilterFallingBlockCandidates(ILContext il)
	{
		Type usageType = typeof(SmartCursorHelper).GetNestedType("SmartCursorUsageInfo", BindingFlags.NonPublic)
			?? throw new MissingMemberException(nameof(SmartCursorHelper), "SmartCursorUsageInfo");
		FieldInfo itemField = usageType.GetField("item", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
			?? throw new MissingFieldException("SmartCursorUsageInfo", "item");

		var cursor = new ILCursor(il);
		cursor.GotoNext(MoveType.After, i => i.MatchLdsfld(typeof(SmartCursorHelper), "_targets") &&
			i.Next?.Operand is MethodReference { Name: "get_Count" });
		cursor.Emit(OpCodes.Dup);
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldfld, itemField);
		cursor.EmitDelegate<Action<List<Tuple<int, int>>, Item>>((targets, item) => {
			if (item != null && LooseTorchPlacement.IsFallingTile(item.createTile))
				targets.RemoveAll(Occupied);
		});
	}

	private static bool Occupied(Tuple<int, int> target) =>
		LooseFootingContacts.World is { } world &&
		LooseFooting.OccupiesTile(world, target.Item1, target.Item2, LooseTorchPlacement.ClientViewAt());
}
