using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Perks;

/// <summary>
/// One slot inside a Holy Mountain Perk Pouch.
/// Stored perk prefixes are retained here without applying secondary accessory bonuses while inside the pouch.
/// </summary>
public readonly record struct PerkPouchSlot(string PerkId, byte Prefix, bool Suspended)
{
	public static readonly PerkPouchSlot Empty = new("", 0, false);

	public bool IsEmpty => string.IsNullOrEmpty(PerkId);

	public static PerkPouchSlot Normalize(PerkPouchSlot slot) =>
		string.IsNullOrWhiteSpace(slot.PerkId) ? Empty : new(slot.PerkId.Trim(), slot.Prefix, slot.Suspended);
}

/// <summary>
/// Pure container rules for the Holy Mountain Perk Pouch (capacity scaling by progression tier,
/// accessory-only and anti-nesting checks, duplicate-perk prevention, suspend toggles, and non-destructive over-cap preservation).
/// </summary>
public static class PerkPouchRules
{
	public const int MaxSlots = 8;
	public const string EligibleCarrier = "accessory";
	public const string WandOathPerkId = "NO_WAND_EDITING";

	public static int ActiveCapacity(int tier) => tier switch {
		<= 0 => 2,
		1 or 2 => 3,
		3 => 4,
		4 => 5,
		5 => 6,
		6 => 7,
		_ => MaxSlots,
	};

	public static bool IsOverCapacity(int slotIndex, int tier) =>
		slotIndex < 0 || slotIndex >= MaxSlots || slotIndex >= ActiveCapacity(tier);

	public static bool IsEligibleCarrier(string carrier) =>
		string.Equals(carrier, EligibleCarrier, StringComparison.Ordinal);

	public static PerkPouchSlot[] CreateEmpty()
	{
		var slots = new PerkPouchSlot[MaxSlots];
		Array.Fill(slots, PerkPouchSlot.Empty);
		return slots;
	}

	public static PerkPouchSlot[] NormalizeSlots(IEnumerable<PerkPouchSlot> slots)
	{
		PerkPouchSlot[] result = CreateEmpty();
		if (slots == null)
			return result;
		var seen = new HashSet<string>(StringComparer.Ordinal);
		int index = 0;
		foreach (PerkPouchSlot raw in slots) {
			if (index >= MaxSlots)
				break;
			PerkPouchSlot normalized = PerkPouchSlot.Normalize(raw);
			if (!normalized.IsEmpty && seen.Add(normalized.PerkId))
				result[index] = normalized;
			index++;
		}
		return result;
	}

	public static bool ContainsPerk(ReadOnlySpan<PerkPouchSlot> slots, string perkId, int ignoreSlot = -1)
	{
		if (string.IsNullOrWhiteSpace(perkId))
			return false;
		string trimmed = perkId.Trim();
		int limit = Math.Min(MaxSlots, slots.Length);
		for (int i = 0; i < limit; i++) {
			if (i == ignoreSlot)
				continue;
			PerkPouchSlot slot = slots[i];
			if (!slot.IsEmpty && string.Equals(slot.PerkId, trimmed, StringComparison.Ordinal))
				return true;
		}
		return false;
	}

	public static int FindFirstEmptyActiveSlot(ReadOnlySpan<PerkPouchSlot> slots, int tier)
	{
		int cap = Math.Min(ActiveCapacity(tier), slots.Length);
		for (int i = 0; i < cap; i++) {
			if (slots[i].IsEmpty)
				return i;
		}
		return -1;
	}

	public static bool CanInsertAt(ReadOnlySpan<PerkPouchSlot> slots, int slotIndex, int tier, string perkId, string carrier) =>
		slots.Length >= MaxSlots &&
		slotIndex is >= 0 and < MaxSlots &&
		!IsOverCapacity(slotIndex, tier) &&
		slots[slotIndex].IsEmpty &&
		!string.IsNullOrWhiteSpace(perkId) &&
		IsEligibleCarrier(carrier) &&
		!ContainsPerk(slots, perkId);

	public static bool CanSwapAt(ReadOnlySpan<PerkPouchSlot> slots, int slotIndex, int tier, string perkId, string carrier) =>
		slots.Length >= MaxSlots &&
		slotIndex is >= 0 and < MaxSlots &&
		!IsOverCapacity(slotIndex, tier) &&
		!slots[slotIndex].IsEmpty &&
		!string.IsNullOrWhiteSpace(perkId) &&
		IsEligibleCarrier(carrier) &&
		!ContainsPerk(slots, perkId, ignoreSlot: slotIndex);

