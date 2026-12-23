using System;
using System.Collections.Generic;
using System.Linq;

namespace NoitaWorld.Core.Lite;

/// <summary>All native gold and WalletComponent values use this integer copper basis.</summary>
public static class GoldEconomy
{
	public const long CopperPerGold = 10;
	public const int GoldPerDustCell = 1;
	public const double MoneyMagicDamageDivisor = 25.0;
	public const long Platinum = 1_000_000, Gold = 10_000, Silver = 100;
	public const int BackpackMainSlots = 50, BackpackCoinSlots = 4, CarriedSlots = BackpackMainSlots + BackpackCoinSlots, PiggyBankSlots = 40;
	public const int DefaultMaxStack = 9999, WalletWindowCasts = 4, MaxEstimatedWalletCalls = 65536;
	private const long MaxSingleMoneyMagicCost = 240_000, MaxCostThresholdCopper = 4_800_000;
	private static readonly long[] DescendingDenominations = [Platinum, Gold, Silver, 1L];
	private static readonly long[] AscendingDenominations = [1L, Silver, Gold, Platinum];

	public readonly record struct Stack(long Denomination, int Count);

	/// <summary>A coin slot (Denomination in {1, 100, 10_000, 1_000_000}), an empty slot (0, 0), or a non-coin item (-1, 1).</summary>
	public readonly record struct WalletSlot(long Denomination, int Count)
	{
		public static WalletSlot Empty => default;
		public static WalletSlot Occupied => new(-1, 1);
		public bool IsEmpty => Denomination == 0 && Count == 0;
		public bool IsOccupiedNonCoin => Denomination < 0;
		public bool IsCoin => Denomination is 1 or Silver or Gold or Platinum && Count > 0;
		public long Copper => IsCoin ? checked(Denomination * Count) : 0;
	}

	public static long Copper(long gold) => checked(gold * CopperPerGold);
	public static long DustCopper(int cells) => Copper(checked((long)cells * GoldPerDustCell));
	public static long WholeGold(long copper) => copper / CopperPerGold;

	/// <summary>A native wallet write changes whole gold; its sub-gold copper remainder is retained.</summary>
	public static long WalletDelta(long copper, long gold) => checked(Copper(gold) - Copper(WholeGold(copper)));

	public static bool IsDust(string material) => material is "gold" or "gold_radioactive";
	/// <summary>gun_actions.lua MONEY_MAGIC, before it adds the paid projectile damage.</summary>
	public static long MoneyMagicCost(long copper)
	{
		long gold = WholeGold(copper), damage = Math.Min(gold / 20, 24000);
		return damage > 1 && gold >= 10 ? Copper(Math.Max(damage, 10)) : 0;
	}

	/// <summary>
	/// Terraria-calibrated Noita <c>damage_projectile_add</c> for a paid <c>MONEY_MAGIC</c> spend of
	/// <paramref name="spentGold"/> Noita gold: preserves <c>gun_actions.lua</c>'s four-tier spend curve while
	/// dividing by <see cref="MoneyMagicDamageDivisor"/> (25) so native damage numerals map 1:1 to Terraria base
	/// damage (24,000-gold spend cap -> +17.4545 Noita / +436.36 Terraria).
	/// </summary>
	public static double MoneyMagicDamageAdd(long spentGold)
	{
		if (spentGold <= 0) return 0.0;
		double native = spentGold < 120 ? spentGold / 25.0
			: spentGold < 300 ? spentGold / 35.0
			: spentGold < 500 ? spentGold / 45.0
			: spentGold / 55.0;
		return native / MoneyMagicDamageDivisor;
	}
	public static bool UsesWallet(IEnumerable<string> actions, IEnumerable<IEnumerable<string>> carriedWands) =>
		WalletActionCount(actions, carriedWands) > 0;

