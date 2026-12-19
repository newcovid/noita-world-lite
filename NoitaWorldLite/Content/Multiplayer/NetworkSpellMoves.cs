using System;
using System.IO;
using System.Linq;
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
using Terraria.Localization;

namespace NoitaWorld.Content.Multiplayer;

internal static class NetworkSpellMoves
{
	private static SpellMove? _pending;
	private static bool? _outcome;
	private static long _issued, _sentAt;
	internal static bool Busy => _pending.HasValue;
	internal static Func<PacketKind, bool> HoldForTest { get; set; }

	internal static void Clear()
	{
		_pending = null;
		_outcome = null;
		_issued = 0;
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

	internal static void Request(Player player, NoitaWand wand, int slot, SpellMoveKind kind)
	{
		if (!NetworkSession.Ready || Busy || NetworkPerkActions.Busy || Main.gameMenu || player.dead ||
			LitePerkOath.EditingBlocked(player) || !SpellMoveCheckpoint.Available(player)) return;
		int index = Array.FindIndex(player.inventory, item => item.ModItem == wand);
		if (index is < 0 or >= SpellMove.Mouse || slot is < 0 or > byte.MaxValue || slot >= wand.State.Slots.Length ||
			!ReadPositions(player, wand, slot, kind, out byte loose, out var before) ||
			!SpellMoveRules.TryPlan(before, kind, MaxUses, out _))
			return;
		_issued = checked(Math.Max(_issued, player.GetModPlayer<CharacterFormat>().SpellMoveNumber) + 1);
		var move = new SpellMove(_issued, wand.NetworkId, wand.NetworkRevision, (byte)index, (byte)slot, loose, kind, before);
		_pending = move;
		// The cursor may have changed this same frame. Include emptied slots and same-type swaps before asking for a move.
		SyncBackpack(player);
		RuntimeDiagnostics.Observer?.Event("spell_move_requested", new { number = move.Number, revision = move.Revision, loose = move.Loose });
		Send(move);
	}

	internal static void SyncBackpack(Player player)
	{
		player.inventory[SpellMove.Mouse] = Main.mouseItem.Clone();
		for (int i = 0; i <= SpellMove.Mouse; i++)
			NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, player.whoAmI, i);
	}

	private static void Sync(Player p, SpellMove move)
	{
		if (move.Loose == SpellMove.Mouse)
			p.inventory[SpellMove.Mouse] = Main.mouseItem.Clone();
		NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, p.whoAmI, move.WandIndex);
		NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, p.whoAmI, move.Loose);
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
		if (_pending is { } move) Send(move);
	}

	internal static void Update()
	{
		if (_pending is { } move && NetworkSession.Ready && !Main.gameMenu && Environment.TickCount64 - _sentAt >= 1500)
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
		}
	}

	internal static bool Locked(int sender, int slot) =>
		NetworkSession.Peers.TryGetValue(sender, out var peer) && peer.SpellMovePrepared is { } pending && pending.Move.Touches(slot);

	internal static void Result(BinaryReader reader)
	{
		long number = reader.ReadInt64();
		bool prepared = reader.ReadBoolean();
		SpellPositions after = prepared ? SpellPositions.Read(reader) : default;
		Protocol.End(reader);
		if (_pending is not { } move || move.Number != number || _outcome.HasValue) return;
		if (!prepared) { _pending = null; return; }

		var peer = NetworkSession.Client;
		Player player = Main.LocalPlayer;
		bool saved;
		string failure;
		lock (player) {
			failure = Main.gameMenu || player.dead || !SpellMoveCheckpoint.Available(player) ? "player" :
				!Matches(player, move, out var wand) ? "positions_or_revision" :
				!Save(player, wand, move, after) ? "save" : null;
			saved = failure == null;
		}
		if (peer == null || peer != NetworkSession.Client || Main.gameMenu) return;
		RuntimeDiagnostics.Observer?.Event("spell_move_result", new { number, saved, failure, revision = move.Revision });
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
		_pending = null;
		_outcome = null;
		if (!Main.gameMenu) Sync(Main.LocalPlayer, move);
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
		Main.NewText(Language.GetTextValue("Mods.NoitaWorldLite.Multiplayer.SpellMoveSaveFailed"), Color.Orange);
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
