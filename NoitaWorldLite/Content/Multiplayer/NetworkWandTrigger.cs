using NoitaWorld.Core;
using System;
using System.IO;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Each real held input update uses one stable attempt ID. Release, cooldown and transport delay cannot renumber it.</summary>
internal static class NetworkWandTrigger
{
	private static WandUpdateQueue _receipts = new();
	private static uint _press;
	private static CastIntent _intent;
	private static ulong _layout;
	private static long _sampled, _begun, _pressClock, _lastClockSent=-1;
	private static bool _held, _acknowledged, _blocked;
	internal static CastInputKey? LastLocalAttempt { get; private set; }

	internal static uint LastResolved(NetworkPeer peer) => NetworkOwnerCasts.LastResolved(peer);
	internal static bool TryGetResult(NetworkPeer peer, CastInputKey key, out CastStatus status) =>
		NetworkOwnerCasts.TryGetResult(peer, key, out status);
	internal static bool TryGetLocalResult(CastInputKey key, out CastStatus status) => _receipts.TryResult(key, out status);
	internal static void Receive(NetworkPeer peer, BinaryReader reader) => NetworkOwnerCasts.Receive(peer, reader);
	internal static void UpdateServer(Player player) => NetworkOwnerCasts.UpdateServer(player);

	internal static void Clear()
	{
		NetworkOwnerCasts.Clear();
		_receipts = new();
		_held = _blocked = false;
		_press = 0;
		LastLocalAttempt = null;
		_lastClockSent=-1;
		CastPredictionBridge.Clear();
	}

	internal static void Begin(Player player, NoitaWand wand, Vector2 aim)
	{
		if (_blocked || !NetworkSession.Ready || NetworkSpellMoves.Busy || NetworkPerkActions.Busy) return;
		if (_held && _intent.Wand == wand.NetworkId && _intent.Slot == player.selectedItem) return;
		Release();
		NetworkWands.SyncWandSlots(player);
		NetMessage.SendData(MessageID.PlayerControls, -1, -1, null, player.whoAmI);
		_press = NetworkWands.NextInput();
		_intent = new(NetworkSession.Client.Guard.ActorSession, _press, (byte)player.selectedItem, wand.NetworkId, wand.NetworkRevision, aim.X, aim.Y);
		_layout = CastLayout.Fingerprint(wand.State);
		_held = true;
		_acknowledged = false;
		_begun = Environment.TickCount64;
		SendUpdate(player, wand, aim);
	}

	internal static void Release()
	{
		if (!_held) return;
		if (NetworkSession.Ready) {
			var release = _intent with { Input = NetworkWands.NextInput() };
			NetworkSession.Send(NetworkSession.Client, PacketKind.WandTrigger, new WandUpdate(release, _press, _layout, false).Write);
		}
		_held = false;
	}

	internal static void UpdateClient(Player player)
	{
		if (player.whoAmI != Main.myPlayer) return;
		if (!player.controlUseItem) _blocked = false;
		if (!_held) return;
		if (!player.active || player.dead || player.shimmering || !player.controlUseItem || player.mouseInterface || Main.gameMenu || Main.drawingPlayerChat ||
			player.noItems || player.CCed || player.GetModPlayer<PlayerShape>().Shape != null || !NetworkSession.Ready ||
			NetworkSpellMoves.Busy || NetworkPerkActions.Busy || player.selectedItem != _intent.Slot ||
			player.HeldItem.ModItem is not NoitaWand wand || wand.NetworkId != _intent.Wand) {
			Release();
			return;
		}
		if (_sampled == NoitaWand.Frame) return;
		var aim = PlayerAim.Of(player);
		_intent = _intent with { Input = NetworkWands.NextInput(), Revision = wand.NetworkRevision, AimX = aim.X, AimY = aim.Y };
		SendUpdate(player, wand, aim);
	}

