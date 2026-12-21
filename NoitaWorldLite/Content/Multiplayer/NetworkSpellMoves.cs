using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.Audio;
using Terraria.ID;
using Terraria.IO;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.UI;

namespace NoitaWorld.Content.Multiplayer;

internal static class NetworkSpellMoves
{
	private static SpellMove? _pending;
	private static bool? _outcome;
	private static long _issued, _sentAt;
	private static bool _saving;
	private static bool _saveStarted;
	private static long _saveToken;
	private static long _sessionGeneration = 1;
	private static readonly SpellSlotSyncTracker SyncTracker = new();
	private static readonly SpellMoveClickQueue ClickQueue = new();
	private static readonly SpellSlotFingerprint[] SlotScratch = new SpellSlotFingerprint[SpellSlotSyncTracker.SlotCount];
	private static readonly List<int> DirtySlotScratch = new(SpellSlotSyncTracker.SlotCount);

	internal static bool Busy => _pending.HasValue || Volatile.Read(ref _saving);
	internal static bool Saving => Volatile.Read(ref _saving);
	internal static Func<PacketKind, bool> HoldForTest { get; set; }

	internal static void Clear()
	{
		Interlocked.Increment(ref _sessionGeneration);
		Interlocked.Increment(ref _saveToken);
		Volatile.Write(ref _saving, false);
		_saveStarted = false;
		_pending = null;
		_outcome = null;
		_issued = 0;
		SyncTracker.Reset();
		ClickQueue.Clear();
	}

	internal static void ClearQueuedClicks() => ClickQueue.Clear();

	internal static void AbortInFlightSaveForHostSave(Player player)
	{
		if (Main.dedServ || !ReferenceEquals(Main.LocalPlayer, player) || !Volatile.Read(ref _saving))
			return;
		Interlocked.Increment(ref _saveToken);
		Volatile.Write(ref _saving, false);
	}

	private static SpellSlotFingerprint FingerprintOf(Item item)
	{
		if (item == null || item.IsAir)
			return SpellSlotFingerprint.Empty;
		if (item.ModItem is SpellItem spell)
			return SpellSlotFingerprint.ForSpell(item.type, item.stack, spell.CardId, spell.UsesRemaining);
		if (item.ModItem is NoitaWand wand)
			return SpellSlotFingerprint.ForWand(item.type, item.stack, wand.NetworkId, SpellSlotFingerprint.HashWandSlots(wand.State.Slots));
		return SpellSlotFingerprint.Empty;
	}

	private static void CaptureSlotFingerprints(Player player, SpellSlotFingerprint[] target)
	{
		for (int i = 0; i < SpellMove.Mouse; i++)
			target[i] = FingerprintOf(player.inventory[i]);
		target[SpellMove.Mouse] = FingerprintOf(Main.netMode == NetmodeID.Server ? player.inventory[SpellMove.Mouse] : Main.mouseItem);
	}

	internal static void SeedSyncBaseline(Player player, bool includeCursor = false)
	{
		if (Main.dedServ || player == null || !ReferenceEquals(player, Main.LocalPlayer))
			return;
		CaptureSlotFingerprints(player, SlotScratch);
		SyncTracker.Seed(SlotScratch, includeCursor);
	}

	private static CardStack Card(WandSlot slot) => slot == null ? default : new(slot.CardId, slot.ActionId, slot.UsesRemaining, slot.Count);

	private static Item At(Player p, byte index) =>
		index == SpellMove.Mouse && Main.netMode != NetmodeID.Server ? Main.mouseItem : p.inventory[index];

	private static bool ReadLoose(Player p, byte index, out CardStack card)
	{
		card = default;
		Item item = At(p, index);
		if (item.IsAir) return true;
		if (item.ModItem is not SpellItem spell || spell.CardId == Guid.Empty || item.stack is < 1 or > CardStack.MaxStack) return false;
		card = new(spell.CardId, spell.Action.Id, spell.UsesRemaining, item.stack);
		return true;
	}

