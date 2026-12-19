using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Journal = NoitaWorld.Content.Runtime.PotionCustodyJournal;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Prepare and publish the real ordinary Core using the active character's native save pair.</summary>
public sealed class MagicStorageCoreRole : ModPlayer
{
	private MagicStorageCorePlan _held;
	private TagCompound _unreadable;
	private bool _firstRecovery;
	private (Item Item, int Slot)? _returnAwaiting;
	private readonly List<TagCompound> _unproved = [];
	internal MagicStorageCorePlan Pending => _held;

	public override void SaveData(TagCompound tag)
	{
		if (_held != null) tag["held"] = _held.Save();
		if (_unreadable != null) tag["unreadable"] = _unreadable;
		if (_unproved.Count > 0) tag["unproved"] = _unproved;
	}

	public override void LoadData(TagCompound tag)
	{
		_held = null;
		_firstRecovery = false;
		_returnAwaiting = null;
		_unreadable = tag.TryGet("unreadable", out TagCompound old) ? old : null;
		_unproved.Clear();
		_unproved.AddRange(tag.GetList<TagCompound>("unproved"));
		if (tag.TryGet("held", out TagCompound held)) {
			try { _held = MagicStorageCorePlan.Read(held); }
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) { _unreadable = held; }
		}
	}

	internal static Item Selected(Player player, int slot) => slot < 0 ? Main.mouseItem : player.inventory[slot];

	internal TagCompound Prepare(MagicStorageCorePlan plan, string requested)
	{
		if (!TryBinding(plan, out var file, out var binding)) return null;
		lock (Player) {
			var read = Journal.Read(binding);
			if (_held != null && !_held.Same(plan) || _unreadable != null || _unproved.Count != 0) return null;
			if (read.State == Journal.ReadState.Missing) read = Journal.Initialize(binding);
			if (read.State != Journal.ReadState.Valid) return null;
			var existing = read.Snapshot.Find(plan.Action);
			if (existing != null && (existing.Stage != Journal.Stage.RoleCorePrepared ||
				!plan.Matches(existing))) return null;

			Item selected = Selected(Player, plan.Slot);
			if (_held == null) {
				if (selected.IsAir || selected.stack != 1 || MagicStorageCoreMark.Mark(selected) is not { Carrier: var carrier } mark ||
					carrier != Guid.Empty || PotionStorageLedger.Digest(ItemIO.Save(selected)) != requested)
					return null;
				mark.Owner = plan.Owner;
				mark.Carrier = plan.Carrier;
				try {
					if (PotionStorageLedger.Digest(ItemIO.Save(selected)) != PotionStorageLedger.Digest(plan.Item)) {
						mark.Owner = mark.Carrier = Guid.Empty;
						return null;
					}
					_held = plan;
					SpellMoveCheckpoint.SavePotionRole(file);
				}
				finally {
					if (_held == null) mark.Owner = mark.Carrier = Guid.Empty;
					else Ledger.SetCustodySlot(Player, plan.Slot, new Item());
				}
			}
			if (existing == null) {
				var marked = ReadPair(file, plan.Owner, plan.Slot);
				if (marked.Item == null || !MagicStorageCoreMark.Raw(marked.Item, plan.Owner, plan.Carrier) ||
					Digest(marked.Item) != Digest(plan.Item) || marked.Held == null ||
					!MagicStorageCorePlan.Read(marked.Held).Same(plan)) return null;
				read = Journal.Commit(binding, read, plan.Record(Journal.Stage.RoleCorePrepared, marked.Proof()));
				_firstRecovery = read.State != Journal.ReadState.Valid;
				if (_firstRecovery) return null;
			}
			SpellMoveCheckpoint.SavePotionRole(file);
			var escrowed = ReadPair(file, plan.Owner, plan.Slot);
			if (escrowed.Item != null && MagicStorageCoreMark.Raw(escrowed.Item, plan.Owner, plan.Carrier) ||
				escrowed.Held == null || !MagicStorageCorePlan.Read(escrowed.Held).Same(plan))
				return null;
			return escrowed.Proof();
		}
	}

	internal bool Finish(MagicStorageCorePlan plan, bool inserted)
	{
		if (_held?.Same(plan) != true || !TryBinding(plan, out var file, out var binding)) return false;
		lock (Player) {
			var read = Journal.Read(binding);
			if (read.State == Journal.ReadState.Missing || read.State == Journal.ReadState.Valid &&
				read.Snapshot.Find(plan.Action) is null or { Stage: Journal.Stage.RoleCorePrepared }) {
				if (Prepare(plan, requested: null) == null) return false;
				read = Journal.Read(binding);
			}
			if (read.State != Journal.ReadState.Valid || read.Snapshot.Find(plan.Action) is not { } entry ||
				!plan.Matches(entry))
				return false;
			if (entry.Stage == Journal.Stage.RoleCoreSettled) {
				_held = null;
				return inserted;
			}
			if (entry.Stage == Journal.Stage.RoleCoreReturned)
				return !inserted && PublishReturn();
			if (entry.Stage != Journal.Stage.RoleCorePrepared) return false;
			if (inserted) {
				var actual = ReadPair(file, plan.Owner, plan.Slot);
				if (actual.Item != null && MagicStorageCoreMark.Raw(actual.Item, plan.Owner, plan.Carrier) ||
					actual.Held == null || !MagicStorageCorePlan.Read(actual.Held).Same(plan) ||
					Journal.Commit(binding, read, plan.Record(Journal.Stage.RoleCoreSettled, actual.Proof())).State != Journal.ReadState.Valid)
					return false;
				_held = null;
				return true;
			}

			int slot = Selected(Player, plan.Slot).IsAir ? plan.Slot : Array.FindIndex(Player.inventory, 0, 50, item => item.IsAir);
			if (slot == -1 && plan.Slot >= 0 || !Selected(Player, slot).IsAir) return false;
			Item returned = ItemIO.Load(plan.Item);
			if (MagicStorageCoreMark.Mark(returned) is not { } mark || mark.Carrier != plan.Carrier) return false;
			mark.Carrier = plan.ReturnCarrier;
			Item before = Selected(Player, slot);
			RolePair staged;
			Ledger.SetCustodySlot(Player, slot, returned);
			try {
				SpellMoveCheckpoint.SavePotionRole(file);
				staged = ReadPair(file, plan.Owner, slot);
			}
			finally { Ledger.SetCustodySlot(Player, slot, before); }
			if (staged.Item == null || Digest(staged.Item) != Digest(ItemIO.Save(returned)) || staged.Held == null ||
				!MagicStorageCorePlan.Read(staged.Held).Same(plan)) return false;
			_returnAwaiting = (returned, slot);
			return Journal.Commit(binding, read, plan.Record(Journal.Stage.RoleCoreReturned, staged.Proof()))
				.State == Journal.ReadState.Valid && PublishReturn();
		}
	}

	private bool PublishReturn()
	{
		if (_returnAwaiting is not { } staged) return false;
		int slot = staged.Slot;
		if (!Selected(Player, slot).IsAir) {
			slot = Array.FindIndex(Player.inventory, 0, 50, item => item.IsAir);
			if (slot < 0) return false;
		}
		var marker = MagicStorageCoreMark.Mark(staged.Item);
		marker.Owner = marker.Carrier = Guid.Empty;
		Ledger.SetCustodySlot(Player, slot, staged.Item);
		_returnAwaiting = null;
		_held = null;
		return true;
	}
	internal static void AfterNativeLoad(PlayerFileData file)
	{
		if (Main.dedServ || file is not { IsCloudSave: false, ServerSideCharacter: false, Player: { loadStatus: 0 } player } ||
			!Path.IsPathFullyQualified(file.Path ?? ""))
			return;
		var role = player.GetModPlayer<MagicStorageCoreRole>();
		Item[] temporary = PotionRoleCustodyLoad.LoadedTemporaryItems(player);
		var items = player.inventory.Take(50).Concat(temporary.Take(1)).ToArray();
		if (role._held == null && !items.Any(item => MagicStorageCoreMark.Mark(item) is { Carrier: var id } && id != Guid.Empty))
			return;
		try {
			var owner = player.GetModPlayer<PerkCharacterIdentity>().Id;
			var binding = Journal.BindMagicCore(Journal.Scope.Role, file.Path, owner);
			var read = Journal.Read(binding);
			if (role._held is { } first && first.Owner == owner &&
				items.Count(item => MagicStorageCoreMark.Match(item, owner, first.Carrier)) == 1 &&
				(read.State != Journal.ReadState.Valid || read.Snapshot.Find(first.Action) == null)) {
				role._firstRecovery = true;
				read = RepairFirst(file, first, binding, read);
				role._firstRecovery = read.State != Journal.ReadState.Valid || read.Snapshot.Find(first.Action) == null;
			}
			if (read.State != Journal.ReadState.Valid) {
				if (role._held is { } pending && pending.Owner == owner)
					foreach (Item item in items)
						if (MagicStorageCoreMark.Match(item, owner, pending.Carrier) &&
							PotionStorageLedger.Digest(ItemIO.Save(item)) == PotionStorageLedger.Digest(pending.Item)) item.TurnToAir();
				role.WithholdUnproved(items);
				return;
			}
			var records = read.Snapshot.Entries;
			foreach (Item item in items) {
				if (MagicStorageCoreMark.Mark(item) is not { Carrier: var carrier } mark || carrier == Guid.Empty) continue;
				var bound = records.Where(row => row.Owner == mark.Owner &&
					(row.Container == carrier || row.AfterEpoch == carrier)).Take(2).ToArray();
				if (bound is not [var action]) {
					if (role._held is not { } native || native.Owner != owner || native.Carrier != carrier ||
						PotionStorageLedger.Digest(ItemIO.Save(item)) != PotionStorageLedger.Digest(native.Item))
						role._unproved.Add(ItemIO.Save(item));
					item.TurnToAir();
				}
				else if (action.Stage == Journal.Stage.RoleCoreReturned && action.AfterEpoch == carrier)
					mark.Owner = mark.Carrier = Guid.Empty;
				else {
					if (action.Stage == Journal.Stage.RoleCorePrepared && role._held == null) role._held = MagicStorageCorePlan.Read(action);
					item.TurnToAir();
				}
			}
			if (role._held is { } held && read.Snapshot.Find(held.Action) is { Stage: Journal.Stage.RoleCoreSettled or Journal.Stage.RoleCoreReturned })
				role._held = null;
		}
		catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
			role.WithholdUnproved(items);
			NoitaWorldMod.Instance.Logger.Warn("The marked Core still needs its independent character checkpoint.", error);
		}
	}

	internal static bool CanSerialize(PlayerFileData file)
	{
		var role = file.Player.GetModPlayer<MagicStorageCoreRole>();
		if (role._held is not { } plan || !role._firstRecovery && role._returnAwaiting == null) return true;
		try {
			var binding = Journal.BindMagicCore(Journal.Scope.Role, file.Path, plan.Owner);
			var result = Journal.Read(binding);
			if (role._firstRecovery) result = RepairFirst(file, plan, binding, result);
			if (result.State != Journal.ReadState.Valid || result.Snapshot.Find(plan.Action) is not { } actual ||
				!plan.Matches(actual)) return false;
			role._firstRecovery = false;
			return role._returnAwaiting == null || actual.Stage == Journal.Stage.RoleCorePrepared ||
				actual.Stage == Journal.Stage.RoleCoreReturned && role.PublishReturn();
		}
		catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) { return false; }
	}

	private static Journal.Result RepairFirst(PlayerFileData file, MagicStorageCorePlan plan, Journal.Binding binding, Journal.Result read)
	{
		if (read.State == Journal.ReadState.Valid && read.Snapshot.Find(plan.Action) != null ||
			read.State is not (Journal.ReadState.Valid or Journal.ReadState.Missing)) return read;
		var marked = ReadPair(file, plan.Owner, plan.Slot);
		if (marked.Item == null || !MagicStorageCoreMark.Raw(marked.Item, plan.Owner, plan.Carrier) ||
			Digest(marked.Item) != Digest(plan.Item) || marked.Held == null || !MagicStorageCorePlan.Read(marked.Held).Same(plan))
			return read;
		if (read.State == Journal.ReadState.Missing) read = Journal.Initialize(binding);
		return read.State == Journal.ReadState.Valid
			? Journal.Commit(binding, read, plan.Record(Journal.Stage.RoleCorePrepared, marked.Proof())) : read;
	}
	private void WithholdUnproved(IEnumerable<Item> visible)
	{
		foreach (Item item in visible) {
			if (MagicStorageCoreMark.Mark(item) is not { Carrier: var id } || id == Guid.Empty) continue;
			_unproved.Add(ItemIO.Save(item));
			item.TurnToAir();
		}
	}

	private sealed record RolePair(string Native, string Sidecar, int Slot, TagCompound Item, TagCompound Held)
	{
		internal TagCompound Proof() => new() { ["native"] = Native, ["sidecar"] = Sidecar, ["slot"] = Slot };
	}

	private static RolePair ReadPair(PlayerFileData file, Guid owner, int slot)
	{
		using var native = File.Open(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
		using var sidecar = File.Open(Path.ChangeExtension(file.Path, ".tplr"), FileMode.Open, FileAccess.Read, FileShare.Read);
		var tags = NaturalPotionDiskReader.ReadCompleteSidecar(sidecar);
		if (native.Length == 0 || NaturalPotionRoleCheckpoint.ReadIdentity(tags) != owner)
			throw new InvalidDataException("The ordinary Core save does not belong to the verified character.");
		var rows = tags.GetList<TagCompound>(slot < 0 ? "temporaryItemSlots" : "inventory")
			.Where(row => row.GetShort("slot") == Math.Max(slot, 0)).Take(2).ToArray();
		if (rows.Length > 1) throw new InvalidDataException("The actual character slot is ambiguous.");
		var role = NaturalPotionRoleCheckpoint.FindModRecord(tags, nameof(MagicStorageCoreRole), required: false);
		sidecar.Position = 0;
		return new(Convert.ToHexString(SHA256.HashData(native)), Convert.ToHexString(SHA256.HashData(sidecar)),
			slot, rows.SingleOrDefault(), role != null && role.TryGet("held", out TagCompound held) ? held : null);
	}

	private static string Digest(TagCompound item)
	{
		var copy = (TagCompound)item.Clone();
		copy.Remove("slot");
		return PotionStorageLedger.Digest(copy);
	}

	private bool TryBinding(MagicStorageCorePlan plan, out PlayerFileData file, out Journal.Binding binding)
	{
		file = Main.ActivePlayerFileData;
		binding = null;
		if (Main.netMode != NetmodeID.MultiplayerClient || Main.gameMenu || !ReferenceEquals(Player, Main.LocalPlayer) ||
			!SpellMoveCheckpoint.Available(Player) || file is not { IsCloudSave: false, ServerSideCharacter: false } ||
			!Path.IsPathFullyQualified(file.Path ?? "") || !NetworkSession.Ready ||
			NetworkSession.Identity.Key.MainWorld != plan.World || Player.GetModPlayer<PerkCharacterIdentity>().Id != plan.Owner)
			return false;
		binding = Journal.BindMagicCore(Journal.Scope.Role, file.Path, plan.Owner);
		return true;
	}
}
