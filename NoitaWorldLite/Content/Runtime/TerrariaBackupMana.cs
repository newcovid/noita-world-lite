using System;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Bridges Terraria's player mana (<see cref="Player.statMana"/> / <see cref="Player.statManaMax2"/>),
/// mana regen delay, Mana Flower auto-potion, and multiplayer <see cref="MessageID.PlayerMana"/> sync
/// with <see cref="WandManaPool"/>.
/// </summary>
internal static class TerrariaBackupMana
{
	/// <summary>Current Terraria backup mana pool for a player (0/0 when unavailable).</summary>
	internal static WandManaPool PoolOf(Player player)
	{
		if (player == null) return WandManaPool.None;
		int max = Math.Max(0, player.statManaMax2);
		int current = Math.Clamp(player.statMana, 0, max);
		return new WandManaPool(current, max);
	}

	/// <summary>
	/// Checks if the owning local player needs Mana Flower auto-potion before casting, triggering
	/// vanilla <see cref="Player.QuickMana"/> at most once per cast attempt (never looping).
	/// </summary>
	internal static WandManaPool PrepareBeforeCast(Player player, Item heldItem, WandState state,
		WandEngine engine, ActionCatalog catalog, bool unlimited, out bool autoPotionTriggered, float? wandManaOverride = null)
	{
		autoPotionTriggered = false;
		WandManaPool pool = PoolOf(player);
		if (player == null || Main.netMode == NetmodeID.Server || player.whoAmI != Main.myPlayer ||
			state == null || catalog == null || !player.manaFlower || player.statMana >= player.statManaMax2)
			return pool;

		var upcoming = engine?.PeekUpcomingDeck(state, unlimited);
		float demand = WandManaPool.EstimateNextCastMana(state, catalog, unlimited, upcoming);
		float available = pool.EffectiveMana(wandManaOverride ?? state.Mana);
		if (demand <= available + 1e-4f)
			return pool;

		int missing = Math.Max(1, (int)MathF.Ceiling(demand - available));
		if (heldItem != null)
			CombinedHooks.OnMissingMana(player, heldItem, missing);
		if (player.manaFlower && player.statMana < player.statManaMax2) {
			int before = player.statMana;
			player.QuickMana();
			autoPotionTriggered = player.statMana > before;
		}
		return PoolOf(player);
	}

	/// <summary>
	/// Applies post-cast Terraria backup mana consumption and regen delay; if the cast still hit
	/// insufficient mana on the owning client and Mana Flower has not yet fired this cast, triggers
	/// <see cref="Player.QuickMana"/> once for the next shot.
	/// </summary>
	internal static void ApplyCastSpend(Player player, Item heldItem, CastResult result, bool autoPotionAlreadyTriggered)
	{
		if (player == null || result == null) return;
		if (result.BackupManaSpent > 0)
			ConsumeBackupMana(player, heldItem, result.BackupManaSpent);
		if (result.NotEnoughMana && !autoPotionAlreadyTriggered &&
			Main.netMode != NetmodeID.Server && player.whoAmI == Main.myPlayer) {
			if (heldItem != null)
				CombinedHooks.OnMissingMana(player, heldItem, 1);
			if (player.manaFlower && player.statMana < player.statManaMax2)
				player.QuickMana();
		}
	}

	/// <summary>
	/// Adjusts local Terraria mana when a multiplayer cast receipt differs from prediction
	/// (positive delta deducts remaining spend; negative delta refunds over-predicted or rejected spend).
	/// </summary>
	internal static void ReconcileLocalSpend(Player player, Item heldItem, int deltaBackupSpent)
	{
		if (player == null || deltaBackupSpent == 0) return;
		if (deltaBackupSpent > 0) {
			ConsumeBackupMana(player, heldItem, deltaBackupSpent);
			return;
		}
		int max = Math.Max(0, player.statManaMax2);
		player.statMana = Math.Clamp(player.statMana - deltaBackupSpent, 0, max);
	}

	private static void ConsumeBackupMana(Player player, Item heldItem, int amount)
	{
		if (amount <= 0) return;
		if (heldItem != null)
			CombinedHooks.OnConsumeMana(player, heldItem, amount);
		player.statMana = Math.Max(0, player.statMana - amount);
		player.manaRegenDelay = (int)player.maxRegenDelay;
		if (Main.netMode == NetmodeID.Server)
			NetMessage.SendData(MessageID.PlayerMana, -1, player.whoAmI, null, player.whoAmI);
	}
}