	private static byte Space(Player p, CardStack card)
	{
		// Prefer merging over using an empty slot, as the vanilla inventory does.
		byte empty = SpellMove.NoSpace;
		for (byte i = 0; i < 50; i++) {
			if (!ReadLoose(p, i, out var loose)) continue;
			if (loose.Empty) {
				if (empty == SpellMove.NoSpace) empty = i;
			}
			else if (SpellMoveRules.CanStore(loose, card)) return i;
		}
		return empty;
	}

	private static bool ReadPositions(Player player, NoitaWand wand, int slot, SpellMoveKind kind, out byte loose, out SpellPositions before)
	{
		CardStack mounted = Card(wand.State.Slots[slot]);
		loose = kind == SpellMoveKind.ToInventory ? Space(player, mounted) : SpellMove.Mouse;
		before = default;
		if (loose == SpellMove.NoSpace || !ReadLoose(player, loose, out var carried))
			return false;
		before = new(mounted, carried);
		return true;
	}

	private static int? MaxUses(string id) => NoitaRuntime.Catalog[id]?.MaxUses;

	internal static void MoveLocal(Player player, NoitaWand wand, int slot, SpellMoveKind kind)
	{
		if (LitePerkOath.EditingBlocked(player) || !ReadPositions(player, wand, slot, kind, out byte loose, out var before) ||
			!SpellMoveRules.TryPlan(before, kind, MaxUses, out var after))
			return;
		int consumedType = before.Loose.Empty ? 0 : At(player, loose).type;
		Apply(player, wand, slot, loose, Protocol.Next(wand.NetworkRevision), after);
		Account(player, loose, before, after, consumedType);
		wand.State.MarkDirty();
		Recipe.FindRecipes(canDelayCheck: true);
		PlayMove(player, loose, before, after);
	}

	private static void PlayMove(Player player, byte loose, SpellPositions before, SpellPositions after)
	{
		if (Main.dedServ || Main.gameMenu || player.whoAmI != Main.myPlayer)
			return;

		string cue = null;
		bool returnedToEmptyStorage = loose != SpellMove.Mouse && before.Loose.Empty && !after.Loose.Empty;
		if (before.Wand.Empty && !after.Wand.Empty || returnedToEmptyStorage)
			cue = "item_move_success";
		else if (!before.Wand.Empty && !before.Loose.Empty &&
			before.Wand.Id == after.Loose.Id && before.Loose.Id == after.Wand.Id)
			cue = "item_switch_places";

		if (cue == null || !NativeAudioSystem.TryPlayUi(cue, SoundID.Grab))
			SoundEngine.PlaySound(SoundID.Grab);
	}

	private static bool PotionRoleWaiting(Player player) =>
		player.TryGetModPlayer<PotionStorageRole>(out var role) && role.Waiting;

	internal static void Request(Player player, NoitaWand wand, int slot, SpellMoveKind kind)
	{
		if (!NetworkSession.Ready || Main.gameMenu || player.dead ||
			LitePerkOath.EditingBlocked(player) || !SpellMoveCheckpoint.Available(player)) return;
		if (NetworkPerkActions.Busy || PotionRoleWaiting(player)) return;
		if (Busy) {
			if (slot is >= 0 and <= byte.MaxValue && slot < wand.State.Slots.Length)
				ClickQueue.TryEnqueue(new SpellMoveClick(wand.NetworkId, slot, kind), _pending?.Wand, _pending?.Slot ?? -1);
			return;
		}
		int index = Array.FindIndex(player.inventory, item => item.ModItem == wand);
		if (index is < 0 or >= SpellMove.Mouse || slot is < 0 or > byte.MaxValue || slot >= wand.State.Slots.Length ||
			!ReadPositions(player, wand, slot, kind, out byte loose, out var before) ||
			!SpellMoveRules.TryPlan(before, kind, MaxUses, out _))
			return;
		_issued = checked(Math.Max(_issued, player.GetModPlayer<CharacterFormat>().SpellMoveNumber) + 1);
		var move = new SpellMove(_issued, wand.NetworkId, wand.NetworkRevision, (byte)index, (byte)slot, loose, kind, before);
		_pending = move;
		_outcome = null;
		_saveStarted = false;
		// Sync only the move's endpoints plus any Noita-relevant slots that changed since last sync.
		SyncForSpellMove(player, move);
		RuntimeDiagnostics.Observer?.Event("spell_move_requested", new { number = move.Number, revision = move.Revision, loose = move.Loose });
		Send(move);
	}