	public static int WalletActionCount(IEnumerable<string> actions, IEnumerable<IEnumerable<string>> carriedWands)
	{
		string[] own = (actions ?? Array.Empty<string>()).Where(id => !string.IsNullOrEmpty(id)).ToArray();
		string[][] others = (carriedWands ?? Array.Empty<IEnumerable<string>>())
			.Select(wand => (wand ?? Array.Empty<string>()).Where(id => !string.IsNullOrEmpty(id)).ToArray())
			.ToArray();

		static bool Direct(string id) => id is "MONEY_MAGIC" or "RANDOM_SPELL";
		// In gun_actions.lua, DIVIDE_k invokes a modifier k times with dont_draw_actions=true and then draws it once more (k + 1).
		static int DivideFactor(string id) => id switch {
			"DIVIDE_10" => 11,
			"DIVIDE_4" => 5,
			"DIVIDE_3" => 4,
			"DIVIDE_2" => 3,
			_ => 1,
		};
		static int CopyTargets(string id) => id switch {
			"ALPHA" or "GAMMA" or "DRAW_RANDOM" => 1,
			"TAU" => 2,
			"DRAW_RANDOM_X3" or "DRAW_3_RANDOM" => 3,
			_ => 0,
		};
		static bool IsSweepCopy(string id) => id is "OMEGA" or "MU" or "PHI" or "SIGMA";
		static long MulCap(long a, long b) => a >= MaxEstimatedWalletCalls || b <= 1 ? a : Math.Min(MaxEstimatedWalletCalls, a * b);
		static long PowCap(long factor, int exp)
		{
			long result = 1;
			for (int i = 0; i < exp && result < MaxEstimatedWalletCalls; i++)
				result = MulCap(result, factor);
			return result;
		}

		int ownDirect = own.Count(Direct);
		int nZeta = own.Count(id => id == "ZETA");
		int otherDirectMax = others.Select(wand => wand.Count(Direct)).DefaultIfEmpty(0).Max();
		if (ownDirect == 0 && (nZeta == 0 || otherDirectMax == 0))
			return 0;

		long baseCalls = ownDirect + (otherDirectMax > 0 ? nZeta : 0);
		long amp = 1;
		int maxDivide = 1;
		foreach (string id in own) {
			int d = DivideFactor(id);
			if (d > 1) {
				amp = MulCap(amp, d);
				if (d > maxDivide) maxDivide = d;
			}
		}

		if (nZeta > 0 && others.Length > 0) {
			int otherMaxDivide = others.SelectMany(w => w).Select(DivideFactor).DefaultIfEmpty(1).Max();
			int otherMaxCopy = others.SelectMany(w => w).Select(CopyTargets).DefaultIfEmpty(0).Max();
			bool otherHasSweep = others.SelectMany(w => w).Any(IsSweepCopy);
			maxDivide = Math.Max(maxDivide, otherMaxDivide);
			long zetaFactor = Math.Max(otherMaxDivide, Math.Max(otherHasSweep ? 2 : 1, 1 + otherMaxCopy));
			amp = MulCap(amp, PowCap(zetaFactor, nZeta));
		}

		int copySlots = own.Sum(CopyTargets);
		if (copySlots > 0) {
			long copyAmp = maxDivide > 1 ? Math.Max(1L + copySlots, PowCap(maxDivide, copySlots)) : 1L + copySlots;
			amp = MulCap(amp, copyAmp);
		}

		int sweepCount = own.Count(IsSweepCopy);
		if (sweepCount > 0)
			amp = MulCap(amp, PowCap(Math.Max(2, maxDivide), sweepCount));

		return (int)Math.Min(MaxEstimatedWalletCalls, MulCap(Math.Min(MaxEstimatedWalletCalls, baseCalls), amp));
	}

	/// <summary>Maximum copper spent across up to <paramref name="walletActions"/> sequential MONEY_MAGIC deductions.</summary>
	public static long MaxCastSpend(long totalCopper, int walletActions)
	{
		if (totalCopper < 0) throw new ArgumentOutOfRangeException(nameof(totalCopper));
		if (totalCopper == 0 || walletActions <= 0) return 0;
		long remaining = totalCopper;
		int left = walletActions;
		if (remaining > MaxCostThresholdCopper) {
			long bulkCalls = Math.Min(left, (remaining - MaxCostThresholdCopper) / MaxSingleMoneyMagicCost + 1);
			remaining -= bulkCalls * MaxSingleMoneyMagicCost;
			left -= (int)bulkCalls;
		}
		while (left > 0) {
			long cost = MoneyMagicCost(remaining);
			if (cost <= 0 || cost > remaining) break;
			remaining -= cost;
			left--;
		}
		return totalCopper - remaining;
	}

	public static long SumCopper(ReadOnlySpan<WalletSlot> slots)
	{
		long total = 0;
		foreach (var slot in slots)
			if (slot.IsCoin) total = checked(total + slot.Copper);
		return total;
	}

	public static long AvailableCopper(ReadOnlySpan<WalletSlot> carried, ReadOnlySpan<WalletSlot> bank) =>
		checked(SumCopper(carried) + SumCopper(bank));

	/// <summary>Fund consecutive casts without draining large Piggy Bank reserves that cannot be spent in one window.</summary>
	public static long PlannedDeposit(long carriedCopper, long bankCopper, int walletActions = 1)
	{
		if (carriedCopper < 0 || bankCopper < 0) throw new ArgumentOutOfRangeException();
		long total = checked(carriedCopper + bankCopper);
		long singleCost = MoneyMagicCost(total);
		if (singleCost <= 0) return 0;
		long casts = Math.Max(WalletWindowCasts, Math.Max(1L, walletActions) * 2L);
		long windowBudget = singleCost > long.MaxValue / casts ? long.MaxValue : singleCost * casts;
		long budget = Math.Max(carriedCopper, windowBudget);
		return Math.Min(total, budget);
	}

