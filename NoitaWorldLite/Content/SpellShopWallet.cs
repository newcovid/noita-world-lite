using System;
using System.Linq;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core;
using NoitaWorld.Core.Lite;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content;

/// <summary>Coin snapshots for vendor spell purchases and deterministic backpack + Piggy Bank spell-wallet settlement.</summary>
internal static class SpellShopWallet
{
	private static readonly (long Denomination, int Type)[] CoinTypes = [
		(GoldEconomy.Platinum, ItemID.PlatinumCoin),
		(GoldEconomy.Gold, ItemID.GoldCoin),
		(GoldEconomy.Silver, ItemID.SilverCoin),
		(1L, ItemID.CopperCoin),
	];

	private static Item[][] Accounts(Player player) => [player.inventory, player.bank.item, player.bank2.item, player.bank3.item, player.bank4.item];

	internal static Item[][] Capture(Player player) => Accounts(player).Select(inv => inv.Select(item => item.Clone()).ToArray()).ToArray();

	internal static void Restore(Player player, Item[][] snapshot)
	{
		var accounts = Accounts(player);
		for (int i = 0; i < accounts.Length; i++) Array.Copy(snapshot[i], accounts[i], snapshot[i].Length);
	}

	private static long Copper(Player player)
	{
		var accounts = Accounts(player);
		long count = Utils.CoinsCount(out _, accounts[0], 54, 55, 56, 57, 58);
		for (int bank = 1; bank < accounts.Length; bank++) count += Utils.CoinsCount(out _, accounts[bank]);
		return count;
	}

	internal static bool Debit(Player player, long price, Func<bool> nativeBuy, Item[][] snapshot = null)
	{
		snapshot ??= Capture(player);
		long before = Copper(player);
		bool paid = false;
		try {
			paid = nativeBuy() && Copper(player) == before - price;
			return paid;
		}
		finally {
			// Native change may reuse an emptied coin slot and overwrite its own rollback record.
			if (!paid) Restore(player, snapshot);
		}
	}

	internal static (Item[] Carried, Item[] Bank) CaptureSpellWallet(Player player)
	{
		var carried = new Item[GoldEconomy.CarriedSlots];
		for (int i = 0; i < carried.Length; i++) carried[i] = player.inventory[i].Clone();
		var bank = new Item[GoldEconomy.PiggyBankSlots];
		Item[] sourceBank = player.bank.item;
		for (int i = 0; i < bank.Length; i++) bank[i] = sourceBank[i].Clone();
		return (carried, bank);
	}

	internal static void RestoreSpellWallet(Player player, (Item[] Carried, Item[] Bank) snapshot)
	{
		Array.Copy(snapshot.Carried, player.inventory, snapshot.Carried.Length);
		Array.Copy(snapshot.Bank, player.bank.item, snapshot.Bank.Length);
	}

	internal static long CarriedCopper(Player player)
	{
		long total = 0;
		for (int i = 0; i < GoldEconomy.CarriedSlots; i++) {
			Item item = player.inventory[i];
			if (item.IsACoin) total = checked(total + (long)item.value / 5 * item.stack);
		}
		return total;
	}

	internal static long BankCopper(Player player)
	{
		long total = 0;
		Item[] bank = player.bank.item;
		for (int i = 0; i < GoldEconomy.PiggyBankSlots; i++) {
			Item item = bank[i];
			if (item.IsACoin) total = checked(total + (long)item.value / 5 * item.stack);
		}
		return total;
	}

	internal static long SpellWalletCopper(Player player) => checked(CarriedCopper(player) + BankCopper(player));

	internal static ulong SpellWalletHash(Player player, bool coinsOnly = false)
	{
		ulong hash = NoitaHashing.Fnv64OffsetBasis;
		HashSpan(player.inventory, GoldEconomy.CarriedSlots, coinsOnly, ref hash);
		HashSpan(player.bank.item, GoldEconomy.PiggyBankSlots, coinsOnly, ref hash);
		return hash;
	}

