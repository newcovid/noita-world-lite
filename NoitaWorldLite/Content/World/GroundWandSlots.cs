using System;
using NoitaWorld.Content.Items;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.World;

internal static class GroundWandSlots
{
	internal static GroundWandKey Key(int slot, NoitaWand wand) => new((ushort)slot, wand.NetworkId, wand.GroundDropId);

	internal static bool Managed(Item item) => item is { active: true, ModItem: NoitaWand { GroundWandFile: not null } wand } &&
		wand.GroundDropId != Guid.Empty;

	internal static bool Locate(GroundWandKey key, out Item item)
	{
		item = key.Slot < Main.maxItems ? Main.item[key.Slot] : null;
		return Managed(item) && item.ModItem is NoitaWand wand && key.Matches(key.Slot, wand.NetworkId, wand.GroundDropId);
	}

	internal static void Place(Item item)
	{
		if (item.ModItem is not NoitaWand { GroundWandFile: not null } wand) return;
		if (wand.GroundDropId == Guid.Empty) wand.GroundDropId = Guid.NewGuid();
		wand.GroundCarryId = Guid.Empty;
	}

	internal static void Remove(GroundWandKey key)
	{
		if (!Locate(key, out _)) throw new InvalidOperationException("ground wand changed during its claim");
		Ledger.ClearCustodySlot(Main.item, key.Slot);
		if (Main.netMode == NetmodeID.Server) NetMessage.SendData(MessageID.SyncItem, -1, -1, null, key.Slot);
	}
}
