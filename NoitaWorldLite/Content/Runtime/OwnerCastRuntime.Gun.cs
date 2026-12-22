using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

internal sealed partial class OwnerCastRuntime
{
	private sealed class Attempt(CastInputKey key, long localFrame, long? admittedClock, HeldGun gun)
	{
		internal readonly CastInputKey Key = key;
		internal readonly long LocalFrame = localFrame;
		internal readonly long? AdmittedClock = admittedClock;
		internal readonly ulong Before = gun.Deck, Layout = gun.Layout;
		internal readonly string[] Modifiers = gun.Modifiers;
		internal readonly bool Unlimited = gun.Unlimited;
		internal CastStatus Status;
		internal WandDrawReceipt Local;
		internal WandDrawReceipt? Formal;
		internal long FormalClock = -1;
		internal bool? FormalAdmitted;
		internal WandCastCheckpoint After;
		internal bool Withdrawn;

		internal long? NextInputReady(WandDrawReceipt receipt) => Formal.HasValue
			? (FormalAdmitted == true && FormalClock >= 0 ? FormalClock + receipt.Wait : null)
			: AdmittedClock + receipt.Wait;
	}
	// The reliable stream can carry a full gun sample between two otherwise identical accepted draws.
	// Retain the resulting piles so that rebasing them never invokes gun actions, shot callbacks or visuals again.
	private static readonly Dictionary<CastInputKey, Attempt> Predicted = new();
	private static readonly Queue<CastInputKey> InputOrder = new();
	private static uint _discardedThrough;
	private static void Remember(Attempt attempt)
	{
		Predicted.Add(attempt.Key, attempt);
		InputOrder.Enqueue(attempt.Key);
		if (InputOrder.Count > WandUpdateQueue.RetainedResults) {
			var old = InputOrder.Dequeue();
			if (Predicted.Remove(old, out var evicted) && evicted.Status == CastStatus.Accepted)
				_discardedThrough = old.Input;
		}
	}
	private static void RequireCheckpoint(HeldGun gun, uint through)
	{
		gun.Ready = false;
		gun.RequireThrough = Math.Max(gun.RequireThrough, through);
		CastPredictionBridge.RequestCheckpoint(gun.Id);
	}
	private static void Withdraw(Attempt attempt, HeldGun gun, string reason, long frame,
		CastStatus? formalStatus = null, WandDrawReceipt? formal = null)
	{
		if (attempt.Withdrawn || attempt.Status != CastStatus.Accepted) return;
		attempt.Withdrawn = true;
		RuntimeTestHooks.CastCorrection?.Invoke(CastEventKey.Root(attempt.Key), "gun/" + reason, (int)(formalStatus ?? attempt.Status));
		RuntimeDiagnostics.Observer?.Event("cast_chain_gun_withdraw", new {
			input = attempt.Key.Input, attempt.Key.Wand, hostUpdate = Main.GameUpdateCount, at = frame,
			attempt.LocalFrame, reason, status = attempt.Status.ToString(), formalStatus = formalStatus?.ToString(),
			local = attempt.Local, formal = formal ?? attempt.Formal, expectedDeck = attempt.Before,
			currentDeck = gun?.Deck, expectedLayout = attempt.Layout, currentLayout = gun?.Layout,
			hasCheckpoint = attempt.After != null, ready = gun?.Ready, currentMana = gun?.State.Mana,
			nextCastFrame = gun?.State.NextCastFrame, charged = gun?.ChargedThrough, applied = gun?.Applied,
			requireThrough = gun?.RequireThrough, modifiers = gun?.Modifiers, expectedModifiers = attempt.Modifiers,
			unlimited = gun?.Unlimited, expectedUnlimited = attempt.Unlimited
		});
		World?.Cancel(attempt.Key);
	}

	private static string CheckpointDifference(Attempt attempt, HeldGun gun, long at)
	{
		if (!gun.Ready) return "checkpointMissing";
		if (attempt.Layout != gun.Layout) return "layout";
		if (attempt.After == null) return "pilesMissing";
		if (attempt.Formal.HasValue) return null;
		if (attempt.Before != gun.Deck) return "precedingDeck";
		if (!gun.State.CanCast(at)) return "cooldown";
		if (attempt.Unlimited != gun.Unlimited) return "unlimited";
		if (!attempt.Modifiers.SequenceEqual(gun.Modifiers)) return "modifiers";
		return SameAvailableMana(gun.State.Mana, attempt.Local.Mana + attempt.Local.WandSpent) ? null : "availableMana";
	}