	private static void HashSpan(Item[] items, int length, bool coinsOnly, ref ulong hash)
	{
		for (int i = 0; i < length; i++) {
			Item item = items[i];
			bool empty = item.IsAir || coinsOnly && !item.IsACoin;
			hash = NoitaHashing.Fnv1a64Step(hash, (uint)(empty ? 0 : item.type));
			hash = NoitaHashing.Fnv1a64Step(hash, (uint)(empty ? 0 : item.stack));
		}
	}

	internal static void ReadWalletSlots(Player player, Span<GoldEconomy.WalletSlot> carried, Span<GoldEconomy.WalletSlot> bank)
	{
		for (int i = 0; i < GoldEconomy.CarriedSlots; i++) carried[i] = ToWalletSlot(player.inventory[i]);
		Item[] bankItems = player.bank.item;
		for (int i = 0; i < GoldEconomy.PiggyBankSlots; i++) bank[i] = ToWalletSlot(bankItems[i]);
	}

	internal static bool CanDebitSpellWallet(Player player, long copper, out long fromCarried, out long fromBank)
	{
		Span<GoldEconomy.WalletSlot> carried = stackalloc GoldEconomy.WalletSlot[GoldEconomy.CarriedSlots];
		Span<GoldEconomy.WalletSlot> bank = stackalloc GoldEconomy.WalletSlot[GoldEconomy.PiggyBankSlots];
		ReadWalletSlots(player, carried, bank);
		return GoldEconomy.TryDebit(carried, bank, copper, Item.CommonMaxStack, out fromCarried, out fromBank);
	}

	internal static bool TryDebitSpellWallet(Player player, long copper, bool recordLedger, string debitSource, string changeSource,
		out long fromCarried, out long fromBank)
	{
		Span<GoldEconomy.WalletSlot> beforeCarried = stackalloc GoldEconomy.WalletSlot[GoldEconomy.CarriedSlots];
		Span<GoldEconomy.WalletSlot> beforeBank = stackalloc GoldEconomy.WalletSlot[GoldEconomy.PiggyBankSlots];
		ReadWalletSlots(player, beforeCarried, beforeBank);

		Span<GoldEconomy.WalletSlot> afterCarried = stackalloc GoldEconomy.WalletSlot[GoldEconomy.CarriedSlots];
		Span<GoldEconomy.WalletSlot> afterBank = stackalloc GoldEconomy.WalletSlot[GoldEconomy.PiggyBankSlots];
		beforeCarried.CopyTo(afterCarried);
		beforeBank.CopyTo(afterBank);

		if (!GoldEconomy.TryDebit(afterCarried, afterBank, copper, Item.CommonMaxStack, out fromCarried, out fromBank))
			return false;

		if (recordLedger)
			RecordCoinDelta(beforeCarried, beforeBank, afterCarried, afterBank, debitSource, changeSource);
		ApplyWalletSlots(player.inventory, GoldEconomy.CarriedSlots, afterCarried);
		ApplyWalletSlots(player.bank.item, GoldEconomy.PiggyBankSlots, afterBank);
		return true;
	}

