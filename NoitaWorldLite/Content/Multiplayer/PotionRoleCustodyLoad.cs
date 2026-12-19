using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.IO;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Claim = NoitaWorld.Content.World.NaturalPotionDiskReader.Claim;
using Journal = NoitaWorld.Content.Runtime.PotionCustodyJournal;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Reconcile native role data with independently persisted potion custody before displaying its inventory.</summary>
public sealed class PotionRoleCustodyLoad : ModPlayer
{
	private const string HiddenField = "hidden";
	private const int OrdinarySlots = 50;
	private const string AreaField = "roleArea";
	private const string Inventory = "inventory";
	private const string Temporary = "temporaryItemSlots";
	private static readonly string[] NativeAreas = [Inventory, "bank", "bank2", "bank3", "bank4", Temporary];

	private readonly record struct Slot(string Area, int Index, Item[] Items)
	{
		internal Item Item => Items[Index];
		internal bool Empty => Item == null || Item.IsAir;
	}

	private sealed record Recovery(PlayerFileData File, Claim Claim, TagCompound Item, int Slot);
	private sealed record RoleData(TagCompound Tags, TagCompound[] Native, TagCompound[] Parked, List<Claim> Receipts);
	[ThreadStatic] private static Recovery _projecting;
	private List<TagCompound> _parked = [];
	private TagCompound _unreadable;
	private PotionIncomingRole.Held _pendingPublished;
	internal bool HasUnprovedData => _parked.Count != 0 || _unreadable != null;
	internal PotionIncomingRole.Held PendingPublication => _pendingPublished;
	internal bool HasCanceledProjection(PotionThrowRoleEscrow.Held held) =>
		_unreadable == null && _parked.Count(row => PotionReclaimRole.Matches(row, held)) == 1;

	internal static void WithholdNativeCarrier(Player player, int slot, string expectedDigest)
	{
		Item[] items = slot == PotionStorageCarrier.Cursor ? LoadedTemporaryItems(player) : PotionStorageCarrier.Items(player, slot);
		int index = PotionStorageCarrier.Index(slot);
		if (expectedDigest != null && index < items.Length && items[index] is { IsAir: false } item &&
			PotionStorageLedger.Digest(ItemIO.Save(item)) == expectedDigest)
			item.TurnToAir();
	}

	internal void ClearSharedProjection(Guid container, Guid epoch) =>
		_parked.RemoveAll(row => SameEpoch(row, container, epoch));

	internal void ClearCanceledProjection(PotionThrowRoleEscrow.Held held) =>
		_parked.RemoveAll(row => PotionReclaimRole.Matches(row, held));

	internal static void RemoveCanceledProjection(TagCompound tags, PotionThrowRoleEscrow.Held held)
	{
		var data = NaturalPotionRoleCheckpoint.FindModRecord(tags, nameof(PotionRoleCustodyLoad), required: true);
		var saved = data.GetList<TagCompound>(HiddenField);
		if (saved.Count(row => PotionReclaimRole.Matches(row, held)) != 1)
			throw new InvalidDataException("The native role no longer has the exact unavailable return.");
		data[HiddenField] = saved.Where(row => !PotionReclaimRole.Matches(row, held)).ToList();
	}

	public override void SaveData(TagCompound tag)
	{
		if (_unreadable != null) {
			foreach (var pair in _unreadable) tag[pair.Key] = pair.Value;
			if (_parked.Count != 0) tag["additionalHidden"] = _parked;
		}
		else if (_parked.Count != 0) tag[HiddenField] = _parked;
	}

	public override void LoadData(TagCompound tag)
	{
		_unreadable = null;
		_parked.Clear();
		_pendingPublished = null;
		if (tag.Count == 0) return;
		if (tag.TryGet(HiddenField, out List<TagCompound> rows) && rows.All(Managed) && !tag.ContainsKey("additionalHidden"))
			_parked.AddRange(rows);
		else {
			_unreadable = tag;
			if (tag.TryGet("additionalHidden", out List<TagCompound> extra) && extra.All(Managed))
				_parked.AddRange(extra);
		}
	}