	private static void AdoptGun(HeldGun gun)
	{
		var previous = _gun;
		_gun = gun;
		if (previous?.Id == gun.Id && previous.ActiveInputReady(gun.Layout, gun.State.NextCastFrame) is long carriedReady)
			gun.SetInputReady(gun.Layout, gun.State.NextCastFrame, carriedReady);
		uint through = Math.Max(_discardedThrough, previous?.Id == gun.Id ? previous.RequireThrough : 0);
		if (gun.Applied < through) RequireCheckpoint(gun, through);
		foreach (var key in InputOrder) {
			if (key.Wand != gun.Id || !Predicted.TryGetValue(key, out var attempt)) continue;
			if (key.Input <= gun.Applied) {
				if (key.Input == gun.Applied && attempt.Status == CastStatus.Accepted && !attempt.Withdrawn && attempt.Layout == gun.Layout)
					gun.SetInputReady(gun.Layout, gun.State.NextCastFrame, attempt.NextInputReady(attempt.Formal ?? attempt.Local));
				Predicted.Remove(key);
				continue;
			}
			if (attempt.Status != CastStatus.Accepted || attempt.Withdrawn) continue;
			long rawAt = Math.Max(gun.ChargedThrough + 1, attempt.LocalFrame + gun.ClockOffset);
			long at = attempt.Formal?.Frame ?? (WandUpdateQueue.ResolveOwnerAttempt(rawAt, gun.State.NextCastFrame,
				attempt.AdmittedClock, gun.ActiveInputReady(gun.Layout, gun.State.NextCastFrame), out long resolvedAt) ? resolvedAt : rawAt);
			ChargeTo(gun, at - 1);
			if (CheckpointDifference(attempt, gun, at) is { } reason) {
				Withdraw(attempt, gun, reason, at);
				RequireCheckpoint(gun, key.Input);
				continue;
			}
			var receipt = attempt.Formal ?? attempt.Local;
			float mana = attempt.Formal?.Mana ?? Math.Clamp(gun.State.Mana - receipt.WandSpent, 0f, gun.State.Stats.ManaMax);
			gun.Carried[gun.ActiveIndex] = gun.State = World.Gun.RestoreCheckpoint(attempt.After);
			gun.State.Mana = mana;
			receipt.ApplyTimers(gun.State, at);
			gun.SetInputReady(gun.Layout, gun.State.NextCastFrame, attempt.NextInputReady(receipt));
			gun.Deck = receipt.Deck;
			if (attempt.Formal.HasValue) {
				gun.LastDraw = key.Input;
				gun.Charge = receipt.Charge;
				gun.ChargedThrough = receipt.Charge.RebaseFrame(at, 0);
				gun.ClockOffset = at - attempt.LocalFrame;
			}
			gun.LatestAccepted = key.Input;
		}
	}

	private static bool SameAvailableMana(float actual, float predicted) =>
		Math.Abs(actual - predicted) <= Math.Max(.001f, Math.Abs(actual) * 2e-7f);