	internal static bool TryCreditSpellWallet(Player player, long carriedCopper, long bankCopper, bool recordLedger,
		string creditSource, string mergeSource)
	{
		Span<GoldEconomy.WalletSlot> beforeCarried = stackalloc GoldEconomy.WalletSlot[GoldEconomy.CarriedSlots];
		Span<GoldEconomy.WalletSlot> beforeBank = stackalloc GoldEconomy.WalletSlot[GoldEconomy.PiggyBankSlots];
		ReadWalletSlots(player, beforeCarried, beforeBank);

		Span<GoldEconomy.WalletSlot> afterCarried = stackalloc GoldEconomy.WalletSlot[GoldEconomy.CarriedSlots];
		Span<GoldEconomy.WalletSlot> afterBank = stackalloc GoldEconomy.WalletSlot[GoldEconomy.PiggyBankSlots];
		beforeCarried.CopyTo(afterCarried);
		beforeBank.CopyTo(afterBank);

		if (!GoldEconomy.TryCredit(afterCarried, afterBank, carriedCopper, bankCopper, Item.CommonMaxStack))
			return false;

		if (recordLedger)
			RecordCoinDelta(beforeCarried, beforeBank, afterCarried, afterBank, mergeSource, creditSource);
		ApplyWalletSlots(player.inventory, GoldEconomy.CarriedSlots, afterCarried);
		ApplyWalletSlots(player.bank.item, GoldEconomy.PiggyBankSlots, afterBank);
		return true;
	}

	internal static void SyncSpellWallet(Player player)
	{
		NetworkSpellMoves.SyncBackpack(player);
		for (int i = 0; i < GoldEconomy.PiggyBankSlots; i++)
			NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, player.whoAmI, PlayerItemSlotID.Bank1_0 + i);
	}

	private static GoldEconomy.WalletSlot ToWalletSlot(Item item)
	{
		if (item == null || item.IsAir) return GoldEconomy.WalletSlot.Empty;
		if (item.IsACoin) return new GoldEconomy.WalletSlot((long)item.value / 5, item.stack);
		return GoldEconomy.WalletSlot.Occupied;
	}

	private static int CoinType(long denomination) => denomination switch {
		GoldEconomy.Platinum => ItemID.PlatinumCoin,
		GoldEconomy.Gold => ItemID.GoldCoin,
		GoldEconomy.Silver => ItemID.SilverCoin,
		1L => ItemID.CopperCoin,
		_ => throw new ArgumentOutOfRangeException(nameof(denomination)),
	};

	private static void ApplyWalletSlots(Item[] target, int length, ReadOnlySpan<GoldEconomy.WalletSlot> desired)
	{
		for (int i = 0; i < length; i++) {
			var slot = desired[i];
			if (slot.IsOccupiedNonCoin) continue;
			if (slot.IsEmpty) {
				if (!target[i].IsAir) target[i].TurnToAir();
				continue;
			}
			int coinType = CoinType(slot.Denomination);
			if (target[i].type == coinType && target[i].stack == slot.Count) continue;
			target[i] = new Item(coinType, slot.Count);
		}
	}

	private static void RecordCoinDelta(
		ReadOnlySpan<GoldEconomy.WalletSlot> beforeCarried,
		ReadOnlySpan<GoldEconomy.WalletSlot> beforeBank,
		ReadOnlySpan<GoldEconomy.WalletSlot> afterCarried,
		ReadOnlySpan<GoldEconomy.WalletSlot> afterBank,
		string retireSource,
		string noteSource)
	{
		foreach (var (denom, itemType) in CoinTypes) {
			long before = CountDenomination(beforeCarried, denom) + CountDenomination(beforeBank, denom);
			long after = CountDenomination(afterCarried, denom) + CountDenomination(afterBank, denom);
			long delta = after - before;
			if (delta < 0) {
				long remaining = -delta;
				while (remaining > 0) {
					int batch = (int)Math.Min(remaining, int.MaxValue);
					Ledger.Retire(retireSource, itemType, batch);
					remaining -= batch;
				}
			}
			else if (delta > 0) {
				long remaining = delta;
				while (remaining > 0) {
					int batch = (int)Math.Min(remaining, Item.CommonMaxStack);
					Ledger.Note(noteSource, new Item(itemType, batch));
					remaining -= batch;
				}
			}
		}
	}

	private static long CountDenomination(ReadOnlySpan<GoldEconomy.WalletSlot> slots, long denomination)
	{
		long count = 0;
		foreach (var slot in slots)
			if (slot.IsCoin && slot.Denomination == denomination) count += slot.Count;
		return count;
	}
}
