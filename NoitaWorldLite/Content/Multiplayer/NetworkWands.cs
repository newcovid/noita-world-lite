using NoitaWorld.Content.Diagnostics;
using System;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Core.Wand;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Multiplayer;

public static class NetworkWands
{
	private static readonly WandOwnership Ownership = new();
	private static readonly Guid[] SentWands = new Guid[SpellMove.Mouse + 1];
	private static uint _input;
	private static long _gateLogged;
	private static string _lastGate;
	public static long Accepted, InventoryCorrections, EditsAccepted, EditsRefused, LayoutsApplied;
	public static void Clear() { Ownership.Clear(); Array.Clear(SentWands); _input = 0; _lastGate = null; _gateLogged = 0; }
	internal static void ObserveInput(Player player, NoitaWand wand)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || player.whoAmI != Main.myPlayer || !player.controlUseItem) return;
		string gate = !NoitaRuntime.Available ? "Noita data unavailable" : !NetworkSession.Ready ? "world baseline pending" :
			!wand.State.Slots.Any(s => s != null) ? "empty wand" :
			"input enabled";
		long now = Environment.TickCount64;
		if (_lastGate != null && now - _gateLogged < 5000) return;
		_lastGate = gate; _gateLogged = now;
		NoitaWorldMod.Instance.Logger.Info($"Wand input: {gate}; slot={player.selectedItem}, revision={wand.NetworkRevision}, wait={Math.Max(0, wand.State.NextCastFrame - NoitaWand.Frame)}, mouseInterface={player.mouseInterface}");
	}

	public static void Reconcile(Player player)
	{
		if (Main.netMode != NetmodeID.Server || !NetworkSession.Peers.ContainsKey(player.whoAmI)) return;
		foreach (Item item in player.inventory)
			if (item.ModItem is NoitaWand wand) {
				var state = Ownership.Adopt(wand.NetworkId, wand.State, wand.NetworkRevision);
				if (state.State != wand.State) InventoryCorrections++;
				wand.State = state.State; wand.NetworkRevision = state.Revision;
			}
	}
	internal static void BeginPeer(Player player)
	{
		var others = NetworkSession.Peers.Keys.Where(id => id != player.whoAmI && Main.player[id].active && Netplay.Clients[id].IsConnected())
			.SelectMany(id => Main.player[id].inventory).Select(i => i.ModItem).OfType<NoitaWand>().Select(w => w.NetworkId).ToHashSet();
		long now = Environment.TickCount64;
		foreach (Item item in player.inventory)
			if (item.ModItem is NoitaWand wand && !others.Contains(wand.NetworkId))
				Ownership.BeginPortableSession(wand.NetworkId, wand.State, wand.NetworkRevision, now);
		Reconcile(player);
	}
	public static bool InterceptSlot(MessageBuffer buffer, int start, int length)
	{
		if (length < 4 || buffer.readBuffer[start] != MessageID.SyncEquipment || buffer.whoAmI is < 0 or >= 255) return false;
		Reconcile(Main.player[buffer.whoAmI]);
		int slot = buffer.readBuffer[start + 2] | buffer.readBuffer[start + 3] << 8;
		return NetworkSpellMoves.Locked(buffer.whoAmI, slot) || NetworkPerkActions.Locked(buffer.whoAmI, slot) ||
			NetworkPotionThrow.Locked(buffer.whoAmI, slot) || Runtime.NativeGoldWallet.Locked(buffer.whoAmI, slot) ||
			NetworkPerkPouch.Locked(buffer.whoAmI, slot);
	}
	public static void AfterSlot(int sender, int slot)
	{
		if (sender is < 0 or >= 255) return;
		Player player = Main.player[sender];
		Reconcile(player);
		if (slot == player.selectedItem && NetworkSession.Peers.TryGetValue(sender, out var peer)) SendHeld(peer);
	}

	// Terraria's inventory comparison can treat two different wands of the same item type as equal.
	// Send every changed wand position, including the cleared source and the cursor.
	internal static void SyncWandSlots(Player player)
	{
		if (Main.gameMenu || !NetworkSession.Ready || NetworkSpellMoves.Busy) return;
		for (int slot = 0; slot < SentWands.Length; slot++) {
			Item item = slot == SpellMove.Mouse ? Main.mouseItem : player.inventory[slot];
			Guid id = item.ModItem is NoitaWand wand && !item.IsAir ? wand.NetworkId : Guid.Empty;
			if (id == SentWands[slot]) continue;
			if (slot == SpellMove.Mouse)
				player.inventory[slot] = item.Clone();
			NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, player.whoAmI, slot);
			SentWands[slot] = id;
		}
	}

	internal static uint NextInput() => _input = Protocol.Next(_input);
	internal static uint LastInput => _input;
	internal static CastStatus CastOnce(NetworkPeer peer, CastIntent intent, out NoitaWand wand)
	{
		Player player = Main.player[peer.Guard.Sender]; Reconcile(player);
		wand = player.inventory[intent.Slot].ModItem as NoitaWand;
		CastStatus status = wand == null ? CastStatus.Wand : CastRules.Validate(intent, peer.Guard.ActorSession, (byte)player.selectedItem,
			wand.NetworkId, wand.NetworkRevision, wand.State, player.active && !player.dead && !player.shimmering, WorldReplication.CastReady(peer), NoitaWand.Frame, NoitaRuntime.Catalog, player.GetModPlayer<LitePerkPlayer>().Unlimited);
		int copies = status == CastStatus.Accepted ? Main.player.Where(p => p.active).SelectMany(p => p.inventory).Count(i => i.ModItem is NoitaWand w && w.NetworkId == intent.Wand) : 0;
		if (status == CastStatus.Accepted && copies != 1) status = CastStatus.Invalid;
		if (status == CastStatus.Accepted && (peer.SpellMovePrepared?.Move.Wand == wand.NetworkId ||
			peer.PerkUsePrepared?.Request.Wand == wand.NetworkId)) status = CastStatus.Cooldown;
		if (status == CastStatus.Accepted && peer.LastWandCastFrame == NoitaWand.Frame) status = CastStatus.Cooldown;
		if (status == CastStatus.Accepted) {
			peer.Aim = new(intent.AimX, intent.AimY);
			var oldMotion = (player.position, player.velocity);
			if (WandCaster.Cast(player, wand, peer.Aim, out uint shotRgb)) {
				wand.NetworkRevision = Protocol.Next(wand.NetworkRevision);
				var owned = Ownership.Adopt(wand.NetworkId, wand.State, wand.NetworkRevision);
				owned.Revision = wand.NetworkRevision;
				owned.LastCastAt = Environment.TickCount64;
				Accepted++; peer.LastWandCastFrame = NoitaWand.Frame;
				if (shotRgb != 0) WandShotFlashReplica.Submit(peer, intent.Slot, wand.NetworkId, shotRgb, intent.Input);
				var impulse = WandCaster.LastRecoil;
				var applied = WandCaster.LastRecoilApplied;
				bool changed = oldMotion != (player.position, player.velocity);
				if (impulse != Vector2.Zero || changed) {
					bool ownRecoil = impulse != Vector2.Zero && !player.dead && oldMotion.position == player.position &&
						Vector2.DistanceSquared(oldMotion.velocity + applied, player.velocity) <= 1e-6f;
					NetworkDamage.Correct(player, player.statLife, changedMotion: changed,
						recoil: ownRecoil ? intent.Key(peer.Guard) : null, impulse: impulse);
				}
			}
			else status = CastStatus.Invalid;
		}
		long now = Environment.TickCount64;
		if (peer.CastLoggedAt == 0 || status != peer.LastCastStatus && now - peer.CastLoggedAt >= 1000 || now - peer.CastLoggedAt >= 5000) {
			peer.CastLoggedAt = now; peer.LastCastStatus = status;
			NoitaWorldMod.Instance.Logger.Info($"Wand result: player={peer.Guard.Sender}, input={intent.Input}, status={status}, slot={intent.Slot}, selected={player.selectedItem}, revision={intent.Revision}/{wand?.NetworkRevision}, copies={copies}");
		}
		return status;
	}
	public static void SendHeld(NetworkPeer peer)
	{
		Player player = Main.player[peer.Guard.Sender]; Reconcile(player);
		if (player.HeldItem.ModItem is NoitaWand wand) {
			SendResult(peer, 0, CastStatus.Accepted, wand);
			CastPredictionBridge.Checkpoint(peer, wand);
		}
	}
	internal static void SendResult(NetworkPeer peer, uint input, CastStatus status, NoitaWand wand)
	{
		if (RuntimeTestHooks.HoldCastResult?.Invoke(peer, input, status) == true) return;
		NetworkSession.Send(peer, PacketKind.CastResult, w => {
			w.Write(input); w.Write((byte)status); w.Write(Environment.TickCount64); w.Write(wand != null);
			if (wand == null) return;
			long frame = NoitaWand.Frame;
			WandState state = wand.State;
			WandRechargeWindow recharge = Main.player[peer.Guard.Sender].GetModPlayer<WandPlayer>().RechargeSample(wand, frame);
			new WandSummary(wand.NetworkId, wand.NetworkRevision, state.Mana, (int)Math.Clamp(state.NextCastFrame - frame, 0, WandTimer.MaxFrames),
				WandTimer.At(state.CastDelayStartFrame, state.CastDelayEndFrame, frame),
				WandTimer.At(state.ReloadStartFrame, state.ReloadEndFrame, frame),
				(byte)Math.Clamp(state.ManaFlashEndFrame - frame, 0, WandState.ManaFlashFrames),
				state.Slots.Select(s => s?.UsesRemaining ?? -1).ToArray(), recharge).Write(w);
		});
	}
	public static void Result(BinaryReader r)
	{
		uint input = r.ReadUInt32(); CastStatus status = (CastStatus)r.ReadByte(); long sentAt = r.ReadInt64(); byte has = r.ReadByte();
		if (input > _input || status > CastStatus.Invalid || has > 1) throw new InvalidDataException("cast result");
		WandSummary s = has != 0 ? WandSummary.Read(r) : null;
		Protocol.End(r);
		double age = WorldReplication.EstimatedAge(sentAt);
		if (s == null) return;
		foreach (Item item in Main.LocalPlayer.inventory)
			if (item.ModItem is NoitaWand wand && wand.NetworkId == s.Wand) {
				if (s.Revision < wand.NetworkRevision) continue;
				if (s.Uses.Length != wand.State.Slots.Length) throw new InvalidDataException("wand slots");
				wand.NetworkRevision = s.Revision;
				long now = NoitaWand.Frame;
				wand.ReceiveMana(s.Mana, s.Recharge, now, age);
				wand.State.NextCastFrame = now + CastFeedback.Remaining(s.Wait, age);
				(wand.State.CastDelayStartFrame, wand.State.CastDelayEndFrame) = s.CastDelay.Rebase(now, age);
				(wand.State.ReloadStartFrame, wand.State.ReloadEndFrame) = s.Reload.Rebase(now, age);
				wand.State.ManaFlashEndFrame = now + CastFeedback.Remaining(s.ManaFlash, age);
				for (int i = 0; i < s.Uses.Length; i++) if (wand.State.Slots[i] is { } slot) slot.UsesRemaining = s.Uses[i];
			}
	}
	internal static void UpdateRevision(NoitaWand wand) =>
		Ownership.Adopt(wand.NetworkId, wand.State, wand.NetworkRevision).Revision = wand.NetworkRevision;

	/// <summary>Server: publish a wand's updated charges and revision.</summary>
	internal static void Push(NetworkPeer peer, NoitaWand wand)
	{
		wand.NetworkRevision = Protocol.Next(wand.NetworkRevision);
		UpdateRevision(wand);
		if (peer.Guard.Ready) SendLayout(peer, wand);
	}

	private static void SendLayout(NetworkPeer peer, NoitaWand wand) =>
		NetworkSession.Send(peer, PacketKind.WandLayout, WandLayout.Of(wand.NetworkId, wand.NetworkRevision, wand.State).Write);

	/// <summary>Client: apply charges only to the matching layout.</summary>
	public static void ReceiveLayout(BinaryReader r)
	{
		WandLayout l = WandLayout.Read(r); Protocol.End(r);
		bool applied = false;
		foreach (Item item in Main.LocalPlayer.inventory.Append(Main.mouseItem))
			if (item?.ModItem is NoitaWand wand && wand.NetworkId == l.Wand && l.Revision > wand.NetworkRevision) {
				if (l.Cards.Length != wand.State.Slots.Length) throw new InvalidDataException("wand slots");
				if (!l.Cards.Select(c => c.Id).SequenceEqual(wand.State.Slots.Select(s => s?.CardId ?? Guid.Empty))) continue;
				for (int i = 0; i < l.Cards.Length; i++)
					if (wand.State.Slots[i] is { } slot) slot.UsesRemaining = l.Cards[i].Uses;
				wand.NetworkRevision = l.Revision;
				wand.State.MarkDirty();
				LayoutsApplied++;
				applied = true;
			}
		if (applied)
			Runtime.OwnerCastRuntime.InvalidateForLayoutChange(l.Wand);
	}

	/// <summary>Server, at dawn: every player's wands refilled (<see cref="SpellRefresh"/>), each client told its wands' slots.</summary>
	public static void RefreshAll()
	{
		foreach (var peer in NetworkSession.Peers.Values) RequestRefresh(peer);
	}

	internal static void RequestRefresh(NetworkPeer peer, bool pickup = false)
	{
		if (peer.SpellMovePrepared.HasValue || peer.PerkUsePrepared != null) {
			peer.SpellRefreshDeferred = true;
			peer.SpellPickupRefreshDeferred |= pickup;
			return;
		}
		Refresh(peer, pickup);
	}

	internal static void ApplyDeferredRefresh(NetworkPeer peer)
	{
		if (!peer.SpellRefreshDeferred) return;
		bool pickup = peer.SpellPickupRefreshDeferred;
		peer.SpellRefreshDeferred = peer.SpellPickupRefreshDeferred = false;
		RequestRefresh(peer, pickup);
	}

	private static void Refresh(NetworkPeer peer, bool pickup)
	{
		Player player = Main.player[peer.Guard.Sender];
		if (!player.active) return;
		Reconcile(player);
		if (SpellRefresh.Refresh(player, announce: false) > 0) {
			foreach (Item item in player.inventory)
				if (item.ModItem is NoitaWand wand) Push(peer, wand);
			// Dawn/pickup charge refills mutate UsesRemaining and mark decks dirty without changing CastLayout.Fingerprint.
			// Push a fresh checkpoint for the held wand (including carried ZETA wands) so owner prediction stays in sync.
			if (player.HeldItem.ModItem is NoitaWand held)
				CastPredictionBridge.Checkpoint(peer, held, required: true);
			else
				CastPredictionBridge.InvalidateAnyHeld(peer);
		}
		if (pickup && peer.Guard.Ready)
			NetworkSession.Send(peer, PacketKind.SpellRefreshPickup, _ => { });
	}

	public static void SendStats(NetworkPeer peer)
	{
		var actions = NoitaRuntime.Catalog.All.ToArray();
		for (int first = 0; first < actions.Length; first += 32) {
			int start = first, count = Math.Min(32, actions.Length - first);
			NetworkSession.Send(peer, PacketKind.CatalogStats, w => {
				w.Write((byte)count);
				for (int i = start; i < start + count; i++) {
					Protocol.Text(w, actions[i].Id, 128);
					foreach (float value in SpellStats.Numeric(actions[i].Id)) w.Write(value);
				}
			});
		}
	}
	public static void Stats(BinaryReader r)
	{
		int count = r.ReadByte(); if (count is < 1 or > 32) throw new InvalidDataException("stats count");
		for (int i = 0; i < count; i++) {
			string id = Protocol.Text(r, 128); if (!NoitaRuntime.Catalog.Contains(id)) throw new InvalidDataException("stats action");
			var values = new float[12]; for (int j = 0; j < values.Length; j++) values[j] = Protocol.Finite(r);
			SpellStats.Receive(id, values);
		}
	}
}
