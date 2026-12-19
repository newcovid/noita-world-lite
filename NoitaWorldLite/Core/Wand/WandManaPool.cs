using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Wand;

/// <summary>
/// Post-cast mana settlement across a wand's own pool and the caster's Terraria backup mana pool.
/// </summary>
public readonly record struct WandManaSettlement(
	float WandManaAfter,
	int BackupManaAfter,
	int BackupManaSpent,
	float EffectiveManaBefore,
	float EffectiveManaAfter);

/// <summary>
/// Combines a wand's own mana with the caster's backup (Terraria) mana pool for a cast.
/// Wand mana is always spent first; excess spend drains the backup pool seamlessly while total
/// effective mana (wand + backup) is exposed to gun.lua and mana-scaling spells such as DAMAGE_FOREVER.
/// </summary>
public readonly record struct WandManaPool(int BackupMana, int BackupManaMax)
{
	/// <summary>Tolerance for IEEE-754 rounding noise when converting float gun.lua spend to integer backup mana.</summary>
	private const float PrecisionEpsilon = 1e-4f;

	public static readonly WandManaPool None = default;

	/// <summary>Sanitized non-negative current backup mana.</summary>
	public int AvailableBackup => Math.Max(0, BackupMana);

	/// <summary>Sanitized non-negative maximum backup mana (at least <see cref="AvailableBackup"/>).</summary>
	public int MaximumBackup => Math.Max(AvailableBackup, Math.Max(0, BackupManaMax));

	/// <summary>Total available mana seen by gun.lua and mana-scaling spells during a cast.</summary>
	public float EffectiveMana(float wandMana) => NonNegative(wandMana) + AvailableBackup;

	/// <summary>Total maximum mana capacity of the wand plus the caster's backup pool.</summary>
	public float EffectiveManaMax(float wandManaMax) => NonNegative(wandManaMax) + MaximumBackup;

	/// <summary>
	/// Settles post-cast combined mana returned by gun.lua back into wand mana and backup mana:
	/// - Net spend (&gt; 0): deducts wand mana first, then integer backup mana; fractional remainder from
	///   integer backup deduction returns to the wand (clamped to <paramref name="wandManaMax"/>) for exact conservation.
	/// - Net gain (&lt; 0, e.g. MANA_REDUCE / BLOOD_MAGIC): recharges wand mana up to <paramref name="wandManaMax"/>
	///   without overflowing backup mana.
	/// </summary>
	public WandManaSettlement Settle(float wandManaBefore, float wandManaMax, float combinedBefore, float combinedAfter)
	{
		float wandBefore = NonNegative(wandManaBefore);
		float wandMax = NonNegative(wandManaMax);
		int backupBefore = AvailableBackup;
		float before = NonNegative(combinedBefore);
		float after = FiniteOrZero(combinedAfter);
		float delta = before - after;

		if (delta > PrecisionEpsilon) {
			float wandSpent = Math.Min(wandBefore, delta);
			float overflow = delta - wandSpent;
			if (overflow <= PrecisionEpsilon || backupBefore == 0) {
				float wandAfter = Math.Clamp(wandBefore - wandSpent, 0f, wandMax);
				return new(wandAfter, backupBefore, 0, before, wandAfter + backupBefore);
			}
			int backupSpent = Math.Clamp((int)MathF.Ceiling(overflow - PrecisionEpsilon), 0, backupBefore);
			float change = Math.Max(0f, backupSpent - overflow);
			float settledWand = Math.Clamp(change, 0f, wandMax);
			int backupAfter = backupBefore - backupSpent;
			return new(settledWand, backupAfter, backupSpent, before, settledWand + backupAfter);
		}

		if (delta < -PrecisionEpsilon) {
			float gain = -delta;
			float settledWand = Math.Clamp(wandBefore + gain, 0f, wandMax);
			return new(settledWand, backupBefore, 0, before, settledWand + backupBefore);
		}

		float unchangedWand = Math.Clamp(wandBefore, 0f, wandMax);
		return new(unchangedWand, backupBefore, 0, before, unchangedWand + backupBefore);
	}

	/// <summary>
	/// Conservative minimum mana required to play the next cast without failing mana checks,
	/// used by Mana Flower auto-potion triggers so potions are not wasted unnecessarily.
	/// </summary>
	public static float EstimateNextCastMana(WandState wand, ActionCatalog catalog, bool unlimited, IReadOnlyList<string> upcomingDeckIds = null)
	{
		if (wand?.Stats == null || catalog == null) return 0f;

		float alwaysCastBonus = 0f;
		foreach (string id in wand.Stats.AlwaysCasts) {
			if (catalog[id] is { Mana: < 0f } permanent)
				alwaysCastBonus += -permanent.Mana;
		}

		var playable = new List<ActionInfo>();
		if (upcomingDeckIds != null && upcomingDeckIds.Count > 0) {
			foreach (string id in upcomingDeckIds)
				if (catalog[id] is { } info) playable.Add(info);
		}
		else if (wand.Slots != null) {
			foreach (WandSlot slot in wand.Slots) {
				if (slot == null || catalog[slot.ActionId] is not { } info) continue;
				if (slot.UsesRemaining == 0 && !(unlimited && info.CanBeUnlimited)) continue;
				playable.Add(info);
			}
		}

		if (playable.Count == 0) return 0f;

		if (wand.Stats.Shuffle) {
			float minimumPositive = float.PositiveInfinity;
			foreach (ActionInfo action in playable)
				if (action.Mana > 0f && action.Mana < minimumPositive)
					minimumPositive = action.Mana;
			if (!float.IsFinite(minimumPositive)) return 0f;
			return Math.Max(0f, minimumPositive - alwaysCastBonus);
		}

		int drawsRemaining = Math.Max(1, wand.Stats.ActionsPerRound);
		float runningSpent = -alwaysCastBonus;
		float peakRequired = 0f;
		for (int i = 0; i < playable.Count && drawsRemaining > 0; i++) {
			ActionInfo action = playable[i];
			if (action.Mana > 0f) {
				runningSpent += action.Mana;
				if (runningSpent > peakRequired) peakRequired = runningSpent;
			}
			else if (action.Mana < 0f) {
				runningSpent += action.Mana;
			}

			// Modifiers and DrawMany cards continue drawing within the same shot; projectiles/utilities consume one draw.
			if (action.Type is not (ActionType.Modifier or ActionType.DrawMany))
				drawsRemaining--;
		}
		return peakRequired;
	}

	/// <summary>
	/// Reconciles server-side backup mana against a client-sampled pre-cast value while preserving exact
	/// server authority over unacknowledged casts (preventing both double-deduction and unpredicted free mana).
	/// </summary>
	public static int ReconcileAuthoritativeBackupMana(int clientBackupMana, int unackedPredictedSpent,
		int serverSpentSinceAck, int serverBackupManaMax)
	{
		int max = Math.Max(0, serverBackupManaMax);
		long reconciled = (long)Math.Max(0, clientBackupMana) + Math.Max(0, unackedPredictedSpent) - Math.Max(0, serverSpentSinceAck);
		return (int)Math.Clamp(reconciled, 0, max);
	}

	/// <summary>
	/// Computes the combined HUD mana bar fill fractions: backup reserve on the left (spent second)
	/// and the wand's own mana on the right (spent first).
	/// </summary>
	public static (float TotalFraction, float BackupFraction, bool Visible) HudBarFill(
		float wandMana, float wandManaMax, int backupMana, int backupManaMax)
	{
		var pool = new WandManaPool(backupMana, backupManaMax);
		float totalMax = pool.EffectiveManaMax(wandManaMax);
		if (totalMax <= 0f) return (0f, 0f, false);
		float backup = pool.AvailableBackup;
		float total = pool.EffectiveMana(wandMana);
		return (Math.Clamp(total / totalMax, 0f, 1f), Math.Clamp(backup / totalMax, 0f, 1f), true);
	}

	private static float FiniteOrZero(float value) => float.IsFinite(value) ? value : 0f;
	private static float NonNegative(float value) => Math.Max(0f, FiniteOrZero(value));
}
