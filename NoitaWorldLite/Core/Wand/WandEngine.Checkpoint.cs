using System;
using System.Collections.Generic;
using System.IO;
using MoonSharp.Interpreter;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Core.Wand;

public sealed partial class WandEngine
{
	private static readonly string[] Piles = { "deck", "discarded", "hand" };
	private static readonly string[] DeckFlags = {
		"first_shot", "start_reload", "reloading", "state_shuffled", "state_discarded_action", "state_destroyed_action", "use_game_log",
	};
	private Dictionary<string, Table> _actionsById;
	private BinaryWriter _drawWriter;

	// The sender and receiver already identified the physical layout. Only mutable draw state goes on this digest.
	internal ulong DrawFingerprint(WandState wand)
	{
		if (_casting != null || wand.PredictionOwner != _predictionWorld)
			throw new InvalidOperationException("invalid draw receipt owner");
		var writer = _drawWriter ??= new BinaryWriter(new MemoryStream());
		var stream = (MemoryStream)writer.BaseStream;
		stream.SetLength(0);
		foreach (var card in wand.Slots) writer.Write(card?.UsesRemaining ?? int.MinValue);
		bool restored = !wand.DeckDirty && wand.LuaDeck != null;
		writer.Write(restored);
		if (restored) {
			var state = (VmDeck)wand.LuaDeck;
			if (state.Owner != this) throw new InvalidOperationException("foreign draw receipt");
			writer.Write(wand.LuaUnlimited);
			foreach (var flag in DeckFlags) writer.Write(state.GetGlobal(flag).Boolean);
			writer.Write(state.GetGlobal("current_reload_time").Number);
			writer.Write(state.IsSharedCached ? wand.LuaCardsDrawn : state.GetGlobal("state_cards_drawn").Number);
			foreach (var name in Piles) {
				var pile = state.GetGlobal(name).Table;
				writer.Write(pile.Length);
				for (int index = 1; index <= pile.Length; index++) {
					var row = pile.Get(index).Table;
					writer.Write((int)row.Get("inventoryitem_id").Number);
					writer.Write((int)row.Get("deck_index").Number);
					writer.Write((int)row.Get("uses_remaining").Number);
					writer.Write(row.Get("is_identified").Boolean);
				}
			}
		}
		return Protocol.Hash(stream.GetBuffer().AsSpan(0, (int)stream.Length));
	}

	internal WandCastCheckpoint CaptureCheckpoint(WandState wand)
	{
		if (_casting != null) throw new InvalidOperationException("gun checkpoint requested during an action");
		if (wand.PredictionOwner != _predictionWorld) throw new InvalidOperationException("wand belongs to another cast world");
		var physical = wand.CopyPhysical();
		if (wand.DeckDirty || wand.LuaDeck == null) return new(physical, null);
		var deck = (VmDeck)wand.LuaDeck;
		if (deck.Owner != this) throw new InvalidOperationException("deck belongs to another gun VM");
		var piles = new WandCastCheckpoint.Card[Piles.Length][];
		for (int p = 0; p < Piles.Length; p++) {
			Table pile = deck.GetGlobal(Piles[p]).Table;
			var cards = piles[p] = new WandCastCheckpoint.Card[pile.Length];
			for (int i = 0; i < cards.Length; i++) {
				Table row = pile.Get(i + 1).Table;
				int slot = checked((int)row.Get("inventoryitem_id").Number - 1);
				if ((uint)slot >= wand.Slots.Length || wand.Slots[slot]?.ActionId != row.Get("id").String)
					throw new InvalidDataException("gun pile references an unknown physical card");
				cards[i] = new(slot, checked((int)row.Get("deck_index").Number), checked((int)row.Get("uses_remaining").Number),
					row.Get("is_identified").Boolean);
			}
		}
		byte flags = 0;
		for (int i = 0; i < DeckFlags.Length; i++)
			if (deck.GetGlobal(DeckFlags[i]).Boolean) flags |= (byte)(1 << i);
		return new(physical, new(piles, flags, deck.GetGlobal("current_reload_time").Number,
			deck.IsSharedCached ? wand.LuaCardsDrawn : deck.GetGlobal("state_cards_drawn").Number, wand.LuaUnlimited));
	}

	internal WandState RestoreCheckpoint(WandCastCheckpoint checkpoint)
	{
		if (_casting != null) throw new InvalidOperationException("gun checkpoint received during an action");
		var wand = checkpoint.Physical.CopyPhysical(_predictionWorld);
		if (checkpoint.Lua is not { } deck) return wand;
		if (_actionsById == null) {
			_actionsById = new(StringComparer.Ordinal);
			Table actions = Lua.Script.Globals.Get("actions").Table;
			for (int i = 1; i <= actions.Length; i++)
				if (actions.Get(i).Table is { } a && a.Get("id").String is { } id) _actionsById.TryAdd(id, a);
		}
		var saved = new VmDeck(this);
		var rows = new Table[wand.Slots.Length];
		for (int p = 0; p < Piles.Length; p++) {
			var pile = new Table(Lua.Script);
			foreach (var card in deck.Piles[p]) {
				if (rows[card.Slot] == null) {
					string id = wand.Slots[card.Slot].ActionId;
					if (!_actionsById.TryGetValue(id, out Table action)) throw new InvalidDataException("unknown checkpoint action: " + id);
					var row = new Table(Lua.Script);
					Lua.Call("clone_action", action, row);
					row["inventoryitem_id"] = card.Slot + 1;
					row["deck_index"] = card.DeckIndex;
					row["uses_remaining"] = card.Uses;
					row["is_identified"] = card.Identified;
					rows[card.Slot] = row;
				}
				pile.Append(DynValue.NewTable(rows[card.Slot]));
			}
			saved.SetGlobal(Piles[p], DynValue.NewTable(pile));
		}
		for (int i = 0; i < DeckFlags.Length; i++)
			saved.SetGlobal(DeckFlags[i], DynValue.NewBoolean((deck.Flags & (1 << i)) != 0));
		saved.SetGlobal("current_reload_time", DynValue.NewNumber(deck.ReloadTime));
		saved.SetGlobal("state_cards_drawn", DynValue.NewNumber(deck.CardsDrawn));
		wand.LuaDeck = saved;
		wand.LuaCardsDrawn = deck.CardsDrawn;
		wand.LuaUnlimited = deck.Unlimited;
		wand.DeckDirty = false;
		return wand;
	}
}
