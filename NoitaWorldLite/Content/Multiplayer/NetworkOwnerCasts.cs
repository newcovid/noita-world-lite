using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Wand;
using Terraria;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Server-side decisions for the individual updates of the owner's wand input.</summary>
internal static class NetworkOwnerCasts
{
	private sealed class PeerInput
	{
		internal readonly WandUpdateQueue Queue = new();
		internal readonly (uint Input, long Clock, bool Admitted, WandDrawReceipt Draw)[] Draws = new (uint, long, bool, WandDrawReceipt)[WandUpdateQueue.RetainedResults];
		internal long LastSummary = long.MinValue;
		internal Guid PendingSummaryWand;
		internal uint PendingSummaryInput;
		internal bool SummaryDirty;
		internal WandUpdate? Awaiting;
		internal CastInputKey LastHeld;
		internal long AwaitingSince;
		internal bool? Paid;
		internal readonly Queue<(uint Input, int Spent)> BackupSpends = new();
		internal uint BackupSpendPrunedThrough;
		internal bool HasPendingInputs => Queue.Pending > 0 || Awaiting != null;
		internal void PaymentResult(uint input, bool paid) { if (Awaiting?.Intent.Input == input) Paid = paid; }
	}
	private static readonly ConditionalWeakTable<NetworkPeer, PeerInput> Inputs = new();

	internal static void Clear() => Inputs.Clear();

	internal static bool HasPendingInputs(int playerSlot) =>
		NetworkSession.Peers.TryGetValue(playerSlot, out var peer) && Inputs.TryGetValue(peer, out var state) && state.HasPendingInputs;

	internal static uint LastResolved(NetworkPeer peer) => Inputs.TryGetValue(peer, out var state) ? state.Queue.ResolvedThrough : 0;
	internal static bool CanDeferRecoil(NetworkPeer peer, CastInputKey key) => key.Input == peer.LastInput &&
		Inputs.TryGetValue(peer, out var state) && state.LastHeld == key;

	internal static bool TryGetResult(NetworkPeer peer, CastInputKey key, out CastStatus status)
	{
		status = default;
		return key.WorldSession == peer.Guard.World.Session && key.ActorSession == peer.Guard.ActorSession &&
			Inputs.TryGetValue(peer, out var state) && state.Queue.TryResult(key, out status);
	}

	internal static void Receive(NetworkPeer peer, BinaryReader reader)
	{
		var update = WandUpdate.Read(reader);
		Protocol.End(reader);
		if (update.Intent.ActorSession != peer.Guard.ActorSession) throw new InvalidDataException("wand update session");
		var state = Inputs.GetOrCreateValue(peer);
		var key = update.Intent.Key(peer.Guard);
		if (update.Intent.Input <= peer.LastInput) {
			if (state.Queue.TryResult(key, out var received)) SendReceipt(peer, state, key, received);
			return;
		}
		if (update.Intent.Input != Protocol.Next(peer.LastInput)) throw new InvalidDataException("wand update input gap");
		peer.LastInput = update.Intent.Input;
		if (update.Held) {
			state.LastHeld = key;
			long clock=peer.CastClock.Accept(update.Clock,update.Press,update.Intent.Input,(long)Main.GameUpdateCount);
			update=update with { AdmittedClock=clock>=0 ? clock : null };
		}
		long arrived = Environment.TickCount64;
		var refusal = state.Queue.Offer(update, arrived);
		RuntimeDiagnostics.Observer?.Event("cast_chain_input_schedule", new { player = peer.Guard.Sender, input = key.Input,
			press = update.Press, update.Held, admitted = update.AdmittedClock, frame = NoitaWand.Frame, arrived,
			pending = state.Queue.Pending, refused = refusal?.ToString() });
		if (refusal is { } refused) {
			state.Queue.Finish(key, refused);
			SendReceipt(peer, state, key, refused);
		}
		if (update.Press == update.Intent.Input || !update.Held)
			RuntimeDiagnostics.Observer?.Event("wand_trigger", new { player = peer.Guard.Sender, press = update.Press, update.Held, frame = NoitaWand.Frame });
	}

