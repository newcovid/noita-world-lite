using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Perks;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.Default;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Perks;

/// <summary>
/// Holy Mountain Perk Pouch: a unique accessory container holding up to 8 accessory perks
/// (2–8 active slots scaled by world progression), with per-slot suspend toggles,
/// prefix isolation/preservation, and non-destructive over-cap retention.
/// </summary>
public sealed class PerkPouchItem : ModItem
{
	private PerkPouchSlot[] _slots = PerkPouchRules.CreateEmpty();

	public Guid PouchId { get; private set; }
	public PerkPouchSlot[] Slots => _slots;

	protected override bool CloneNewInstances => true;
	public override string Texture => $"{Mod.Name}/Content/Perks/PerkPouchItem";

	public override void SetStaticDefaults()
	{
		Item.ResearchUnlockCount = 0;
	}

	public override void SetDefaults()
	{
		PouchId = Guid.NewGuid();
		_slots = PerkPouchRules.CreateEmpty();
		Item.width = 32;
		Item.height = 32;
		Item.accessory = true;
		Item.maxStack = 1;
		Item.rare = ItemRarityID.Blue;
		Item.value = Item.sellPrice(gold: 1);
	}

	public void EnsureIdentity()
	{
		if (PouchId == Guid.Empty)
			PouchId = Guid.NewGuid();
	}

	public void SetState(Guid pouchId, ReadOnlySpan<PerkPouchSlot> slots)
	{
		PouchId = pouchId == Guid.Empty ? Guid.NewGuid() : pouchId;
		var copy = new PerkPouchSlot[PerkPouchRules.MaxSlots];
		Array.Fill(copy, PerkPouchSlot.Empty);
		int count = Math.Min(copy.Length, slots.Length);
		for (int i = 0; i < count; i++)
			copy[i] = slots[i];
		_slots = PerkPouchRules.NormalizeSlots(copy);
	}

	public int FilledCount()
	{
		int count = 0;
		for (int i = 0; i < _slots.Length; i++) {
			if (!_slots[i].IsEmpty)
				count++;
		}
		return count;
	}

	public int ActiveCount(int tier)
	{
		int cap = Math.Min(PerkPouchRules.ActiveCapacity(tier), _slots.Length);
		int count = 0;
		for (int i = 0; i < cap; i++) {
			if (!_slots[i].IsEmpty && !_slots[i].Suspended)
				count++;
		}
		return count;
	}

	public override bool CanStack(Item source) => false;

	public override bool CanEquipAccessory(Player player, int slot, bool modded)
	{
		if (player == null)
			return false;
		for (int i = 3; i < 10; i++) {
			if (!modded && i == slot)
				continue;
			if (player.armor[i]?.ModItem is PerkPouchItem)
				return false;
		}
		if (player.TryGetModPlayer(out ModAccessorySlotPlayer modSlotPlayer) && modSlotPlayer.SlotCount > 0) {
			var loader = LoaderManager.Get<AccessorySlotLoader>();
			int count = modSlotPlayer.SlotCount;
			using var _ = new Main.CurrentPlayerOverride(player);
			for (int i = 0; i < count; i++) {
				if (modded && i == slot)
					continue;
				ModAccessorySlot modSlot = loader.Get(i, player);
				if (modSlot.FunctionalItem?.ModItem is PerkPouchItem)
					return false;
			}
		}
		return true;
	}

	public override void UpdateAccessory(Player player, bool hideVisual)
	{
		int cap = Math.Min(PerkPouchRules.ActiveCapacity(Progression.Tier()), _slots.Length);
		var perkPlayer = player.GetModPlayer<LitePerkPlayer>();
		for (int i = 0; i < cap; i++) {
			PerkPouchSlot slot = _slots[i];
			if (slot.IsEmpty || slot.Suspended)
				continue;
			if (LitePerks.Definition(slot.PerkId) is { } perk)
				perkPlayer.Equip(perk);
		}
	}

	public override ModItem Clone(Item newEntity)
	{
		var clone = (PerkPouchItem)base.Clone(newEntity);
		clone.PouchId = PouchId;
		clone._slots = PerkPouchRules.NormalizeSlots(_slots);
		return clone;
	}

	public override void OnCreated(ItemCreationContext context)
	{
		PouchId = Guid.NewGuid();
		if (context is RecipeItemCreationContext)
			Ledger.Note("crafted perk pouch", Item);
		Item.NetStateChanged();
	}

	public override void SaveData(TagCompound tag)
	{
		SaveFormat.Write(tag);
		EnsureIdentity();
		tag["id"] = PouchId.ToString("N");
		var list = new List<TagCompound>(PerkPouchRules.MaxSlots);
		for (int i = 0; i < _slots.Length; i++) {
			PerkPouchSlot slot = _slots[i];
			if (slot.IsEmpty)
				continue;
			list.Add(new TagCompound {
				["slot"] = i,
				["perk"] = slot.PerkId,
				["prefix"] = slot.Prefix,
				["suspended"] = slot.Suspended,
			});
		}
		tag["slots"] = list;
	}

