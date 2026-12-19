using System;
using System.Collections.Generic;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using NoitaWorld.Core.Cells;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

public sealed class LooseTorchPlacement : GlobalTile
{
	public override bool CanPlace(int i, int j, int type) => !Blocked(i, j, type);

	internal static bool Blocked(int x, int y, int type) =>
		(uint)type < (uint)TileID.Sets.Torch.Length && TileID.Sets.Torch[type] &&
		LooseFootingContacts.World is { } world && LooseFooting.OccupiesTile(world, x, y);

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
	public override void Load() => IL_SmartCursorHelper.Step_Torch += FilterCandidates;
	public override void Unload() => IL_SmartCursorHelper.Step_Torch -= FilterCandidates;

	private static void FilterCandidates(ILContext il)
	{
		// Step_Torch has finished checking reach, liquid, supports and torch spacing here.
		// Filter the list before Terraria chooses its nearest candidate, including its empty-list path.
		var cursor = new ILCursor(il);
		cursor.GotoNext(MoveType.After, i => i.MatchLdsfld(typeof(SmartCursorHelper), "_targets") &&
			i.Next?.Operand is MethodReference { Name: "get_Count" });
		cursor.Emit(OpCodes.Dup);
		cursor.EmitDelegate<Action<List<Tuple<int, int>>>>(targets => targets.RemoveAll(Occupied));
	}

	private static bool Occupied(Tuple<int, int> target) =>
		LooseFootingContacts.World is { } world && LooseFooting.OccupiesTile(world, target.Item1, target.Item2);
}
