using System;
using NoitaWorld.Content.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Perks;

/// <summary>Observes successful native uses without changing Terraria's item or buff processing.</summary>
internal sealed class PerkFoodInput : ModSystem
{
	private sealed record Bite(short Slot, int Type, int Prefix, int Stack, int Strength, NetworkPeer Peer);
	private sealed class Use(Player player, Item held)
	{
		internal readonly Player Player = player;
		internal readonly Item Held = held;
		internal Bite Bite;
	}

	[ThreadStatic] private static Use _use;

	public override void Load()
	{
		if (Main.dedServ) return;
		On_Player.ItemCheck += UseHeld;
		On_Player.QuickBuff += QuickBuff;
		On_Player.QuickHeal += QuickHeal;
	}

	public override void Unload()
	{
		if (Main.dedServ) return;
		On_Player.ItemCheck -= UseHeld;
		On_Player.QuickBuff -= QuickBuff;
		On_Player.QuickHeal -= QuickHeal;
		_use = null;
	}

	private static void UseHeld(On_Player.orig_ItemCheck original, Player player)
	{
		Item held = player.HeldItem;
		if (player.whoAmI == Main.myPlayer && LitePerkDiet.FoodStrength(held) > 0)
			Observe(original.Invoke, player, held);
		else
			original(player);
	}

	private static void QuickBuff(On_Player.orig_QuickBuff original, Player player)
	{
		if (player.whoAmI == Main.myPlayer)
			Observe(original.Invoke, player, null);
		else
			original(player);
	}

	private static void QuickHeal(On_Player.orig_QuickHeal original, Player player)
	{
		if (player.whoAmI == Main.myPlayer)
			Observe(original.Invoke, player, null);
		else
			original(player);
	}

	private static void Observe(Action<Player> original, Player player, Item held)
	{
		var previous = _use;
		var use = new Use(player, held);
		_use = use;
		try { original(player); }
		finally { _use = previous; }
		if (use.Bite is not { } bite ||
			!NetworkNativeFood.IsRemainder(NetworkNativeFood.At(player, bite.Slot), bite.Type, bite.Prefix, bite.Stack))
			return;
		if (Main.netMode == NetmodeID.SinglePlayer)
			player.GetModPlayer<LitePerkDiet>().RecordNativeFood(bite.Type, bite.Strength);
		else if (bite.Peer != null && ReferenceEquals(NetworkSession.Client, bite.Peer))
			NetworkNativeFood.Send(player, bite.Peer, bite.Slot, bite.Type, bite.Prefix, bite.Stack);
	}

	internal static void Consuming(Item item, Player player)
	{
		if (_use is not { Bite: null } use || !ReferenceEquals(use.Player, player) ||
			use.Held != null && !ReferenceEquals(use.Held, item) || item.stack <= 0 ||
			LitePerkDiet.FoodStrength(item) is not (> 0 and var strength))
			return;
		int slot = Array.FindIndex(player.inventory, entry => ReferenceEquals(entry, item));
		if (slot < 0) {
			int bankSlot = Array.FindIndex(player.bank4.item, entry => ReferenceEquals(entry, item));
			if (bankSlot < 0) return;
			slot = PlayerItemSlotID.Bank4_0 + bankSlot;
		}
		var peer = Main.netMode == NetmodeID.MultiplayerClient && NetworkSession.Ready ? NetworkSession.Client : null;
		use.Bite = new((short)slot, item.type, item.prefix, item.stack, strength, peer);
		// ConsumeItem has approved use, but the native stack is still intact here, even just after crafting or moving food.
		if (peer != null)
			NetMessage.SendData(MessageID.SyncEquipment, number: player.whoAmI, number2: slot);
	}
}

internal sealed class PerkDietFood : GlobalItem
{
	public override void OnConsumeItem(Item item, Player player) => PerkFoodInput.Consuming(item, player);
}