	private static void SendUpdate(Player player, NoitaWand wand, Vector2 aim)
	{
		var peer = NetworkSession.Client;
		_sampled = NoitaWand.Frame;
		var key = _intent.Key(peer.Guard);
		LastLocalAttempt = key;
		CastTimeClaim claim = default;
		long inputFrame = -1, gridFrame = -1;
		lock(peer.CastArrival) {
			long index=_intent.Input-_press;
			if (index==0) _pressClock=-1;
			if (_pressClock<0) {
				long arrival=peer.CastArrival.Estimate(Environment.TickCount64);
				if (arrival>=0) _pressClock=Math.Max(_lastClockSent+1,arrival)-index;
			}
			long elapsed=_pressClock+index-peer.CastArrival.Frame;
			if (_pressClock>=0 && peer.CastArrival.Ticket!=0 && elapsed is >= -CastTimeClaim.MaxLag and <= CastTimeClaim.MaxAge) {
				claim = new(peer.CastArrival.Ticket, (short)elapsed);
				inputFrame = _lastClockSent = peer.CastArrival.Frame + elapsed;
				gridFrame = peer.CastArrival.BeforeCastGrid(inputFrame);
			}
		}

		var backupSample = OwnerCastRuntime.TryCast(player, wand, aim, key, inputFrame, gridFrame);
		bool ownsTerrain = OwnerCastRuntime.DrewLocally(key);
		if (ownsTerrain) CastOwnerGround.LocalGrant(key);
		NetworkSession.Send(peer, PacketKind.WandTrigger, new WandUpdate(_intent, _press, _layout, true) {
			Clock = claim,
			SenderTerrain = ownsTerrain,
			BackupMana = backupSample.BackupMana,
			ManaAckedThrough = backupSample.ManaAckedThrough,
			UnackedBackupSpent = backupSample.UnackedBackupSpent,
		}.Write);
		CastRecoil.RequestBaseline(key);
	}

	internal static void ReceiveReceipt(BinaryReader reader, OwnerSpellWorld world)
	{
		var peer = NetworkSession.Client;
		var key = new CastInputKey(peer.Guard.World.Session, peer.Guard.ActorSession, Protocol.Guid(reader), reader.ReadUInt32());
		var status = (CastStatus)reader.ReadByte();
		long clock=status==CastStatus.Accepted ? reader.ReadInt64() : -1;
		if (clock < -1) throw new InvalidDataException("cast script clock receipt");
		byte receiptFlags = status == CastStatus.Accepted ? reader.ReadByte() : (byte)0;
		if ((receiptFlags & ~3) != 0 || (receiptFlags & 2) != 0 && (receiptFlags & 1) == 0)
			throw new InvalidDataException("wand attempt receipt");
		bool admitted = (receiptFlags & 2) != 0;
		WandDrawReceipt? draw = (receiptFlags & 1) != 0 ? WandDrawReceipt.Read(reader) : null;
		Protocol.End(reader);
		if (!key.IsValid || status > CastStatus.Invalid || key.Input > NetworkWands.LastInput) throw new InvalidDataException("wand attempt receipt");
		// A retry of an already answered update cannot replay a one-shot result or undo a later correction.
		if (!_receipts.Finish(key, status)) return;
		if (status != CastStatus.Accepted) CastPredictionBridge.RejectFeedback(key);
		OwnerCastRuntime.ReceiveDraw(key, status, draw, clock, admitted);
		if (status==CastStatus.Accepted) world?.ConfirmScriptTime(key,clock);
		CastPredictionBridge.Resolved?.Invoke(key, status);
		if (!_held || key.Input < _press || key.Wand != _intent.Wand) return;
		if (status == CastStatus.Accepted && !_acknowledged) {
			_acknowledged = true;
			RuntimeDiagnostics.Observer?.Event("cast_latency", new { input = key.Input, milliseconds = Environment.TickCount64 - _begun, status = status.ToString(), scene = RuntimeTestHooks.ClientScene });
		}
		if (status is CastStatus.Actor or CastStatus.Empty or CastStatus.Wand or CastStatus.Invalid or CastStatus.Revision or CastStatus.NotReady) {
			Release();
			_blocked = status is CastStatus.Actor or CastStatus.Empty or CastStatus.Invalid;
		}
	}
}