	private static void SyncForSpellMove(Player player, SpellMove move)
	{
		player.inventory[SpellMove.Mouse] = Main.mouseItem.Clone();
		CaptureSlotFingerprints(player, SlotScratch);
		if (!SyncTracker.CollectDirtySlots(SlotScratch, move.WandIndex, move.Loose, DirtySlotScratch)) {
			SyncBackpack(player);
			return;
		}
		for (int i = 0; i < DirtySlotScratch.Count; i++) {
			int slot = DirtySlotScratch[i];
			NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, player.whoAmI, slot);
			SyncTracker.RecordSlot(slot, SlotScratch[slot]);
		}
	}

	internal static void SyncBackpack(Player player)
	{
		player.inventory[SpellMove.Mouse] = Main.mouseItem.Clone();
		for (int i = 0; i <= SpellMove.Mouse; i++)
			NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, player.whoAmI, i);
		if (!Main.dedServ && ReferenceEquals(player, Main.LocalPlayer)) {
			CaptureSlotFingerprints(player, SlotScratch);
			SyncTracker.RecordAll(SlotScratch);
		}
	}

	private static void Sync(Player p, SpellMove move)
	{
		if (move.Loose == SpellMove.Mouse)
			p.inventory[SpellMove.Mouse] = Main.mouseItem.Clone();
		NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, p.whoAmI, move.WandIndex);
		NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, p.whoAmI, move.Loose);
		if (!Main.dedServ && ReferenceEquals(p, Main.LocalPlayer)) {
			SyncTracker.RecordSlot(move.WandIndex, FingerprintOf(p.inventory[move.WandIndex]));
			SyncTracker.RecordSlot(move.Loose, FingerprintOf(At(p, move.Loose)));
		}
	}

	private static void Send(SpellMove move)
	{
		_sentAt = Environment.TickCount64;
		PacketKind kind = _outcome.HasValue ? PacketKind.SpellMoveFinish : PacketKind.WandEdit;
		if (HoldForTest?.Invoke(kind) == true) return;
		if (_outcome is bool saved)
			NetworkSession.Send(NetworkSession.Client, PacketKind.SpellMoveFinish, writer => { writer.Write(move.Number); writer.Write(saved); });
		else
			NetworkSession.Send(NetworkSession.Client, PacketKind.WandEdit, move.Write);
	}

	internal static void Retry()
	{
		if (_pending is { } move && !(_saveStarted && !_outcome.HasValue))
			Send(move);
	}

	internal static void Update()
	{
		if (!Main.playerInventory || Main.gameMenu || Main.LocalPlayer?.dead == true)
			ClickQueue.Clear();
		if (_pending is { } move && !(_saveStarted && !_outcome.HasValue) && NetworkSession.Ready && !Main.gameMenu && Environment.TickCount64 - _sentAt >= 1500)
			Send(move);
	}

	private static bool Matches(Player player, SpellMove move, out NoitaWand wand)
	{
		wand = player.inventory[move.WandIndex].ModItem as NoitaWand;
		return wand != null && wand.NetworkId == move.Wand && wand.NetworkRevision == move.Revision &&
			move.Slot < wand.State.Slots.Length && Card(wand.State.Slots[move.Slot]) == move.Before.Wand &&
			ReadLoose(player, move.Loose, out var loose) && loose == move.Before.Loose;
	}

	private static bool Unique(Player player, SpellMove move)
	{
		var ids = new[] { move.Before.Wand.Id, move.Before.Loose.Id }.Where(id => id != Guid.Empty).ToArray();
		var cards = player.inventory.SelectMany(item => item.ModItem switch {
			SpellItem spell => [spell.CardId],
			NoitaWand wand => wand.State.Slots.Where(s => s != null).Select(s => s.CardId),
			_ => Enumerable.Empty<Guid>(),
		}).ToArray();
		return ids.All(id => cards.Count(card => card == id) == 1) &&
			NetworkSession.Peers.Keys.SelectMany(i => Main.player[i].inventory).Count(i => i.ModItem is NoitaWand w && w.NetworkId == move.Wand) == 1;
	}

	internal static void Prepare(NetworkPeer peer, BinaryReader reader)
	{
		var move = SpellMove.Read(reader); Protocol.End(reader);
		if (peer.SpellMovePrepared is { } prepared && prepared.Move == move) {
			RuntimeDiagnostics.Observer?.Event("spell_move_replayed", new { number = move.Number });
			Reply(peer, move.Number, prepared.After);
			return;
		}
		if (move.Number <= peer.SpellMoveSeen || peer.SpellMovePrepared.HasValue || peer.PerkUsePrepared != null) {
			Reply(peer, move.Number, null);
			return;
		}
		peer.SpellMoveSeen = move.Number;
		Player player = Main.player[peer.Guard.Sender];
		NetworkWands.Reconcile(player);
		SpellPositions after = default;
		string refusal = !player.active || player.dead || !WorldReplication.InteractionReady(peer) || LitePerkOath.EditingBlocked(player) ? "player" :
			!Matches(player, move, out _) ? "positions_or_revision" : !Unique(player, move) ? "identity" :
			!SpellMoveRules.TryPlan(move.Before, move.Kind, MaxUses, out after) ? "rules" : null;
		if (refusal != null) {
			NetworkWands.EditsRefused++;
			RuntimeDiagnostics.Observer?.Event("spell_move_refused", new { number = move.Number, reason = refusal, revision = move.Revision });
			Reply(peer, move.Number, null);
			return;
		}
		peer.SpellMovePrepared = (move, after);
		RuntimeDiagnostics.Observer?.Event("spell_move_prepared", new { number = move.Number, player = player.whoAmI, revision = move.Revision });
		Reply(peer, move.Number, after);
	}

	private static void Reply(NetworkPeer peer, long number, SpellPositions? after)
	{
		if (HoldForTest?.Invoke(PacketKind.SpellMoveResult) == true) return;
		NetworkSession.Send(peer, PacketKind.SpellMoveResult, writer => {
			writer.Write(number);
			writer.Write(after.HasValue);
			if (after is { } positions) positions.Write(writer);
		});
	}

	internal static void SyncCursor(Player player)
	{
		if (Main.mouseItem.ModItem is SpellItem or NoitaWand) {
			player.inventory[SpellMove.Mouse] = Main.mouseItem.Clone();
			NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, player.whoAmI, SpellMove.Mouse);
			if (Program.IsMainThread && !Main.dedServ && ReferenceEquals(player, Main.LocalPlayer) && SyncTracker.Initialized)
				SyncTracker.RecordSlot(SpellMove.Mouse, FingerprintOf(Main.mouseItem));
		}
	}

	internal static bool Locked(int sender, int slot) =>
		NetworkSession.Peers.TryGetValue(sender, out var peer) && peer.SpellMovePrepared is { } pending && pending.Move.Touches(slot);

	internal static void Result(NetworkPeer peer, BinaryReader reader)
	{
		long number = reader.ReadInt64();
		bool prepared = reader.ReadBoolean();
		SpellPositions after = prepared ? SpellPositions.Read(reader) : default;
		Protocol.End(reader);
		if (_pending is not { } move || move.Number != number || _saveStarted || Volatile.Read(ref _saving) || _outcome.HasValue) return;
		if (!prepared) {
			_pending = null;
			_outcome = null;
			_saveStarted = false;
			SyncTracker.Reset();
			ClickQueue.Clear();
			return;
		}

		Player player = Main.LocalPlayer;
		PlayerFileData file = Main.ActivePlayerFileData;
		if (file is { IsCloudSave: false, ServerSideCharacter: false }) {
			SpellMoveCheckpoint.CapturedRoleSave captured = null;
			string failure = null;
			long session = Volatile.Read(ref _sessionGeneration);
			lock (player) {
				if (Main.gameMenu || player.dead || !SpellMoveCheckpoint.Available(player) || !ReferenceEquals(Main.ActivePlayerFileData, file))
					failure = "player";
				else if (!Matches(player, move, out var wand))
					failure = "positions_or_revision";
				else if (!TryCaptureProjectedSave(player, file, wand, move, after, out captured))
					failure = "save";
				else {
					_saveStarted = true;
					long token = Interlocked.Increment(ref _saveToken);
					Volatile.Write(ref _saving, true);
					SpellMoveCheckpoint.CapturedRoleSave capturedCopy = captured;
					SpellMoveCheckpoint.RunRoleIoLeaf(() => {
						try {
							SpellMoveCheckpoint.WriteCapturedRole(capturedCopy);
							return true;
						}
						catch (Exception ex) when (ex is not OutOfMemoryException) {
							NoitaWorldMod.Instance.Logger.Warn("Could not save the spell move.", ex);
							return false;
						}
					}).ContinueWith(task => Main.QueueMainThreadAction(() =>
						CompleteAsyncSave(peer, move, after, session, token, task.IsCompletedSuccessfully && task.Result)),
						TaskScheduler.Default);
				}
			}
			if (failure == null)
				return;
			if (failure == "save")
				Main.NewText(Language.GetTextValue(ModIdentity.LocalizationPrefix + "Multiplayer.SpellMoveSaveFailed"), Color.Orange);
			if (failure == "positions_or_revision")
				SyncTracker.Reset();
			ClickQueue.Clear();
			FinishClientResult(peer, player, move, after, saved: false, failure);
			return;
		}

		// Cloud-save fallback: drain any in-flight role I/O strictly outside lock (player) before synchronous checkpointing.
		SpellMoveCheckpoint.DrainRoleWrites();
		bool saved;
		string cloudFailure;
		lock (player) {
			cloudFailure = Main.gameMenu || player.dead || !SpellMoveCheckpoint.Available(player) ? "player" :
				!Matches(player, move, out var wand) ? "positions_or_revision" :
				!Save(player, wand, move, after) ? "save" : null;
			saved = cloudFailure == null;
		}
		if (!saved) {
			ClickQueue.Clear();
			if (cloudFailure == "positions_or_revision")
				SyncTracker.Reset();
		}
		FinishClientResult(peer, player, move, after, saved, cloudFailure);
	}

	private static bool TryCaptureProjectedSave(Player player, PlayerFileData file, NoitaWand wand, SpellMove move, SpellPositions after,
		out SpellMoveCheckpoint.CapturedRoleSave captured)
	{
		captured = null;
		var character = player.GetModPlayer<CharacterFormat>();
		long previous = character.SpellMoveNumber;
		WandSlot oldSlot = wand.State.Slots[move.Slot];
		uint oldRevision = wand.NetworkRevision;
		bool wasEdited = wand.Edited;
		Item oldLoose = At(player, move.Loose);
		Item oldSlot58 = player.inventory[SpellMove.Mouse];
		try {
			Apply(player, wand, move.Slot, move.Loose, Protocol.Next(move.Revision), after);
			character.SpellMoveNumber = move.Number;
			return SpellMoveCheckpoint.CaptureSpellMoveRole(file, out captured);
		}
		catch (Exception ex) when (ex is not OutOfMemoryException) {
			NoitaWorldMod.Instance.Logger.Warn("Could not capture the spell move.", ex);
			return false;
		}
		finally {
			wand.State.Slots[move.Slot] = oldSlot;
			wand.NetworkRevision = oldRevision;
			wand.Edited = wasEdited;
			Set(player, move.Loose, oldLoose);
			if (move.Loose == SpellMove.Mouse)
				player.inventory[SpellMove.Mouse] = oldSlot58;
			character.SpellMoveNumber = previous;
		}
	}

	private static void CompleteAsyncSave(NetworkPeer peer, SpellMove move, SpellPositions after, long session, long token, bool writeOk)
	{
		if (Volatile.Read(ref _sessionGeneration) != session || peer == null || peer != NetworkSession.Client || Main.gameMenu)
			return;
		if (_pending is not { } current || current.Number != move.Number || _outcome.HasValue)
			return;
		Player player = Main.LocalPlayer;
		string failure;
		bool saved;
		bool showSaveFailed = false;
		lock (player) {
			bool tokenCurrent = Volatile.Read(ref _saveToken) == token;
			if (tokenCurrent)
				Volatile.Write(ref _saving, false);
			if (!tokenCurrent) {
				failure = "host_save";
			}
			else if (!writeOk) {
				failure = "save";
				showSaveFailed = true;
			}
			else if (Main.gameMenu || player.dead || !SpellMoveCheckpoint.Available(player)) {
				failure = "player";
			}
			else if (!Matches(player, move, out var wand)) {
				failure = "positions_or_revision";
			}
			else {
				var character = player.GetModPlayer<CharacterFormat>();
				Apply(player, wand, move.Slot, move.Loose, Protocol.Next(move.Revision), after);
				character.SpellMoveNumber = move.Number;
				wand.State.MarkDirty();
				failure = null;
			}
			saved = failure == null;
		}
		if (showSaveFailed)
			Main.NewText(Language.GetTextValue(ModIdentity.LocalizationPrefix + "Multiplayer.SpellMoveSaveFailed"), Color.Orange);
		if (!saved) {
			ClickQueue.Clear();
			if (failure == "positions_or_revision")
				SyncTracker.Reset();
		}
		FinishClientResult(peer, player, move, after, saved, failure);
	}

	private static void FinishClientResult(NetworkPeer peer, Player player, SpellMove move, SpellPositions after, bool saved, string failure)
	{
		if (peer == null || peer != NetworkSession.Client || Main.gameMenu) return;
		RuntimeDiagnostics.Observer?.Event("spell_move_result", new { number = move.Number, saved, failure, revision = move.Revision });
		_outcome = saved;
		Send(move);
		if (saved) {
			Recipe.FindRecipes(canDelayCheck: true);
			NetworkSession.QueueClientAction(peer, () => PlayMove(player, move.Loose, move.Before, after));
		}
	}

	internal static void Finished(BinaryReader reader)
	{
		long number = reader.ReadInt64(); Protocol.End(reader);
		if (_pending is not { } move || move.Number != number || !_outcome.HasValue) return;
		bool committed = _outcome == true;
		_pending = null;
		_outcome = null;
		_saveStarted = false;
		if (!Main.gameMenu) {
			Sync(Main.LocalPlayer, move);
			if (committed)
				DrainQueuedClick(Main.LocalPlayer);
			else
				ClickQueue.Clear();
		}
	}

	private static void DrainQueuedClick(Player player)
	{
		if (!Main.playerInventory || !NetworkSession.Ready || Main.gameMenu || player.dead ||
			LitePerkOath.EditingBlocked(player) || !SpellMoveCheckpoint.Available(player) ||
			NetworkPerkActions.Busy || PotionRoleWaiting(player)) {
			ClickQueue.Clear();
			return;
		}
		while (ClickQueue.TryDequeue(out var next)) {
			NoitaWand wand = null;
			for (int i = 0; i < SpellMove.Mouse; i++) {
				if (player.inventory[i].ModItem is NoitaWand candidate && candidate.NetworkId == next.WandId) {
					wand = candidate;
					break;
				}
			}
			if (wand == null || next.Slot < 0 || next.Slot >= wand.State.Slots.Length)
				continue;
			if (!ReadPositions(player, wand, next.Slot, next.Kind, out _, out var before) ||
				!SpellMoveRules.TryPlan(before, next.Kind, MaxUses, out _))
				continue;
			Request(player, wand, next.Slot, next.Kind);
			if (Busy)
				break;
		}
	}

	private static bool Save(Player player, NoitaWand wand, SpellMove move, SpellPositions after)
	{
		var character = player.GetModPlayer<CharacterFormat>();
		long previous = character.SpellMoveNumber;
		WandSlot slot = wand.State.Slots[move.Slot];
		bool wasEdited = wand.Edited;
		Item loose = At(player, move.Loose);
		Apply(player, wand, move.Slot, move.Loose, Protocol.Next(move.Revision), after);
		character.SpellMoveNumber = move.Number;
		if (SpellMoveCheckpoint.Save()) {
			wand.State.MarkDirty();
			return true;
		}

		wand.State.Slots[move.Slot] = slot;
		wand.NetworkRevision = move.Revision;
		wand.Edited = wasEdited;
		Set(player, move.Loose, loose);
		character.SpellMoveNumber = previous;
		Main.NewText(Language.GetTextValue(ModIdentity.LocalizationPrefix + "Multiplayer.SpellMoveSaveFailed"), Color.Orange);
		return false;
	}

	internal static void Finish(NetworkPeer peer, BinaryReader reader)
	{
		long number = reader.ReadInt64(); bool saved = reader.ReadBoolean(); Protocol.End(reader);
		if (peer.SpellMovePrepared is not { } pending || pending.Move.Number != number) {
			if (peer.SpellMoveFinished == number && number > 0)
				NetworkSession.Send(peer, PacketKind.SpellMoveFinished, writer => writer.Write(number));
			return;
		}
		peer.SpellMovePrepared = null;
		Player player = Main.player[peer.Guard.Sender];
		if (saved) {
			if (!Matches(player, pending.Move, out var wand))
				throw new InvalidDataException("spell move changed while reserved");
			var before = pending.Move.Before;
			int consumedType = before.Loose.Empty ? 0 : At(player, pending.Move.Loose).type;
			Apply(player, wand, pending.Move.Slot, pending.Move.Loose, Protocol.Next(pending.Move.Revision), pending.After);
			wand.State.MarkDirty();
			Account(player, pending.Move.Loose, before, pending.After, consumedType);
			NetworkWands.UpdateRevision(wand);
			NetworkWands.EditsAccepted++;
			RuntimeDiagnostics.Observer?.Event("spell_move_committed", new { number, player = player.whoAmI, revision = wand.NetworkRevision });
		}
		peer.SpellMoveFinished = number;
		NetworkSession.Send(peer, PacketKind.SpellMoveFinished, writer => writer.Write(number));
		NetworkWands.ApplyDeferredRefresh(peer);
	}

	private static void Account(Player player, byte loose, SpellPositions before, SpellPositions after, int consumedType)
	{
		bool sameStack = before.Wand.Id == after.Wand.Id;
		int added = after.Wand.Count - (sameStack ? before.Wand.Count : 0);
		int removed = before.Wand.Count - (sameStack ? after.Wand.Count : 0);
		if (added > 0)
			Ledger.Retire("spell into a wand", consumedType, added);
		if (removed > 0)
			Ledger.Note("spell out of a wand", At(player, loose), units: removed);
	}

	private static void Apply(Player player, NoitaWand wand, int slot, byte looseIndex, uint revision, SpellPositions after)
	{
		CardStack mounted = after.Wand;
		var next = mounted.Empty ? null : new WandSlot(mounted.Action, mounted.Uses, mounted.Id, mounted.Count);
		Item loose = Create(At(player, looseIndex), after.Loose);
		wand.State.Slots[slot] = next;
		wand.NetworkRevision = revision;
		wand.Edited = true;
		Set(player, looseIndex, loose);
	}

	private static void Set(Player player, byte index, Item item)
	{
		if (index == SpellMove.Mouse && Main.netMode != NetmodeID.Server) {
			Ledger.SetCursor(item);
			if (Main.netMode == NetmodeID.SinglePlayer)
				return;
		}
		player.inventory[index] = item;
	}

	private static Item Create(Item previous, CardStack card)
	{
		if (card.Empty) return new Item();
		Item item = previous.ModItem is SpellItem old && old.CardId == card.Id
			? previous.Clone() : Progression.SpellItemFor(card.Action, card.Uses);
		if (item?.ModItem is not SpellItem spell) throw new InvalidDataException("spell move item");
		item.stack = card.Count;
		spell.CardId = card.Id;
		item.NetStateChanged();
		return item;
	}
}