	internal static void UpdateServer(Player player)
	{
		if (!NetworkSession.Peers.TryGetValue(player.whoAmI, out var peer)) return;
		NetworkSession.ProbeAtWandUpdate(peer);
		if (!Inputs.TryGetValue(peer, out var state)) return;
		long frame = NoitaWand.Frame, hostUpdate = (long)Main.GameUpdateCount, now = Environment.TickCount64;
		if (state.Awaiting is { } paid) {
			if (!state.Paid.HasValue && now - state.AwaitingSince < 10000) return;
			bool refused = state.Paid != true;
			state.Awaiting = null;
			state.Paid = null;
			Process(player, peer, state, paid, frame, expired: false, resumed: true, refused);
			return;
		}
		while (state.Queue.Peek(frame, hostUpdate, now, out var update, out bool expired))
			if (!Process(player, peer, state, update, frame, expired, resumed: false, refused: false)) break;
		if (state.SummaryDirty && state.Awaiting == null && !state.HasPendingInputs && frame - state.LastSummary >= 6)
			FlushPendingSummary(player, peer, state, frame);
	}

	private static void FlushPendingSummary(Player player, NetworkPeer peer, PeerInput state, long frame)
	{
		if (!state.SummaryDirty) return;
		Guid wandId = state.PendingSummaryWand;
		uint input = state.PendingSummaryInput;
		state.SummaryDirty = false;
		state.PendingSummaryWand = Guid.Empty;
		if (wandId == Guid.Empty) return;
		NoitaWand dirty = null;
		foreach (Item item in player.inventory)
			if (item?.ModItem is NoitaWand candidate && candidate.NetworkId == wandId) { dirty = candidate; break; }
		if (dirty == null) return;
		NetworkWands.SendResult(peer, input, CastStatus.Accepted, dirty);
		state.LastSummary = frame;
	}

