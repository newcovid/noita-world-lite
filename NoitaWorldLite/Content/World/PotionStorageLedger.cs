using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using NoitaWorld.Core.Lite;
using Terraria;
using Terraria.ModLoader.IO;
using Journal = NoitaWorld.Content.Runtime.PotionCustodyJournal;

namespace NoitaWorld.Content.World;

/// <summary>Exact records for a shared native chest operation and its independently written evidence.</summary>
internal sealed record PotionStorageLedger(PotionStorageExchange Exchange, int X, int Y, int Slot, Guid Endpoint,
	int RoleSlot = -1, PotionStorageLedger.StorageKind Kind = PotionStorageLedger.StorageKind.NativeChest)
{
	internal enum StorageKind : byte { NativeChest = 1, MagicStorage }

	internal sealed record Evidence(string NativeBefore, string SidecarBefore, string NativeAfter = null, string SidecarAfter = null);

	internal static Evidence JournalEvidence(string journalSha, string afterSha = null) =>
		new(journalSha ?? "", journalSha ?? "", afterSha, afterSha);

	internal Journal.Entry[] WorldRecords(Journal.Stage stage, Evidence evidence) =>
		Records(stage, stage, evidence);

	internal Journal.Entry[] RoleRecords(Journal.Stage store, Journal.Stage receive, Evidence evidence) =>
		Records(store, receive, evidence);

	internal static bool IsStoredAt(Journal.Snapshot state, Guid container, Guid epoch, int x, int y, Guid generation,
		StorageKind kind = StorageKind.NativeChest)
	{
		Journal.Entry stored = null;
		foreach (var row in state.Entries) {
			if (row.Container != container || row.Stage is not (Journal.Stage.WorldStoragePrepared or Journal.Stage.WorldStorageCommitted))
				continue;
			if (row.BeforeEpoch == epoch) return false;
			if (row.AfterEpoch == epoch && row.Stage == Journal.Stage.WorldStorageCommitted)
				stored = row;
		}
		if (stored?.Active == null) return false;
		var record = Read(stored, out var leg);
		return leg.Direction == PotionStorageExchange.Direction.Store && record.Kind == kind && record.X == x &&
			record.Y == y && record.Endpoint == generation;
	}

	internal static List<MagicStorageWithdrawRescue.WorldEntryMeta> CollectWorldEntries(Journal.Snapshot state,
		Guid container, int x, int y, Guid generation, StorageKind kind)
	{
		var metas = new List<MagicStorageWithdrawRescue.WorldEntryMeta>();
		if (state == null || container == Guid.Empty) return metas;
		foreach (var row in state.Entries) {
			if (row.Container != container) continue;
			if (row.Stage is Journal.Stage.WorldStorageCanceled or Journal.Stage.WorldCanceled) continue;
			bool isPrepared = row.Stage == Journal.Stage.WorldStoragePrepared;
			bool isCommitted = row.Stage == Journal.Stage.WorldStorageCommitted;
			bool isStore = false;
			bool isReceive = false;
			bool sameEndpoint = false;
			bool hasPayload = false;
			bool isCorrupt = false;
			if ((isPrepared || isCommitted) && row.Active != null) {
				try {
					var record = Read(row, out var leg);
					isStore = leg.Direction == PotionStorageExchange.Direction.Store;
					isReceive = leg.Direction == PotionStorageExchange.Direction.Receive;
					sameEndpoint = generation != Guid.Empty && record.Kind == kind && record.X == x &&
						record.Y == y && record.Endpoint == generation;
					hasPayload = leg.CommittedItem != null;
				}
				catch (Exception ex) when (ex is InvalidDataException or ArgumentException or KeyNotFoundException or InvalidOperationException) {
					hasPayload = false;
					isCorrupt = true;
				}
			}
			metas.Add(new(
				row.Action,
				row.Owner,
				row.Container,
				row.BeforeEpoch,
				row.AfterEpoch,
				IsWorldStoragePrepared: isPrepared,
				IsWorldStorageCommitted: isCommitted,
				IsWorldStorageStore: isStore,
				IsWorldStorageReceive: isReceive,
				IsWorldOfferPaid: row.Stage == Journal.Stage.WorldOfferPaid,
				IsWorldOfferReserved: row.Stage == Journal.Stage.WorldOfferReserved,
				IsWorldThrowPrepared: row.Stage == Journal.Stage.WorldThrowPrepared,
				IsWorldThrowHeld: row.Stage == Journal.Stage.WorldThrowHeld,
				IsWorldThrowFinished: row.Stage == Journal.Stage.WorldThrowFinished,
				IsSameEndpoint: sameEndpoint,
				HasPayload: hasPayload,
				IsCorrupt: isCorrupt));
		}
		return metas;
	}

	internal static PotionStorageLedger Read(Journal.Entry entry, out PotionStorageExchange.Leg leg)
	{
		if (entry.Active == null || !entry.Active.TryGet("transaction", out TagCompound tag))
			throw new InvalidDataException("A storage record lacks its transaction scope.");
		var record = Read(tag);
		var exchange = record.Exchange;
		leg = exchange.Store?.Action == entry.Action ? exchange.Store :
			exchange.Receive?.Action == entry.Action ? exchange.Receive : null;
		if (leg == null || exchange.World != entry.World || exchange.Role != entry.Owner ||
			leg.Container != entry.Container || leg.Before != entry.BeforeEpoch ||
			(entry.Stage == Journal.Stage.RoleStorageReturned ? exchange.ReturnEpoch(leg) : leg.After) != entry.AfterEpoch ||
			!string.Equals(Digest(tag), entry.Payload, StringComparison.OrdinalIgnoreCase))
			throw new InvalidDataException("The verified storage tuple does not match its action body.");
		return record;
	}

	internal TagCompound Save()
	{
		var tag = new TagCompound {
			["exchange"] = Exchange.Save(), ["x"] = X, ["y"] = Y, ["slot"] = Slot, ["endpoint"] = Endpoint.ToString("N"),
		};
		if (RoleSlot != PotionStorageCarrier.Cursor) {
			tag["roleSlot"] = PotionStorageCarrier.Index(RoleSlot);
			if (PotionStorageCarrier.IsVoid(RoleSlot)) tag["roleArea"] = PotionStorageCarrier.VoidArea;
		}
		if (Kind != StorageKind.NativeChest) tag["kind"] = (byte)Kind;
		return tag;
	}

	internal static PotionStorageLedger Read(TagCompound tag)
	{
		var exchange = PotionStorageExchange.Read(tag.GetCompound("exchange"));
		var kind = tag.TryGet("kind", out byte value) ? (StorageKind)value : StorageKind.NativeChest;
		if (!Guid.TryParseExact(tag.GetString("endpoint"), "N", out var generation) || generation == Guid.Empty ||
			!tag.TryGet("x", out int x) || x < 0 || !tag.TryGet("y", out int y) || y < 0 ||
			!tag.TryGet("slot", out int slot) ||
			(kind switch { StorageKind.NativeChest => (uint)slot >= Chest.maxItems, StorageKind.MagicStorage => slot != -1, _ => true }))
			throw new InvalidDataException("A storage record lacks its actual native endpoint address.");
		int roleSlot = PotionStorageCarrier.Cursor;
		if (tag.TryGet("roleArea", out string area)) {
			if (kind != StorageKind.NativeChest || area != PotionStorageCarrier.VoidArea ||
				!tag.TryGet("roleSlot", out int index) || (uint)index >= Chest.maxItems)
				throw new InvalidDataException("A storage record names an invalid Void Vault carrier.");
			roleSlot = PotionStorageCarrier.Void(index);
		}
		else if (tag.TryGet("roleSlot", out int carrier)) {
			if ((uint)carrier >= PotionStorageCarrier.InventorySlots)
				throw new InvalidDataException("A storage record names an invalid inventory carrier.");
			roleSlot = carrier;
		}
		return new(exchange, x, y, slot, generation, roleSlot, kind);
	}

	internal bool Same(PotionStorageLedger other) => other != null && Digest(Save()) == Digest(other.Save());

	private Journal.Entry[] Records(Journal.Stage store, Journal.Stage receive, Evidence evidence)
	{
		var tag = Save();
		var storage = new TagCompound { ["transaction"] = tag, ["nativeBefore"] = evidence.NativeBefore, ["sidecarBefore"] = evidence.SidecarBefore };
		if (evidence.NativeAfter != null) storage["nativeAfter"] = evidence.NativeAfter;
		if (evidence.SidecarAfter != null) storage["sidecarAfter"] = evidence.SidecarAfter;
		string digest = Digest(tag);
		Journal.Entry Entry(PotionStorageExchange.Leg leg, Journal.Stage stage) =>
			new(leg.Action, Exchange.World, Exchange.Role, leg.Container, leg.Before,
				stage == Journal.Stage.RoleStorageReturned ? Exchange.ReturnEpoch(leg) : leg.After, stage, digest, storage);
		if (Exchange.Store is { } put)
			return Exchange.Receive is { } take ? [Entry(put, store), Entry(take, receive)] : [Entry(put, store)];
		return [Entry(Exchange.Receive, receive)];
	}

	internal static string ItemDigest(TagCompound row)
	{
		if (row == null) return null;
		var item = new TagCompound();
		foreach (var (key, value) in row)
			if (key != "slot")
				item[key] = value;
		return Digest(item);
	}

	internal static string Digest(TagCompound tag)
	{
		if (tag == null) return null;
		using var encoded = new MemoryStream();
		TagIO.ToStream(tag, encoded, false);
		return Convert.ToHexString(SHA256.HashData(encoded.GetBuffer().AsSpan(0, checked((int)encoded.Length))));
	}
}
