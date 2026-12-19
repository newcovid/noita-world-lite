using System;
using System.IO;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Core.Wand;

/// <summary>A boundary between two casts. Contains physical cards and portable gun state only.
/// Action functions, tables and shared metadata are reconstructed in the receiving gun VM.</summary>
internal sealed class WandCastCheckpoint
{
	internal readonly record struct Card(int Slot, int DeckIndex, int Uses, bool Identified);
	internal sealed record Deck(Card[][] Piles, byte Flags, double ReloadTime, double CardsDrawn, bool Unlimited);

	internal readonly WandState Physical;
	internal readonly Deck Lua;
	internal WandCastCheckpoint(WandState physical, Deck lua) { Physical = physical; Lua = lua; }

	internal void Write(BinaryWriter w)
	{
		var state = Physical;
		var s = state.Stats;
		w.Write(s.ActionsPerRound); w.Write(s.Shuffle); w.Write(s.ReloadTime); w.Write(s.FireRateWait);
		w.Write(s.SpreadDegrees); w.Write(s.SpeedMultiplier); w.Write(s.Capacity); w.Write(s.ManaMax); w.Write(s.ManaChargeSpeed);
		w.Write(checked((ushort)s.AlwaysCasts.Count));
		foreach (var id in s.AlwaysCasts) Protocol.Text(w, id);
		w.Write(checked((ushort)state.Slots.Length));
		foreach (var slot in state.Slots) {
			w.Write(slot != null);
			if (slot == null) continue;
			Protocol.Text(w, slot.ActionId); w.Write(slot.CardId.ToByteArray()); w.Write(slot.UsesRemaining); w.Write(slot.Count);
		}
		w.Write(state.Mana); w.Write(state.NextCastFrame); w.Write(state.CastDelayStartFrame);
		w.Write(state.CastDelayEndFrame); w.Write(state.ManaFlashEndFrame); w.Write(state.ReloadStartFrame); w.Write(state.ReloadEndFrame);
		w.Write(Lua != null);
		if (Lua == null) return;
		w.Write(Lua.Flags); w.Write(Lua.ReloadTime); w.Write(Lua.CardsDrawn); w.Write(Lua.Unlimited);
		foreach (var pile in Lua.Piles) {
			w.Write(checked((ushort)pile.Length));
			foreach (var card in pile) {
				w.Write(checked((ushort)card.Slot)); w.Write(card.DeckIndex); w.Write(card.Uses); w.Write(card.Identified);
			}
		}
	}

	internal static WandCastCheckpoint Read(BinaryReader r)
	{
		var stats = new WandStats {
			ActionsPerRound = r.ReadInt32(), Shuffle = r.ReadBoolean(), ReloadTime = r.ReadInt32(), FireRateWait = r.ReadInt32(),
			SpreadDegrees = r.ReadSingle(), SpeedMultiplier = r.ReadSingle(), Capacity = r.ReadInt32(),
			ManaMax = r.ReadSingle(), ManaChargeSpeed = r.ReadSingle(),
		};
		int always = r.ReadUInt16();
		for (int i = 0; i < always; i++) stats.AlwaysCasts.Add(Protocol.Text(r));
		var slots = new WandSlot[r.ReadUInt16()];
		for (int i = 0; i < slots.Length; i++) {
			if (!r.ReadBoolean()) continue;
			string action = Protocol.Text(r);
			Guid id = Protocol.Guid(r);
			int uses = r.ReadInt32(), count = r.ReadInt32();
			if (action.Length == 0 || id == Guid.Empty || count < 1 || uses < -1 || count > 1 && uses >= 0)
				throw new InvalidDataException("invalid physical cast card");
			slots[i] = new WandSlot(action, uses, id, count);
		}
		var state = new WandState {
			Stats = stats, Slots = slots, Mana = r.ReadSingle(), NextCastFrame = r.ReadInt64(), CastDelayStartFrame = r.ReadInt64(),
			CastDelayEndFrame = r.ReadInt64(), ManaFlashEndFrame = r.ReadInt64(), ReloadStartFrame = r.ReadInt64(), ReloadEndFrame = r.ReadInt64(),
		};
		if (!float.IsFinite(state.Mana) || !float.IsFinite(stats.SpeedMultiplier) || !float.IsFinite(stats.SpreadDegrees) ||
			!float.IsFinite(stats.ManaMax) || !float.IsFinite(stats.ManaChargeSpeed)) throw new InvalidDataException("invalid cast numbers");
		if (!r.ReadBoolean()) return new(state, null);
		byte flags = r.ReadByte();
		double reload = r.ReadDouble(), drawn = r.ReadDouble();
		bool unlimited = r.ReadBoolean();
		if ((flags & 128) != 0 || !double.IsFinite(reload) || !double.IsFinite(drawn)) throw new InvalidDataException("invalid gun counters");
		var piles = new Card[3][];
		for (int p = 0; p < piles.Length; p++) {
			int length = r.ReadUInt16();
			if (length > slots.Length) throw new InvalidDataException("invalid gun pile length");
			var cards = piles[p] = new Card[length];
			for (int i = 0; i < length; i++) {
				var card = new Card(r.ReadUInt16(), r.ReadInt32(), r.ReadInt32(), r.ReadBoolean());
				if (card.Slot >= slots.Length || slots[card.Slot] == null) throw new InvalidDataException("missing physical gun card");
				cards[i] = card;
			}
		}
		return new(state, new(piles, flags, reload, drawn, unlimited));
	}
}