	private static bool Process(Player player, NetworkPeer peer, PeerInput state, WandUpdate update, long frame,
		bool expired, bool resumed, bool refused)
	{
		CastIntent intent = update.Intent;
		var key = intent.Key(peer.Guard);
		var wand = player.inventory[intent.Slot].ModItem as NoitaWand;
		var observe = RuntimeTestHooks.CastWandDecision;
		uint revision = wand?.NetworkRevision ?? 0;
		long nativeReady = wand?.State?.NextCastFrame ?? -1;
		long? inputReady = observe == null ? null : state.Queue.InputReady(update, revision, nativeReady);
		CastStatus status = CastStatus.Accepted;
		if (refused) status = CastStatus.Invalid;
		else if (expired || !WorldReplication.CastReady(peer)) status = CastStatus.NotReady;
		else if (!player.active || player.dead || player.noItems || player.CCed || player.shimmering || player.GetModPlayer<PlayerShape>().Shape != null)
			status = CastStatus.Actor;
		else if (wand == null || wand.NetworkId != intent.Wand || player.selectedItem != intent.Slot) status = CastStatus.Wand;
		else if (!state.Queue.AllowsRevision(update, wand.NetworkRevision) || CastLayout.Fingerprint(wand.State) != update.Layout)
			status = CastStatus.Revision;
		else {
			var timing = state.Queue.Timing(update, wand.NetworkRevision, frame, wand.State.NextCastFrame, (long)Main.GameUpdateCount);
			// A valid input can follow a late payment sooner than the real gun can fire again.
			if (timing == WandUpdateQueue.CastTiming.WaitForServer && !resumed) {
				if (nativeReady > frame) state.Queue.WaitThroughNativeCooldown(nativeReady);
				return false;
			}
			if (timing != WandUpdateQueue.CastTiming.Ready) status = CastStatus.Cooldown;
		}
		if (!resumed) state.Queue.Start(frame, expired);
		if (status == CastStatus.Accepted && !resumed && NativeGoldWallet.DeferCast(peer, intent, state.PaymentResult)) {
			state.Awaiting = update;
			state.AwaitingSince = Environment.TickCount64;
			return false;
		}
		if (status == CastStatus.Accepted) {
			if (update.BackupMana >= 0 && update.ManaAckedThrough >= state.BackupSpendPrunedThrough) {
				while (state.BackupSpends.TryPeek(out var old) && old.Input <= update.ManaAckedThrough)
					state.BackupSpends.Dequeue();
				state.BackupSpendPrunedThrough = Math.Max(state.BackupSpendPrunedThrough, update.ManaAckedThrough);
				int serverSpentSinceAck = 0;
				foreach (var entry in state.BackupSpends)
					if (entry.Input > update.ManaAckedThrough && entry.Input < intent.Input)
						serverSpentSinceAck += entry.Spent;
				player.statMana = WandManaPool.ReconcileAuthoritativeBackupMana(
					update.BackupMana, update.UnackedBackupSpent, serverSpentSinceAck, player.statManaMax2);
			}
			uint before = wand.NetworkRevision;
			long scriptFrame=update.AdmittedClock ?? TWorld.Instance.Frame;
			using var time=TWorld.Instance.BeginScriptTime(key,scriptFrame);
			using var scope = new CastPredictionBridge.FormalScope(key);
			RuntimeDiagnostics.Observer?.Event("cast_chain_projectile_order", new { domain = "authority", key.Input,
				scriptFrame, ranks = TWorld.Instance.ProjectileSlots.Forecast()?.Ranks.ToArray() });
			if (update.SenderTerrain) CastOwnerGround.Grant(peer, key);
			status = NetworkWands.CastOnce(peer, intent with { Revision = before }, out wand);
			if (status != CastStatus.Accepted) CastOwnerGround.Revoke(peer, key);
			if (status == CastStatus.Accepted) {
				int backupSpent = WandCaster.LastResult?.BackupManaSpent ?? 0;
				if (backupSpent > 0) {
					state.BackupSpends.Enqueue((key.Input, backupSpent));
					while (state.BackupSpends.Count > WandUpdateQueue.RetainedResults) {
						var evicted = state.BackupSpends.Dequeue();
						state.BackupSpendPrunedThrough = Math.Max(state.BackupSpendPrunedThrough, evicted.Input);
					}
				}
				state.Queue.CastApplied(update, before, wand.NetworkRevision, frame, wand.State.NextCastFrame);
				state.Draws[key.Input % WandUpdateQueue.RetainedResults] = (key.Input, scriptFrame, update.AdmittedClock.HasValue,
					WandDrawReceipt.Capture(NoitaRuntime.Engine, wand.State, WandCaster.LastResult, frame,
						player.GetModPlayer<WandPlayer>().RechargeSample(wand, frame)));
				RuntimeDiagnostics.Observer?.Event("wand_trigger_cast", new { player = player.whoAmI, press = update.Press, input = key.Input, frame,
					scriptFrame, hostUpdate = Main.GameUpdateCount, gridFrame = MatterSystem.World?.Frame,
					completedGridUpdate = MatterSystem.LastStepHostUpdate, queued = state.Queue.Pending,
					revision = wand.NetworkRevision, wait = wand.State.NextCastFrame - frame, mana = wand.State.Mana,
					backupMana = player.statMana, backupSpent,
					uses = wand.State.Slots.Length > 0 ? wand.State.Slots[0]?.UsesRemaining : null });
			}
		}
		state.Queue.Finish(key, status);
		CastRecoil.Resolved(peer, key);
		observe?.Invoke(new(true, key.Input, (long)Main.GameUpdateCount, frame, update.AdmittedClock, inputReady, nativeReady,
			revision, state.Queue.Pending, expired, status));
		SendReceipt(peer, state, key, status);
		if (status == CastStatus.Accepted && wand != null) {
			if (state.SummaryDirty && state.PendingSummaryWand != wand.NetworkId)
				FlushPendingSummary(player, peer, state, frame);
			state.PendingSummaryWand = wand.NetworkId;
			state.PendingSummaryInput = key.Input;
			state.SummaryDirty = true;
		}
		if (state.SummaryDirty && (wand == null || wand.NetworkId != state.PendingSummaryWand))
			FlushPendingSummary(player, peer, state, frame);
		bool mismatch = status is CastStatus.Revision or CastStatus.Invalid;
		if (state.LastSummary == long.MinValue || frame - state.LastSummary >= 6 || mismatch) {
			NetworkWands.SendResult(peer, key.Input, status, wand);
			state.LastSummary = frame;
			if (wand != null && wand.NetworkId == state.PendingSummaryWand) {
				state.SummaryDirty = false;
				state.PendingSummaryWand = Guid.Empty;
			}
		}
		if (mismatch && wand != null) CastPredictionBridge.RecoverGun(peer, wand);
		return true;
	}

	private static void SendReceipt(NetworkPeer peer, PeerInput state, CastInputKey key, CastStatus status)
	{
		NetworkSession.Send(peer, PacketKind.CastAttemptResult, writer => {
			writer.Write(key.Wand.ToByteArray());
			writer.Write(key.Input);
			writer.Write((byte)status);
			if (status == CastStatus.Accepted) {
				var saved = state.Draws[key.Input % WandUpdateQueue.RetainedResults];
				writer.Write(saved.Input == key.Input ? saved.Clock : -1L);
				bool proof = saved.Input == key.Input;
				writer.Write((byte)((proof ? 1 : 0) | (proof && saved.Admitted ? 2 : 0)));
				if (proof) saved.Draw.Write(writer);
			}
		});
	}

}
