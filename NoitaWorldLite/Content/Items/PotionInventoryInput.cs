using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Perks;
using Terraria;
using Terraria.GameContent;
using Terraria.GameInput;
using Terraria.ModLoader;
using Terraria.UI;

namespace NoitaWorld.Content.Items;

/// <summary>Routes a click on an owned potion slot to its inventory transaction.</summary>
public sealed class PotionInventoryInput : ModSystem
{
	public override void Load()
	{
		if (Main.dedServ) return;
		On_ItemSlot.RightClick_ItemArray_int_int += RightClickInventory;
		On_ItemSlot.Draw_SpriteBatch_ItemArray_int_int_Vector2_Color += DrawHotbar;
	}

	public override void Unload()
	{
		if (Main.dedServ) return;
		On_ItemSlot.RightClick_ItemArray_int_int -= RightClickInventory;
		On_ItemSlot.Draw_SpriteBatch_ItemArray_int_int_Vector2_Color -= DrawHotbar;
	}

	private static void RightClickInventory(On_ItemSlot.orig_RightClick_ItemArray_int_int original, Item[] inventory, int context, int slot)
	{
		if (context == ItemSlot.Context.InventoryItem && Main.playerInventory && TryDrink(inventory, slot))
			return;
		original(inventory, context, slot);
	}

	private static void DrawHotbar(On_ItemSlot.orig_Draw_SpriteBatch_ItemArray_int_int_Vector2_Color original,
		SpriteBatch batch, Item[] inventory, int context, int slot, Vector2 position, Color light)
	{
		// The closed hotbar only calls ItemSlot.Draw. Its hover rectangle uses this same position and scale.
		if (context == ItemSlot.Context.HotbarItem && !Main.playerInventory && slot is >= 0 and < 10 &&
			Main.mouseRight && Main.mouseRightRelease && !Main.LocalPlayer.hbLocked && !Main.LocalPlayer.channel &&
			Main.mouseX >= position.X && Main.mouseY >= position.Y &&
			Main.mouseX <= position.X + TextureAssets.InventoryBack.Value.Width * Main.inventoryScale &&
			Main.mouseY <= position.Y + TextureAssets.InventoryBack.Value.Height * Main.inventoryScale)
			TryDrink(inventory, slot);
		original(batch, inventory, context, slot, position, light);
	}

	// Use the stock hotbar layout to exclude the icon under a newly moved pointer before the next draw.
	internal static bool OverClosedHotbar()
	{
		if (Main.playerInventory || TextureAssets.InventoryBack is not { IsLoaded: true, Value: { } icon }) return false;
		float mouseX = Main.mouseX / Main.UIScale, mouseY = Main.mouseY / Main.UIScale;
		int x = 20;
		foreach (float scale in Main.hotbarScale) {
			int y = (int)(20 + 22 * (1 - scale));
			if (mouseX >= x && mouseX <= x + icon.Width * scale && mouseY >= y && mouseY <= y + icon.Height * scale)
				return true;
			x += (int)(icon.Width * scale) + 4;
		}
		return false;
	}

	private static bool TryDrink(Item[] inventory, int slot)
	{
		var player = Main.LocalPlayer;
		if (Main.gameMenu || Main.blockMouse || PlayerInput.IgnoreMouseInterface || !Main.mouseItem.IsAir ||
			!Main.mouseRight || !Main.mouseRightRelease || !ReferenceEquals(inventory, player.inventory) ||
			(uint)slot >= (uint)inventory.Length || inventory[slot].ModItem is not NoitaThing { IsPotion: true } potion)
			return false;
		Main.mouseRightRelease = false;
		player.mouseInterface = true;
		player.GetModPlayer<LitePerkDiet>().DrinkClickedBottle(slot, potion);
		return true;
	}
}