	public static bool CanTakeFrom(ReadOnlySpan<PerkPouchSlot> slots, int slotIndex) =>
		slotIndex >= 0 && slotIndex < Math.Min(MaxSlots, slots.Length) && !slots[slotIndex].IsEmpty;

	public static bool CanToggleSuspended(ReadOnlySpan<PerkPouchSlot> slots, int slotIndex, int tier) =>
		slotIndex >= 0 && slotIndex < Math.Min(MaxSlots, slots.Length) &&
		!IsOverCapacity(slotIndex, tier) &&
		!slots[slotIndex].IsEmpty;

	public static bool TryInsert(Span<PerkPouchSlot> slots, int slotIndex, int tier, string perkId, byte prefix, string carrier)
	{
		if (!CanInsertAt(slots, slotIndex, tier, perkId, carrier))
			return false;
		slots[slotIndex] = new PerkPouchSlot(perkId.Trim(), prefix, false);
		return true;
	}

	public static bool TryQuickInsert(Span<PerkPouchSlot> slots, int tier, string perkId, byte prefix, string carrier, out int insertedSlot)
	{
		insertedSlot = FindFirstEmptyActiveSlot(slots, tier);
		if (insertedSlot < 0)
			return false;
		if (!TryInsert(slots, insertedSlot, tier, perkId, prefix, carrier)) {
			insertedSlot = -1;
			return false;
		}
		return true;
	}

	public static bool TryTake(Span<PerkPouchSlot> slots, int slotIndex, out PerkPouchSlot taken)
	{
		if (!CanTakeFrom(slots, slotIndex)) {
			taken = PerkPouchSlot.Empty;
			return false;
		}
		taken = slots[slotIndex];
		slots[slotIndex] = PerkPouchSlot.Empty;
		return true;
	}

	public static bool TrySwap(Span<PerkPouchSlot> slots, int slotIndex, int tier, string perkId, byte prefix, string carrier, out PerkPouchSlot previous)
	{
		if (!CanSwapAt(slots, slotIndex, tier, perkId, carrier)) {
			previous = PerkPouchSlot.Empty;
			return false;
		}
		previous = slots[slotIndex];
		slots[slotIndex] = new PerkPouchSlot(perkId.Trim(), prefix, false);
		return true;
	}

	public static bool TryToggleSuspended(Span<PerkPouchSlot> slots, int slotIndex, int tier, out bool suspended)
	{
		if (!CanToggleSuspended(slots, slotIndex, tier)) {
			suspended = false;
			return false;
		}
		PerkPouchSlot current = slots[slotIndex];
		suspended = !current.Suspended;
		slots[slotIndex] = current with { Suspended = suspended };
		return true;
	}

	public static bool IsEffectivelyActive(ReadOnlySpan<PerkPouchSlot> slots, int slotIndex, int tier) =>
		slotIndex >= 0 &&
		slotIndex < Math.Min(MaxSlots, slots.Length) &&
		!IsOverCapacity(slotIndex, tier) &&
		!slots[slotIndex].IsEmpty &&
		!slots[slotIndex].Suspended;

	public static IEnumerable<PerkPouchSlot> ActiveEquippedSlots(PerkPouchSlot[] slots, int tier)
	{
		if (slots == null)
			yield break;
		int limit = Math.Min(ActiveCapacity(tier), slots.Length);
		for (int i = 0; i < limit; i++) {
			PerkPouchSlot slot = slots[i];
			if (!slot.IsEmpty && !slot.Suspended)
				yield return slot;
		}
	}

	public static bool ResetsWandOathOnSuspendToggle(PerkPouchSlot before, PerkPouchSlot after) =>
		!before.IsEmpty &&
		string.Equals(before.PerkId, WandOathPerkId, StringComparison.Ordinal) &&
		!before.Suspended &&
		after.Suspended;

	public static bool ResetsWandOathOnRemoval(PerkPouchSlot removed) =>
		!removed.IsEmpty &&
		string.Equals(removed.PerkId, WandOathPerkId, StringComparison.Ordinal) &&
		!removed.Suspended;
}