	internal static void ReceiveDraw(CastInputKey key, CastStatus status, WandDrawReceipt? proof, long clock = -1, bool admitted = false)
	{
		if (key.Input > _manaAckedThrough) _manaAckedThrough = key.Input;
		int predictedBackupSpent = _unackedBackupByInput.Remove(key.Input, out int pendingSpent) ? pendingSpent : 0;
		int officialBackupSpent = status == CastStatus.Accepted && proof.HasValue ? proof.Value.BackupSpent : 0;
		int backupDelta = officialBackupSpent - predictedBackupSpent;
		if (backupDelta != 0)
			TerrariaBackupMana.ReconcileLocalSpend(Main.LocalPlayer, Main.LocalPlayer?.HeldItem, backupDelta);

		var gun = _gun?.Id == key.Wand ? _gun : null;
		if (!Predicted.TryGetValue(key, out var attempt)) {
			if (status == CastStatus.Accepted && gun != null && key.Input > gun.Applied) RequireCheckpoint(gun, key.Input);
			return;
		}
		string difference = status != CastStatus.Accepted || attempt.Status != status ? "acceptance"
			: !proof.HasValue ? "receiptMissing" : attempt.Local.Difference(proof.Value);
		if (difference != null) {
			bool changed = attempt.Status == CastStatus.Accepted || status == CastStatus.Accepted;
			if (attempt.Status == CastStatus.Accepted) CastRecoil.RequestBaseline(key);
			Withdraw(attempt, gun, difference, proof?.Frame ?? NoitaWand.Frame, status, proof);
			Predicted.Remove(key);
			if (changed && gun != null && key.Input > gun.Applied) RequireCheckpoint(gun, key.Input);
			return;
		}
		var official = proof.Value;
		attempt.Formal = official;
		attempt.FormalClock = clock;
		attempt.FormalAdmitted = admitted;
		if (gun == null || key.Input <= Math.Max(gun.Applied, gun.LastDraw) || !gun.Ready) return;
		gun.LastDraw = key.Input;
		long offset = official.Frame - attempt.LocalFrame;
		float mana = official.Mana;
		var charge = official.Charge;
		long charged = charge.RebaseFrame(official.Frame, 0);
		var latest = official;
		long latestFrame = official.Frame;
		long? latestInputReady = admitted && clock >= 0 ? clock + official.Wait : null;
		if (gun.LatestAccepted > key.Input)
			foreach (var later in InputOrder) {
				if (later.Input <= key.Input || later.Wand != gun.Id || !Predicted.TryGetValue(later, out var next) ||
					next.Status != CastStatus.Accepted || next.Withdrawn) continue;
				long nextNative = latestFrame + latest.Wait;
				if (!WandUpdateQueue.ResolveOwnerAttempt(next.LocalFrame + offset, nextNative, next.AdmittedClock, latestInputReady, out long at)) {
					RequireCheckpoint(gun, later.Input);
					return;
				}
				long elapsed = Math.Max(0, at - 1 - charged);
				float available = charge.Project(mana, gun.State.Stats.ManaMax, gun.State.Stats.ManaChargeSpeed, elapsed);
				float expectedWandBefore = next.Local.Mana + next.Local.WandSpent;
				if (available < next.Local.WandSpent && !SameAvailableMana(available, next.Local.WandSpent) ||
					next.Local.BackupSpent > 0 && !SameAvailableMana(available, expectedWandBefore)) {
					RequireCheckpoint(gun, later.Input);
					return;
				}
				charged += elapsed;
				charge = charge.Advance(elapsed);
				mana = Math.Clamp(available - next.Local.WandSpent, 0f, gun.State.Stats.ManaMax);
				latest = next.Local;
				latestFrame = at;
				latestInputReady = next.AdmittedClock + next.Local.Wait;
			}
		// The other carried wands have already recharged up to the previous local boundary.
		// Move that boundary to the receipt clock, projecting only the sampled wand again.
		long displayThrough = Math.Max(charged, gun.ChargedThrough - gun.ClockOffset + offset);
		long remaining = displayThrough - charged;
		gun.State.Mana = charge.Project(mana, gun.State.Stats.ManaMax, gun.State.Stats.ManaChargeSpeed, remaining);
		gun.ChargedThrough = displayThrough;
		gun.Charge = charge.Advance(remaining);
		latest.ApplyTimers(gun.State, latestFrame);
		gun.SetInputReady(gun.Layout, gun.State.NextCastFrame, latestInputReady);
		gun.ClockOffset = offset;
	}

	internal static void InvalidateForLayoutChange(Guid wandId)
	{
		if (_gun == null || wandId == Guid.Empty) return;
		// Any carried wand's refreshed uses or dirty deck can change either the active wand or ZETA's carried pool.
		// Defer the request until after the current packet drain so a same-tick server Checkpoint cancels it cleanly.
		_gun.Ready = false;
		if (Main.LocalPlayer?.HeldItem?.ModItem is NoitaWand held && held.NetworkId == _gun.Id)
			CastPredictionBridge.DeferCheckpointRequest(_gun.Id);
	}

	internal static void NotifyWandSwitchedAway(Guid previousWandId)
	{
		if (_gun != null && _gun.Id == previousWandId)
			_gun.Ready = false;
	}

	internal static WandState DisplayState(NoitaWand wand, ref long frame)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient && _gun is { Ready: true } gun && gun.Id == wand.NetworkId &&
			Main.LocalPlayer.HeldItem.ModItem == wand) {
			frame += gun.ClockOffset;
			return gun.State;
		}
		return wand.State;
	}
}
