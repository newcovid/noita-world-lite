using System;
using System.Collections.Generic;
using System.IO;
using NoitaWorld.Core.Wand;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>A loose or mounted spell stack. An empty position has no identity.</summary>
public readonly record struct CardStack(Guid Id, string Action, int Uses, int Count)
{
	public const int MaxStack = 9999;
	public bool Empty => Id == Guid.Empty;

	public void Write(BinaryWriter w)
	{
		w.Write(Id.ToByteArray());
		if (Empty) return;
		Protocol.Text(w, Action, 128);
		w.Write(Uses);
		w.Write((ushort)Count);
	}

	public static CardStack Read(BinaryReader r)
	{
		Guid id = Protocol.Guid(r);
		if (id == Guid.Empty) return default;
		string action = Protocol.Text(r, 128);
		int uses = r.ReadInt32(), count = r.ReadUInt16();
		if (action.Length == 0 || uses < -1 || count is < 1 or > MaxStack)
			throw new InvalidDataException("spell stack");
		return new(id, action, uses, count);
	}
}

public readonly record struct SpellPositions(CardStack Wand, CardStack Loose)
{
	public void Write(BinaryWriter w) { Wand.Write(w); Loose.Write(w); }
	public static SpellPositions Read(BinaryReader r)
	{
		var positions = new SpellPositions(CardStack.Read(r), CardStack.Read(r));
		if (!positions.Wand.Empty && positions.Wand.Uses >= 0 && positions.Wand.Count != 1)
			throw new InvalidDataException("finite mounted spell stack");
		return positions;
	}
}

public enum SpellMoveKind : byte { Cursor, ToInventory, PlaceOne }

/// <summary>The edit names the actual inventory positions and the state the player saw there.</summary>
public readonly record struct SpellMove(long Number, Guid Wand, uint Revision, byte WandIndex, byte Slot,
	byte Loose, SpellMoveKind Kind, SpellPositions Before)
{
	public const byte Mouse = 58, NoSpace = byte.MaxValue;

	public void Write(BinaryWriter w)
	{
		w.Write(Number); w.Write(Wand.ToByteArray()); w.Write(Revision);
		w.Write(WandIndex); w.Write(Slot); w.Write(Loose); w.Write((byte)Kind);
		Before.Write(w);
	}

	public static SpellMove Read(BinaryReader r)
	{
		long number = r.ReadInt64(); Guid wand = Protocol.Guid(r); uint revision = r.ReadUInt32();
		byte wandIndex = r.ReadByte(), slot = r.ReadByte(), loose = r.ReadByte();
		var kind = (SpellMoveKind)r.ReadByte();
		if (number <= 0 || wand == Guid.Empty || wandIndex >= Mouse || loose == wandIndex ||
			kind > SpellMoveKind.PlaceOne || (kind == SpellMoveKind.ToInventory ? loose >= 50 : loose != Mouse))
			throw new InvalidDataException("spell move");
		return new(number, wand, revision, wandIndex, slot, loose, kind, SpellPositions.Read(r));
	}

	public bool Touches(int index) => index == WandIndex || index == Loose;
}

public static class SpellMoveRules
{
	private static bool SameSpell(CardStack a, CardStack b) => a.Action == b.Action && a.Uses == b.Uses;

	public static bool CanStore(CardStack destination, CardStack card) =>
		destination.Empty || SameSpell(destination, card) && destination.Count <= CardStack.MaxStack - card.Count;

	/// <summary>Plan a wand edit and conserve card counts across both positions.</summary>
	public static bool TryPlan(SpellPositions before, SpellMoveKind kind, Func<string, int?> maxUses, out SpellPositions after)
	{
		var (wand, loose) = before;
		after = default;
		bool Valid(CardStack card) => card.Empty || card.Count is >= 1 and <= CardStack.MaxStack &&
			maxUses(card.Action) is int max && (max < 0 ? card.Uses == -1 : card.Uses >= 0 && card.Uses <= max);
		if (!Valid(wand) || !Valid(loose) || !wand.Empty && wand.Uses >= 0 && wand.Count != 1 || wand.Id == loose.Id)
			return false;

		if (kind > SpellMoveKind.PlaceOne || kind == SpellMoveKind.PlaceOne && (!wand.Empty || loose.Empty))
			return false;
		if (kind == SpellMoveKind.ToInventory) {
			if (wand.Empty || !CanStore(loose, wand))
				return false;
			after = new(default, loose.Empty ? wand : loose with { Count = loose.Count + wand.Count });
			return true;
		}
		if (loose.Count > 1 && (kind == SpellMoveKind.PlaceOne || loose.Uses >= 0)) {
			if (!wand.Empty)
				return false;
			// The remaining cursor stack keeps its identity. The prepared transaction retains
			// this new identity for retries until both peers have committed the move.
			after = new(loose with { Id = Guid.NewGuid(), Count = 1 }, loose with { Count = loose.Count - 1 });
			return true;
		}
		if (wand.Empty || loose.Empty || loose.Uses >= 0 || !SameSpell(wand, loose)) {
			after = new(loose, wand);
			return true;
		}
		int transfer = Math.Min(loose.Count, CardStack.MaxStack - wand.Count);
		if (transfer == 0)
			return false;
		after = new(wand with { Count = wand.Count + transfer },
			transfer == loose.Count ? default : loose with { Count = loose.Count - transfer });
		return true;
	}
}

