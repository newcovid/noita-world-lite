using Terraria;

namespace NoitaWorld.Content.World;

/// <summary>The native role address of a shared item, also used while projecting its paired role save.</summary>
internal static class PotionStorageCarrier
{
	internal const int Cursor = -1;
	internal const int InventorySlots = 50;
	internal const string InventoryArea = "inventory";
	internal const string TemporaryArea = "temporaryItemSlots";
	internal const string VoidArea = "bank4";

	internal static bool IsVoid(int slot) => slot >= InventorySlots;
	internal static bool IsValid(int slot) => slot is >= Cursor and < InventorySlots + Chest.maxItems;
	internal static int Void(int index) => InventorySlots + index;
	internal static int Index(int slot) => slot == Cursor ? 0 : IsVoid(slot) ? slot - InventorySlots : slot;

	internal static string Area(int slot) => slot == Cursor ? TemporaryArea : IsVoid(slot) ? VoidArea : InventoryArea;
	internal static Item[] Items(Player player, int slot) => IsVoid(slot) ? player.bank4.item : player.inventory;
	internal static Item Read(Player player, int slot) => slot == Cursor ? Main.mouseItem : Items(player, slot)[Index(slot)];
}