/// <summary>Briefly blocks conflicting vanilla slot/drop/inventory edits during the ~10-25ms off-thread spell-move checkpoint write, and clears queued wand clicks on external slot clicks.</summary>
public sealed class SpellMoveSaveInputGuard : ModSystem
{
	public override void Load()
	{
		if (Main.dedServ) return;
		On_ItemSlot.LeftClick_ItemArray_int_int += GuardLeftClick;
		On_ItemSlot.RightClick_ItemArray_int_int += GuardRightClick;
		On_Player.DropSelectedItem += GuardDropSelected;
		On_Player.ToggleInv += GuardToggleInv;
	}

	public override void Unload()
	{
		if (Main.dedServ) return;
		On_ItemSlot.LeftClick_ItemArray_int_int -= GuardLeftClick;
		On_ItemSlot.RightClick_ItemArray_int_int -= GuardRightClick;
		On_Player.DropSelectedItem -= GuardDropSelected;
		On_Player.ToggleInv -= GuardToggleInv;
	}

	private static void GuardLeftClick(On_ItemSlot.orig_LeftClick_ItemArray_int_int orig, Item[] inv, int context, int slot)
	{
		if (NetworkSpellMoves.Saving) return;
		if (Main.mouseLeft && Main.mouseLeftRelease)
			NetworkSpellMoves.ClearQueuedClicks();
		orig(inv, context, slot);
	}

	private static void GuardRightClick(On_ItemSlot.orig_RightClick_ItemArray_int_int orig, Item[] inv, int context, int slot)
	{
		if (NetworkSpellMoves.Saving) return;
		if (Main.mouseRight && (Main.mouseRightRelease || Main.stackSplit <= 1))
			NetworkSpellMoves.ClearQueuedClicks();
		orig(inv, context, slot);
	}

	private static void GuardDropSelected(On_Player.orig_DropSelectedItem orig, Player self)
	{
		if (ReferenceEquals(self, Main.LocalPlayer) && NetworkSpellMoves.Saving) return;
		orig(self);
	}

	private static void GuardToggleInv(On_Player.orig_ToggleInv orig, Player self)
	{
		if (ReferenceEquals(self, Main.LocalPlayer) && NetworkSpellMoves.Saving) return;
		orig(self);
	}
}

public sealed class SpellMoveSaveInputPlayer : ModPlayer
{
	public override bool ShiftClickSlot(Item[] inventory, int context, int slot) =>
		ReferenceEquals(Player, Main.LocalPlayer) && NetworkSpellMoves.Saving;
}
