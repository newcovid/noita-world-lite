using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.UI;

namespace NoitaWorld.Content;

/// <summary>Each vendor's rotating spell stock comes from its acquisition source.</summary>
public sealed class NoitaShops : GlobalNPC
{
	public override void ModifyActiveShop(NPC npc, string shopName, Item[] items)
	{
		if (!NoitaRuntime.Available || shopName != NPCShopDatabase.GetShopName(npc.type)) return;
		int tier = Progression.Tier();
		var source = LiteAcquisition.Match("shop", npc.Center, shopNpc: npc.type);
		int slot = 0;
		LiteSpellEntry extraEntry = null;
		if (source != null) {
			var entries = LiteAcquisition.Rules.GetShopStock(source.Id, tier, Main.moonPhase);
			var extra = Main.LocalPlayer.GetModPlayer<LitePerkPlayer>().Has("EXTRA_SHOP_ITEM")
				? LiteAcquisition.Rules.GetPool(source.Id, tier) : null;
			if (extra is { Count: > 0 }) {
				var unlisted = extra.Where(card => !entries.Any(onShelf => onShelf.Id == card.Id)).ToArray();
				IReadOnlyList<LiteSpellEntry> candidates = unlisted.Length > 0 ? unlisted : extra;
				extraEntry = candidates[Main.moonPhase % candidates.Count];
			}
			// tML represents reserved slots with air and leaves the last slot open for these vanilla shops.
			foreach (var entry in entries) {
				while (slot < items.Length - 1 && items[slot] != null) slot++;
				if (slot >= items.Length - 1) break;
				Item card = Progression.SpellItemFor(entry.Id);
				if (card?.ModItem is not SpellItem spell) continue;
				card.shopCustomPrice = entry.Routes.Single(route => route.Source == source.Id).PriceCopper;
				spell.LimitedShopStock = true;
				items[slot++] = card;
			}
		}
		if (NPCID.Search.TryGetName(npc.type, out string npcName)) {
			var flasks = LiteFlaskRecipes.Rules.GetShopStock(npcName, tier, Main.moonPhase,
				Difficulty.Mode == NoitaDifficultyMode.Nightmare);
			foreach (var flaskEntry in flasks) {
				while (slot < items.Length - 1 && items[slot] != null) slot++;
				if (slot >= items.Length - 1) break;
				Item flaskItem = LiteFlaskRecipes.CreateFlaskItem(flaskEntry.Material, flaskEntry.Amount);
				if (flaskItem?.ModItem is not NoitaThing flask) continue;
				flaskItem.shopCustomPrice = flaskEntry.PriceCopper;
				flask.LimitedShopStock = true;
				items[slot++] = flaskItem;
			}
			if (LiteWandRecipes.CreateShopWand(npcName, tier, Main.moonPhase) is { } wandItem) {
				while (slot < items.Length - 1 && items[slot] != null) slot++;
				if (slot < items.Length - 1)
					items[slot++] = wandItem;
			}
		}
		if (extraEntry != null && source != null) {
			while (slot < items.Length - 1 && items[slot] != null) slot++;
			if (slot < items.Length - 1 && Progression.SpellItemFor(extraEntry.Id) is { ModItem: SpellItem extraSpell } extraCard) {
				extraCard.shopCustomPrice = extraEntry.Routes.Single(route => route.Source == source.Id).PriceCopper;
				extraSpell.LimitedShopStock = true;
				items[slot++] = extraCard;
			}
		}
	}
}

public sealed class NoitaShopPlayer : ModPlayer
{
	private Item _stockBeingPurchased;

	public override bool CanBuyItem(NPC vendor, Item[] shopInventory, Item item)
	{
		_stockBeingPurchased = item.ModItem is SpellItem { LimitedShopStock: true } or NoitaThing { LimitedShopStock: true }
			or NoitaWand { LimitedShopStock: true } ? item : null;
		// Terraria can attempt another buy in the same call while fast-buying a slot that just ran out.
		return !item.IsAir;
	}

	public override void PostBuyItem(NPC vendor, Item[] shopInventory, Item item)
	{
		Item stock = _stockBeingPurchased;
		_stockBeingPurchased = null;
		if (stock == null || stock.type != item.type || Array.IndexOf(shopInventory, stock) < 0) return;
		// buyOnce is Terraria's buyback flag and also changes the price. Keep ordinary pricing for fresh stock.
		if (--stock.stack <= 0) stock.TurnToAir();
	}
}

public sealed class NoitaShopPayments : ModSystem
{
	[ThreadStatic] private static Player _buyer;

	public override void Load()
	{
		On_ItemSlot.HandleShopSlot += HandleShopSlot;
		On_Player.PayCurrency += PayCurrency;
	}

	public override void Unload()
	{
		On_Player.PayCurrency -= PayCurrency;
		On_ItemSlot.HandleShopSlot -= HandleShopSlot;
	}

	private static void HandleShopSlot(On_ItemSlot.orig_HandleShopSlot original, Item[] items, int slot, bool right, bool left)
	{
		if (items[slot].ModItem is not (SpellItem or NoitaThing { LimitedShopStock: true } or NoitaWand { LimitedShopStock: true })) {
			original(items, slot, right, left);
			return;
		}
		Player previous = _buyer;
		_buyer = Main.LocalPlayer;
		try { original(items, slot, right, left); }
		finally { _buyer = previous; }
	}

	// The slot handler can inline BuyItem's affordability wrapper before it calls the actual payment.
	private static bool PayCurrency(On_Player.orig_PayCurrency original, Player player, long price, int currency) =>
		ReferenceEquals(player, _buyer) && currency == -1
			? SpellShopWallet.Debit(player, price, () => original(player, price, currency))
			: original(player, price, currency);
}
