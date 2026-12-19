using System;
using System.Linq;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Items;

/// <summary>A local native save marker for a specific ordinary Core during the insertion checkpoint.</summary>
public sealed class MagicStorageCoreMark : GlobalItem
{
	internal Guid Owner;
	internal Guid Carrier;

	public override bool InstancePerEntity => true;

	public override bool AppliesToEntity(Item entity, bool lateInstantiation) =>
		lateInstantiation && IsCore(entity);

	internal static bool IsCore(Item item)
	{
		if (item?.ModItem is not { } modItem || modItem.Mod.Name != "MagicStorage")
			return false;
		for (Type type = modItem.GetType(); type != null; type = type.BaseType)
			if (type.FullName == "MagicStorage.Items.BaseStorageCore")
				return true;
		return false;
	}

	internal static MagicStorageCoreMark Mark(Item item) =>
		item != null && item.TryGetGlobalItem<MagicStorageCoreMark>(out var mark) ? mark : null;

	internal static bool Match(Item item, Guid owner, Guid carrier) =>
		Mark(item) is { } mark && mark.Owner == owner && mark.Carrier == carrier;

	internal static bool Raw(TagCompound item, Guid owner, Guid carrier)
	{
		if (item.GetString("mod") != "MagicStorage") return false;
		var rows = item.GetList<TagCompound>("globalData").Where(row => row.GetString("mod") == NaturalPotionPayload.ModName &&
			row.GetString("name") == nameof(MagicStorageCoreMark)).Take(2).ToArray();
		return rows is [var row] && row.GetCompound("data").GetString("owner") == owner.ToString("N") &&
			row.GetCompound("data").GetString("carrier") == carrier.ToString("N");
	}

	public override void SaveData(Item item, TagCompound tag)
	{
		if (Owner == Guid.Empty || Carrier == Guid.Empty) return;
		tag["owner"] = Owner.ToString("N");
		tag["carrier"] = Carrier.ToString("N");
	}

	public override void LoadData(Item item, TagCompound tag)
	{
		Guid.TryParseExact(tag.GetString("owner"), "N", out Owner);
		Guid.TryParseExact(tag.GetString("carrier"), "N", out Carrier);
	}
}