public enum SpellSlotKind : byte { None = 0, Spell = 1, Wand = 2 }

/// <summary>Noita-relevant slot identity for dirty-slot multiplayer sync; ordinary Terraria items collapse to <see cref="SpellSlotKind.None"/>.</summary>
public readonly record struct SpellSlotFingerprint(SpellSlotKind Kind, int Type, int Stack, Guid Id, ulong Detail)
{
	public static SpellSlotFingerprint Empty => default;

	public static SpellSlotFingerprint ForSpell(int type, int stack, Guid cardId, int usesRemaining) =>
		new(SpellSlotKind.Spell, type, stack, cardId, unchecked((ulong)(uint)usesRemaining));

	public static SpellSlotFingerprint ForWand(int type, int stack, Guid networkId, ulong slotLayoutHash) =>
		new(SpellSlotKind.Wand, type, stack, networkId, slotLayoutHash);

	/// <summary>Hash mounted slot identities and counts while ignoring remaining-uses and cast-revision churn on other wands.</summary>
	public static ulong HashWandSlots(WandSlot[] slots)
	{
		const ulong offset = 14695981039346656037UL;
		const ulong prime = 1099511628211UL;
		ulong hash = offset;
		if (slots == null) return hash;
		hash = (hash ^ (uint)slots.Length) * prime;
		Span<byte> guidBytes = stackalloc byte[16];
		for (int i = 0; i < slots.Length; i++) {
			WandSlot slot = slots[i];
			if (slot == null) {
				hash = (hash ^ 255UL) * prime;
				continue;
			}
			hash = (hash ^ (uint)i) * prime;
			if (slot.CardId.TryWriteBytes(guidBytes)) {
				for (int b = 0; b < 16; b++)
					hash = (hash ^ guidBytes[b]) * prime;
			}
			string action = slot.ActionId ?? "";
			for (int c = 0; c < action.Length; c++)
				hash = (hash ^ action[c]) * prime;
			hash = (hash ^ (uint)slot.Count) * prime;
		}
		return hash;
	}
}

/// <summary>Tracks last-synced Noita inventory slot states so wand edits only sync touched and changed slots.</summary>
public sealed class SpellSlotSyncTracker
{
	public const int SlotCount = SpellMove.Mouse + 1;
	private readonly SpellSlotFingerprint[] _synced = new SpellSlotFingerprint[SlotCount];
	private bool _initialized;
	private bool _cursorDirty = true;

	public bool Initialized => _initialized;

	public void Reset()
	{
		_initialized = false;
		_cursorDirty = true;
		Array.Clear(_synced);
	}

	public void Seed(ReadOnlySpan<SpellSlotFingerprint> slots, bool includeCursor = false)
	{
		if (slots.Length < SlotCount)
			throw new ArgumentException("Expected full inventory slot span including cursor.", nameof(slots));
		int count = includeCursor ? SlotCount : SpellMove.Mouse;
		slots[..count].CopyTo(_synced);
		if (!includeCursor)
			_synced[SpellMove.Mouse] = default;
		_initialized = true;
		_cursorDirty = !includeCursor;
	}

	public void RecordAll(ReadOnlySpan<SpellSlotFingerprint> slots) => Seed(slots, includeCursor: true);

	public void RecordSlot(int slot, SpellSlotFingerprint fingerprint)
	{
		if (slot is < 0 or >= SlotCount) return;
		_synced[slot] = fingerprint;
		if (slot == SpellMove.Mouse)
			_cursorDirty = false;
	}

	/// <summary>Collects the move's endpoints plus any slot whose Noita fingerprint changed. Returns false when uninitialized so caller runs a full baseline sync.</summary>
	public bool CollectDirtySlots(ReadOnlySpan<SpellSlotFingerprint> current, int wandIndex, int looseIndex, List<int> slotsToSync)
	{
		slotsToSync.Clear();
		if (current.Length < SlotCount)
			throw new ArgumentException("Expected full inventory slot span including cursor.", nameof(current));
		if (!_initialized)
			return false;
		for (int i = 0; i < SlotCount; i++) {
			if (i == wandIndex || i == looseIndex || (i == SpellMove.Mouse && _cursorDirty) || current[i] != _synced[i])
				slotsToSync.Add(i);
		}
		return true;
	}
}

public readonly record struct SpellMoveClick(Guid WandId, int Slot, SpellMoveKind Kind);

/// <summary>Bounded FIFO of rapid wand UI clicks on distinct (wand, slot) pairs so impatient double-clicks never undo an in-flight move.</summary>
public sealed class SpellMoveClickQueue
{
	public const int MaxQueued = 8;
	private readonly Queue<SpellMoveClick> _queue = new();

	public int Count => _queue.Count;

	public void Clear() => _queue.Clear();

	public bool TryEnqueue(SpellMoveClick click, Guid? activeWandId, int activeSlot)
	{
		if (click.WandId == Guid.Empty || click.Slot < 0 || click.Kind > SpellMoveKind.PlaceOne || _queue.Count >= MaxQueued)
			return false;
		if (activeWandId == click.WandId && activeSlot == click.Slot)
			return false;
		foreach (SpellMoveClick existing in _queue) {
			if (existing.WandId == click.WandId && existing.Slot == click.Slot)
				return false;
		}
		_queue.Enqueue(click);
		return true;
	}

	public bool TryDequeue(out SpellMoveClick click) => _queue.TryDequeue(out click);
}