	/// <summary>Spending consumes carried deposit first and Piggy Bank deposit second; unused funds return in reverse.</summary>
	public static (long CarriedRefund, long BankRefund) RefundSplit(long balance, long bankDeposit)
	{
		if (balance < 0 || bankDeposit < 0) throw new ArgumentOutOfRangeException();
		long bankRefund = Math.Min(balance, bankDeposit);
		return (balance - bankRefund, bankRefund);
	}

	/// <summary>
	/// Deterministically debit <paramref name="copper"/> in strict order: backpack coin slots (50..53),
	/// backpack main slots (0..49), then Piggy Bank (0..39). Exact change is condensed into the active
	/// partition first; returns false with zero mutation if funds or change slots are insufficient.
	/// </summary>
	public static bool TryDebit(Span<WalletSlot> carried, Span<WalletSlot> bank, long copper, int maxStack,
		out long fromCarried, out long fromBank)
	{
		ValidateWalletSpans(carried, bank, maxStack);
		if (copper < 0) throw new ArgumentOutOfRangeException(nameof(copper));
		fromCarried = fromBank = 0;
		if (copper == 0) return true;

		long carriedTotal = SumCopper(carried), bankTotal = SumCopper(bank);
		if (checked(carriedTotal + bankTotal) < copper) return false;

		Span<WalletSlot> nextCarried = stackalloc WalletSlot[CarriedSlots];
		Span<WalletSlot> nextBank = stackalloc WalletSlot[PiggyBankSlots];
		carried.CopyTo(nextCarried);
		bank.CopyTo(nextBank);

		long takeCarried = Math.Min(carriedTotal, copper);
		long takeBank = copper - takeCarried;
		Span<WalletSlot> mainSlots = nextCarried[..BackpackMainSlots];
		Span<WalletSlot> coinSlots = nextCarried.Slice(BackpackMainSlots, BackpackCoinSlots);

		if (takeCarried == carriedTotal) {
			ClearCoinSlots(nextCarried);
		}
		else if (takeCarried > 0) {
			long coinValue = SumCopper(coinSlots);
			if (coinValue >= takeCarried) {
				ConsumeAscending(coinSlots, takeCarried, out long change);
				if (!TryPlaceAll(change, maxStack, coinSlots, mainSlots, nextBank)) return false;
			}
			else {
				ClearCoinSlots(coinSlots);
				ConsumeAscending(mainSlots, takeCarried - coinValue, out long change);
				if (!TryPlaceAll(change, maxStack, coinSlots, mainSlots, nextBank)) return false;
			}
		}

		if (takeBank == bankTotal) {
			ClearCoinSlots(nextBank);
		}
		else if (takeBank > 0) {
			ConsumeAscending(nextBank, takeBank, out long change);
			if (!TryPlaceAll(change, maxStack, nextBank, coinSlots, mainSlots)) return false;
		}

		if (AvailableCopper(nextCarried, nextBank) != checked(carriedTotal + bankTotal - copper))
			throw new InvalidOperationException("wallet debit conservation invariant");

		nextCarried.CopyTo(carried);
		nextBank.CopyTo(bank);
		fromCarried = takeCarried;
		fromBank = takeBank;
		return true;
	}

	/// <summary>Return unused Piggy Bank funds to Piggy Bank first and carried funds to coin slots first.</summary>
	public static bool TryCredit(Span<WalletSlot> carried, Span<WalletSlot> bank, long carriedCopper, long bankCopper, int maxStack)
	{
		ValidateWalletSpans(carried, bank, maxStack);
		if (carriedCopper < 0 || bankCopper < 0) throw new ArgumentOutOfRangeException();
		if (carriedCopper == 0 && bankCopper == 0) return true;

		long before = AvailableCopper(carried, bank);
		Span<WalletSlot> nextCarried = stackalloc WalletSlot[CarriedSlots];
		Span<WalletSlot> nextBank = stackalloc WalletSlot[PiggyBankSlots];
		carried.CopyTo(nextCarried);
		bank.CopyTo(nextBank);
		Span<WalletSlot> mainSlots = nextCarried[..BackpackMainSlots];
		Span<WalletSlot> coinSlots = nextCarried.Slice(BackpackMainSlots, BackpackCoinSlots);

		if (!TryPlaceAll(bankCopper, maxStack, nextBank, coinSlots, mainSlots)) return false;
		if (!TryPlaceAll(carriedCopper, maxStack, coinSlots, mainSlots, nextBank)) return false;
		if (AvailableCopper(nextCarried, nextBank) != checked(before + carriedCopper + bankCopper))
			throw new InvalidOperationException("wallet credit conservation invariant");

		nextCarried.CopyTo(carried);
		nextBank.CopyTo(bank);
		return true;
	}