	public override void LoadData(TagCompound tag)
	{
		SaveFormat.Check(tag);
		PouchId = Guid.TryParse(tag.GetString("id"), out Guid id) && id != Guid.Empty ? id : Guid.NewGuid();
		PerkPouchSlot[] loaded = PerkPouchRules.CreateEmpty();
		if (tag.ContainsKey("slots")) {
			foreach (TagCompound entry in tag.GetList<TagCompound>("slots")) {
				int idx = entry.GetInt("slot");
				if (idx is < 0 or >= PerkPouchRules.MaxSlots)
					continue;
				string perkId = entry.GetString("perk");
				byte prefix = entry.GetByte("prefix");
				bool suspended = entry.GetBool("suspended");
				loaded[idx] = PerkPouchSlot.Normalize(new PerkPouchSlot(perkId, prefix, suspended));
			}
		}
		_slots = PerkPouchRules.NormalizeSlots(loaded);
	}

	public override void NetSend(BinaryWriter writer)
	{
		EnsureIdentity();
		Protocol.WriteGuid(writer, PouchId);
		for (int i = 0; i < PerkPouchRules.MaxSlots; i++) {
			PerkPouchSlot slot = i < _slots.Length ? _slots[i] : PerkPouchSlot.Empty;
			Protocol.Text(writer, slot.IsEmpty ? "" : slot.PerkId, 128);
			if (!slot.IsEmpty) {
				writer.Write(slot.Prefix);
				writer.Write(slot.Suspended);
			}
		}
	}

	public override void NetReceive(BinaryReader reader)
	{
		Guid id = Protocol.Guid(reader);
		PouchId = id != Guid.Empty ? id : Guid.NewGuid();
		PerkPouchSlot[] received = PerkPouchRules.CreateEmpty();
		for (int i = 0; i < PerkPouchRules.MaxSlots; i++) {
			string perkId = Protocol.Text(reader, 128);
			if (string.IsNullOrEmpty(perkId))
				continue;
			byte prefix = reader.ReadByte();
			bool suspended = reader.ReadBoolean();
			received[i] = new PerkPouchSlot(perkId, prefix, suspended);
		}
		_slots = PerkPouchRules.NormalizeSlots(received);
	}

	public override void ModifyTooltips(List<TooltipLine> tooltips)
	{
		if (Main.gameMenu)
			return;
		int cap = PerkPouchRules.ActiveCapacity(Progression.Tier());
		int filledActive = 0;
		int overCapOccupied = 0;
		for (int i = 0; i < _slots.Length; i++) {
			if (_slots[i].IsEmpty)
				continue;
			if (i < cap)
				filledActive++;
			else
				overCapOccupied++;
		}
		tooltips.Add(new TooltipLine(Mod, "PerkPouchCapacity",
			Language.GetTextValue(ModIdentity.LocalizationPrefix + "PerkPouch.CapacityLine", filledActive, cap, PerkPouchRules.MaxSlots)) {
			OverrideColor = new Color(210, 225, 255),
		});
		if (overCapOccupied > 0) {
			tooltips.Add(new TooltipLine(Mod, "PerkPouchOverCap",
				Language.GetTextValue(ModIdentity.LocalizationPrefix + "PerkPouch.OverCapTooltip", overCapOccupied)) {
				OverrideColor = new Color(200, 175, 130),
			});
		}
		for (int i = 0; i < _slots.Length; i++) {
			PerkPouchSlot slot = _slots[i];
			if (slot.IsEmpty)
				continue;
			string perkName = LitePerks.Definition(slot.PerkId) is { } def ? NoitaRuntime.T(def.NameKey) : slot.PerkId;
			string prefixName = slot.Prefix > 0 && slot.Prefix < Lang.prefix.Length ? Lang.prefix[slot.Prefix].Value : "";
			string label = string.IsNullOrWhiteSpace(prefixName) ? perkName : $"{prefixName} {perkName}";
			string state = i >= cap
				? Language.GetTextValue(ModIdentity.LocalizationPrefix + "PerkPouch.SlotOverCapShort")
				: slot.Suspended
					? Language.GetTextValue(ModIdentity.LocalizationPrefix + "PerkPouch.SlotSuspendedShort")
					: Language.GetTextValue(ModIdentity.LocalizationPrefix + "PerkPouch.SlotActiveShort");
			tooltips.Add(new TooltipLine(Mod, "PerkPouchSlot" + i, $"  {label} ({state})") {
				OverrideColor = i >= cap || slot.Suspended ? Color.Silver : new Color(180, 240, 180),
			});
		}
		tooltips.Add(new TooltipLine(Mod, "PerkPouchHint",
			Language.GetTextValue(ModIdentity.LocalizationPrefix + "PerkPouch.OpenHint")) {
			OverrideColor = new Color(180, 180, 210),
		});
	}
}