	internal static void AfterNativeLoad(PlayerFileData file, byte[] mod)
	{
		if (Main.dedServ || file is not { IsCloudSave: false, ServerSideCharacter: false, Player: { loadStatus: 0 } player } ||
			!Path.IsPathFullyQualified(file.Path ?? "") ||
			!Path.GetExtension(file.Path).Equals(".plr", StringComparison.OrdinalIgnoreCase))
			return;
		var state = player.GetModPlayer<PotionRoleCustodyLoad>();
		var outbound = player.GetModPlayer<PotionThrowRoleEscrow>();
		var incoming = player.GetModPlayer<PotionIncomingRole>();
		if (!state.HasUnprovedData && !outbound.HasNativeCustody && incoming.Current == null &&
			!Slots(player, loaded: true).Any(slot => Managed(slot.Item)))
			return;
		try {
			var owner = player.GetModPlayer<PerkCharacterIdentity>().Id;
			var disk = DecodeRole(mod, owner);
			var journal = Journal.Read(PotionIncomingRole.RoleBinding(file, owner));
			if (journal.State != Journal.ReadState.Valid || state._unreadable != null) {
				state.Quarantine(disk, outbound);
				return;
			}
			state.Reconcile(disk, journal.Snapshot, outbound);
		}
		catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
			state.Quarantine(null, outbound);
			NoitaWorldMod.Instance.Logger.Warn("Managed potion custody could not be verified for this role; its item remains hidden.", error);
		}
	}

	private void Reconcile(RoleData disk, Journal.Snapshot current, PotionThrowRoleEscrow outbound)
	{
		var all = disk.Native.Concat(_parked).ToArray();
		var verified = current.Entries.Where(row => row.Stage == Journal.Stage.RoleOutbound &&
			TryReadOutbound(row, out _)).ToArray();
		outbound.HideLoadedCustody();
		if (outbound.LoadedHold is { } held) {
			var entry = current.Find(held.Action);
			if (entry == null && PotionOutboundRole.OwnsEpoch(current, held.Container, held.Epoch))
				outbound.AdoptLoadedCustody(held, needsNativeWrite: false);
			if (entry is { Stage: Journal.Stage.RoleOutboundSettled or Journal.Stage.RoleReclaimed } &&
				SameOutbound(entry, held))
				outbound.ClearSettledOnLoad();
		}
		if (verified is [var transfer] && TryReadOutbound(transfer, out var restored) &&
			(outbound.LoadedHold is { } prior ? SameOutbound(transfer, prior) :
			all.Any(item => SameEpoch(item, restored.Container, restored.Epoch))) &&
			!all.Any(item => Id(item, "containerIdentity") == restored.Container &&
				Id(item, "ownershipEpoch") != restored.Epoch &&
				PotionOutboundRole.OwnsEpoch(current, restored.Container, Id(item, "ownershipEpoch"))))
			outbound.AdoptLoadedCustody(restored, needsNativeWrite: outbound.LoadedHold == null);

		_parked.RemoveAll(item => Disposed(current, item));
		foreach (var slot in Slots(Player, loaded: true)) {
			Item item = slot.Item;
			if (!Managed(item)) continue;
			var raw = NativeRecord(disk, slot);
			if (Disposed(current, raw)) {
				item.TurnToAir();
				continue;
			}
			if (!PotionOutboundRole.OwnsEpoch(current, Id(raw, "containerIdentity"), Id(raw, "ownershipEpoch")) ||
				all.Count(other => SameEpoch(other, Id(raw, "containerIdentity"), Id(raw, "ownershipEpoch"))) > 1)
				Park(slot, raw);
		}
		RestoreVerifiedOrdinary(disk, current);
		var recoverable = disk.Receipts.Select(claim => Candidate(disk, current, claim)).Where(held => held != null).ToArray();
		if (recoverable is [var recovery] && _parked.Count(row => ExactItem(row, recovery.Claim)) == 1)
			_pendingPublished = recovery;
	}

	private void RestoreVerifiedOrdinary(RoleData disk, Journal.Snapshot current)
	{
		foreach (TagCompound recorded in disk.Parked) {
			Guid container = Id(recorded, "containerIdentity"), epoch = Id(recorded, "ownershipEpoch");
			if (!PotionOutboundRole.OwnsEpoch(current, container, epoch) ||
				disk.Parked.Count(row => SameEpoch(row, container, epoch)) != 1 ||
				disk.Native.Any(row => SameEpoch(row, container, epoch)) ||
				_parked.Where(row => SameEpoch(row, container, epoch)).ToArray() is not [var local] ||
				ContainsContainer(Player, container, loaded: true) ||
				ItemIO.Load(recorded) is not { ModItem: NoitaThing item } restored ||
				item.ContainerIdentity != container || item.OwnershipEpoch != epoch)
				continue;
			string area = Area(recorded);
			int wanted = recorded.GetShort("slot");
			var original = Slots(Player, loaded: true).FirstOrDefault(slot => slot.Area == area && slot.Index == wanted);
			if (original.Items != null && original.Empty)
				original.Items[original.Index] = restored;
			else {
				int spare = Array.FindIndex(Player.inventory, 0, OrdinarySlots, item => item.IsAir);
				if (spare < 0) continue;
				Player.inventory[spare] = restored;
			}
			_parked.Remove(local);
		}
	}

	private void Quarantine(RoleData disk, PotionThrowRoleEscrow outbound)
	{
		outbound.HideLoadedCustody();
		_pendingPublished = null;
		foreach (var slot in Slots(Player, loaded: true))
			if (Managed(slot.Item))
				Park(slot, NativeRecord(disk, slot));
	}

	private void Park(Slot slot, TagCompound raw)
	{
		_parked.Add(raw);
		slot.Item.TurnToAir();
	}

	private static TagCompound NativeRecord(RoleData disk, Slot slot)
	{
		var bottle = (NoitaThing)slot.Item.ModItem;
		var original = disk?.Native.FirstOrDefault(row => Area(row) == slot.Area && row.GetShort("slot") == slot.Index &&
			SameEpoch(row, bottle.ContainerIdentity, bottle.OwnershipEpoch));
		if (original != null) return original;
		var serialized = ItemIO.Save(slot.Item);
		serialized["slot"] = (short)slot.Index;
		if (slot.Area != Inventory) serialized[AreaField] = slot.Area;
		return serialized;
	}

	private static string Area(TagCompound row) => row.TryGet(AreaField, out string area) ? area : Inventory;

	private static int Size(string area) => area switch {
		Inventory => OrdinarySlots,
		Temporary => 4,
		_ => Chest.maxItems,
	};

	private static IEnumerable<Slot> Slots(Player player, bool loaded)
	{
		foreach (string area in NativeAreas) {
			Item[] items = area switch {
				Inventory => player.inventory,
				"bank" => player.bank.item,
				"bank2" => player.bank2.item,
				"bank3" => player.bank3.item,
				"bank4" => player.bank4.item,
				Temporary when loaded => LoadedTemporaryItems(player),
				Temporary when ReferenceEquals(player, Main.LocalPlayer) =>
					[Main.mouseItem, Main.CreativeMenu.GetItemByIndex(0), Main.guideItem, Main.reforgeItem],
				_ => [],
			};
			for (int index = 0; index < Math.Min(Size(area), items.Length); index++)
				yield return new(area, index, items);
		}
	}

	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_temporaryItemSlots")]
	internal static extern ref Item[] LoadedTemporaryItems(Player player);

	private static bool ContainsContainer(Player player, Guid container, bool loaded) => Slots(player, loaded).Any(slot =>
		Managed(slot.Item) && ((NoitaThing)slot.Item.ModItem).ContainerIdentity == container);

	internal bool ProveAwaitingPublication(PlayerFileData file, Claim claim)
	{
		if (_pendingPublished is not { } previous || !NaturalPotionRoleCheckpoint.SameReceipt(previous.Claim, claim))
			return false;
		try {
			return ReadPublication(file, claim) is { } proof && ExactItem(proof.Item, claim);
		}
		catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) { return false; }
	}

	internal bool TryFinishPublication(PlayerFileData file, Claim paid, out NaturalPotionRoleCheckpoint.Result result)
	{
		result = default;
		if (paid.Stage != NaturalPotionDiskReader.Stage.Paid || _pendingPublished is not { } expected ||
			!NaturalPotionRoleCheckpoint.SameReceipt(expected.Claim, paid))
			return false;

		result = new(NaturalPotionRoleCheckpoint.State.Unknown, "A recovered published native role is still waiting for exact paid readback.");
		lock (Player) {
			try {
				var proof = ReadPublication(file, paid);
				if (proof == null || _parked.Count(row => ExactItem(row, paid)) != 1 ||
					ContainsContainer(Player, paid.ContainerKey, loaded: false))
					return true;
				int slot = proof.PreferredSlot;
				if (!Player.inventory[slot].IsAir)
					slot = Array.FindIndex(Player.inventory, 0, OrdinarySlots, item => item.IsAir);
				if (slot < 0) return true;

				var native = ReadCurrent(file, paid.Owner);
				if (native.Native.Count(item => Area(item) == Inventory && ExactItem(item, paid) && item.GetShort("slot") == slot) != 1) {
					try {
						_projecting = new(file, paid, proof.Item, slot);
						SpellMoveCheckpoint.SavePotionRole(file);
					}
					finally { _projecting = null; }
					native = ReadCurrent(file, paid.Owner);
				}
				if (native.Native.Where(item => ExactItem(item, paid)).ToArray() is not [var actual] ||
					Area(actual) != Inventory || actual.GetShort("slot") != slot || native.Parked.Any(item => SameEpoch(item, paid.ContainerKey, paid.PublicationEpoch)) ||
					!native.Receipts.Any(claim => NaturalPotionRoleCheckpoint.SameReceipt(claim, paid)) ||
					!Player.inventory[slot].IsAir || ItemIO.Load(actual) is not { ModItem: NoitaThing } recovered ||
					!PotionIncomingRole.RecordPublished(file, paid))
					return true;
				_parked.RemoveAll(row => ExactItem(row, paid));
				_pendingPublished = null;
				Player.GetModPlayer<PotionThrowRoleEscrow>().ConfirmRePickup(paid);
				Player.inventory[slot] = recovered;
				result = new(NaturalPotionRoleCheckpoint.State.ProvedNew, "The recovered true paid generation was published once.");
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				NoitaWorldMod.Instance.Logger.Warn("Could not re-prove the paid recovered potion.", error);
			}
		}
		return true;
	}

	internal static void Project(PlayerFileData file, TagCompound tags)
	{
		if (_projecting is not { } active || !ReferenceEquals(file, active.File)) return;
		var existing = NaturalPotionRoleCheckpoint.FindModRecord(tags, nameof(PotionRoleCustodyLoad), required: true);
		if (NaturalPotionRoleCheckpoint.ReadIdentity(tags) != active.Claim.Owner || !file.Player.inventory[active.Slot].IsAir ||
			ReadParked(existing).Where(row => ExactItem(row, active.Claim)).ToArray() is not [var parked] ||
			tags.GetList<TagCompound>(Inventory).Any(row => row.GetShort("slot") == active.Slot) ||
			NativeAreas.Any(area => tags.GetList<TagCompound>(area).Any(row => Managed(row) &&
				SameEpoch(row, active.Claim.ContainerKey, active.Claim.PublicationEpoch))))
			throw new InvalidDataException("The host changed the quarantined potion, recipient or chosen slot.");
		var items = tags.GetList<TagCompound>("inventory").ToList();
		var copy = ItemIO.Save(ItemIO.Load(active.Item));
		copy["slot"] = (short)active.Slot;
		items.Add(copy);
		tags["inventory"] = items;
		existing[HiddenField] = existing.GetList<TagCompound>(HiddenField).Where(row => !ReferenceEquals(row, parked)).ToList();
	}

	private static PotionIncomingRole.Held ReadPublication(PlayerFileData file, Claim claim)
	{
		var disk = ReadCurrent(file, claim.Owner);
		var journal = Journal.Read(PotionIncomingRole.RoleBinding(file, claim.Owner));
		return journal.State == Journal.ReadState.Valid ? Candidate(disk, journal.Snapshot, claim) : null;
	}

	private static PotionIncomingRole.Held Candidate(RoleData disk, Journal.Snapshot current, Claim prior)
	{
		if (current.Find(prior.Id) is not { Stage: Journal.Stage.RoleIncomingStaged, Active: { } active } entry ||
			entry.BeforeEpoch != prior.BeforeEpoch || entry.AfterEpoch != prior.PublicationEpoch ||
			entry.Owner != prior.Owner || entry.World != prior.World || entry.Container != prior.ContainerKey || entry.Payload != prior.Payload ||
			!disk.Receipts.Any(claim => NaturalPotionRoleCheckpoint.SameReceipt(claim, prior)) ||
			NaturalPotionRoleCheckpoint.FindModRecord(disk.Tags, nameof(PotionIncomingRole), required: false) != null)
			return null;
		var held = PotionIncomingRole.Held.Read(active);
		if (!NaturalPotionRoleCheckpoint.SameReceipt(held.Claim, prior) ||
			disk.Native.Concat(disk.Parked).Where(row => SameEpoch(row, prior.ContainerKey, prior.PublicationEpoch)).ToArray()
				is not [var row] || !ExactItem(row, prior) || Disposed(current, row))
			return null;
		int slot = row.GetShort("slot");
		return Area(row) == Inventory && slot is >= 0 and < OrdinarySlots ? new(held.Claim, slot, row) : null;
	}

	internal static bool TryReadOutbound(Journal.Entry entry, out PotionThrowRoleEscrow.Held held)
	{
		held = null;
		if (entry is not { Stage: Journal.Stage.RoleOutbound, Active: { } active } ||
			!active.TryGet("held", out TagCompound raw))
			return false;
		try {
			var value = PotionThrowRoleEscrow.Held.Read(raw);
			if (!SameOutbound(entry, value))
				return false;
			held = value;
			return true;
		}
		catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) { return false; }
	}

	private static bool SameOutbound(Journal.Entry row, PotionThrowRoleEscrow.Held held) =>
		row.Action == held.Action && row.World == held.World && row.Owner == held.Owner && row.Container == held.Container &&
		row.BeforeEpoch == held.Epoch && row.AfterEpoch == NaturalPotionClaim.SourceEpoch(held.Action, held.Container) &&
		row.Payload == held.Payload;

	private static RoleData ReadCurrent(PlayerFileData file, Guid expected) =>
		DecodeRole(File.ReadAllBytes(Path.ChangeExtension(file.Path, ".tplr")), expected);

	private static RoleData DecodeRole(byte[] actual, Guid expected)
	{
		using var stream = new MemoryStream(actual ?? throw new InvalidDataException("No actual managed role sidecar."), writable: false);
		TagCompound root = NaturalPotionDiskReader.ReadCompleteSidecar(stream);
		if (NaturalPotionRoleCheckpoint.ReadIdentity(root) != expected)
			throw new InvalidDataException("The native role and its owner identity disagree.");
		var receipts = NaturalPotionRoleReceipt.ReadTable(
			NaturalPotionRoleCheckpoint.FindModRecord(root, nameof(NaturalPotionRoleReceipt), required: false));
		if (receipts.Any(claim => claim.Owner != expected))
			throw new InvalidDataException("The native role contains a receipt for a different owner.");
		var native = ReadNative(root).ToArray();
		var archived = ReadParked(NaturalPotionRoleCheckpoint.FindModRecord(root, nameof(PotionRoleCustodyLoad), required: false));
		return new(root, native, archived, receipts);
	}

	private static IEnumerable<TagCompound> ReadNative(TagCompound root)
	{
		foreach (string area in NativeAreas) {
			foreach (var item in root.GetList<TagCompound>(area)) {
				int index = item.GetShort("slot");
				if (index < 0 || index >= Size(area) || !Managed(item)) continue;
				if (area != Inventory) item[AreaField] = area;
				yield return item;
			}
		}
	}

	private static TagCompound[] ReadParked(TagCompound tag) => tag?.TryGet(HiddenField, out List<TagCompound> values) == true &&
		!tag.ContainsKey("additionalHidden") && values.All(Managed) ? values.ToArray() : [];

	private static bool Disposed(Journal.Snapshot data, TagCompound item) => data.Entries.Any(row =>
		row.Stage is Journal.Stage.RoleOutbound or Journal.Stage.RoleOutboundSettled or Journal.Stage.RoleReclaimed or
			Journal.Stage.RoleStoragePrepared or Journal.Stage.RoleStorageStaged or Journal.Stage.RoleStorageSettled or
			Journal.Stage.RoleStoragePublished or Journal.Stage.RoleStorageReturned &&
		SameEpoch(item, row.Container, row.BeforeEpoch));

	private static bool ExactItem(TagCompound row, Claim claim) => SameEpoch(row, claim.ContainerKey, claim.PublicationEpoch) &&
		NaturalPotionPayload.ItemDigest(row) == claim.Payload;

	private static bool SameEpoch(TagCompound row, Guid container, Guid epoch) =>
		Id(row, "containerIdentity") == container && Id(row, "ownershipEpoch") == epoch;

	private static Guid Id(TagCompound item, string name) => Guid.TryParseExact(item.GetCompound("data").GetString(name), "N", out var id)
		? id : Guid.Empty;

	private static bool Managed(TagCompound tag) => tag.GetString("mod") == NaturalPotionPayload.ModName &&
		tag.GetString("name") == "Thing_pickup_potion" && Id(tag, "containerIdentity") != Guid.Empty;

	private static bool Managed(Item item) =>
		item?.ModItem is NoitaThing { IsPotion: true } bottle && bottle.ContainerIdentity != Guid.Empty;
}