	private static void ValidateWalletSpans(ReadOnlySpan<WalletSlot> carried, ReadOnlySpan<WalletSlot> bank, int maxStack)
	{
		if (carried.Length != CarriedSlots) throw new ArgumentException("Carried wallet requires 54 slots.", nameof(carried));
		if (bank.Length != PiggyBankSlots) throw new ArgumentException("Piggy Bank requires 40 slots.", nameof(bank));
		if (maxStack < 100) throw new ArgumentOutOfRangeException(nameof(maxStack));
	}

	private static void ClearCoinSlots(Span<WalletSlot> slots)
	{
		for (int i = 0; i < slots.Length; i++)
			if (slots[i].IsCoin) slots[i] = WalletSlot.Empty;
	}

	private static void ConsumeAscending(Span<WalletSlot> slots, long needed, out long change)
	{
		long collected = 0;
		foreach (long denom in AscendingDenominations) {
			for (int i = 0; i < slots.Length && collected < needed; i++) {
				var slot = slots[i];
				if (!slot.IsCoin || slot.Denomination != denom) continue;
				long shortfall = needed - collected;
				int take = (int)Math.Min(slot.Count, (shortfall + denom - 1) / denom);
				collected = checked(collected + denom * take);
				int left = slot.Count - take;
				slots[i] = left > 0 ? new WalletSlot(denom, left) : WalletSlot.Empty;
			}
			if (collected >= needed) break;
		}
		if (collected < needed) throw new InvalidOperationException("insufficient partition funds");
		change = collected - needed;
	}

	private static bool TryPlaceAll(long copper, int maxStack, Span<WalletSlot> first, Span<WalletSlot> second, Span<WalletSlot> third)
	{
		long rem = DepositIntoPartition(first, copper, maxStack);
		rem = DepositIntoPartition(second, rem, maxStack);
		rem = DepositIntoPartition(third, rem, maxStack);
		return rem == 0;
	}

	private static long DepositIntoPartition(Span<WalletSlot> partition, long addCopper, int maxStack)
	{
		if (addCopper <= 0) return 0;
		Span<int> usable = stackalloc int[partition.Length];
		int count = 0;
		for (int i = 0; i < partition.Length; i++)
			if (partition[i].IsCoin) usable[count++] = i;
		for (int i = 0; i < partition.Length; i++)
			if (partition[i].IsEmpty) usable[count++] = i;
		if (count == 0) return addCopper;

		long combined = checked(SumCopper(partition) + addCopper);
		Stack[] stacks = Split(combined, maxStack).ToArray();
		ClearCoinSlots(partition);
		int placedCount = Math.Min(count, stacks.Length);
		long placedCopper = 0;
		for (int i = 0; i < placedCount; i++) {
			partition[usable[i]] = new WalletSlot(stacks[i].Denomination, stacks[i].Count);
			placedCopper = checked(placedCopper + stacks[i].Denomination * stacks[i].Count);
		}
		return combined - placedCopper;
	}

	/// <summary>Exact stacks, largest denomination first; even huge nuggets respect the host's stack cap.</summary>
	public static IEnumerable<Stack> Split(long copper, int maxStack)
	{
		if (copper < 0) throw new ArgumentOutOfRangeException(nameof(copper));
		if (maxStack < 1) throw new ArgumentOutOfRangeException(nameof(maxStack));
		foreach (long value in DescendingDenominations) {
			long count = copper / value;
			copper %= value;
			while (count > 0) {
				int take = (int)Math.Min(count, maxStack);
				count -= take;
				yield return new(value, take);
			}
		}
	}

	public static int StackCount(long copper, int maxStack, int limit)
	{
		if (copper < 0 || maxStack < 1 || limit < 1) throw new ArgumentOutOfRangeException();
		long result = 0;
		foreach (long value in DescendingDenominations) {
			long count = copper / value;
			result += count / maxStack + (count % maxStack > 0 ? 1 : 0);
			if (result >= limit) return limit;
			copper %= value;
		}
		return (int)result;
	}

	/// <summary>gold_explosion.lua, with one equipped copy; its input is native gold, never copper.</summary>
	public static (float Radius, float Damage) Explosion(long gold)
	{
		float magnitude = gold / (10f + gold * 0.01f);
		return (magnitude + 16, (magnitude + 1.5f) * 0.4f);
	}
}
