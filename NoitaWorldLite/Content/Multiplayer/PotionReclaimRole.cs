using System;
using System.IO;
using System.Linq;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.IO;
using Terraria.ModLoader.IO;
using Journal = NoitaWorld.Content.Runtime.PotionCustodyJournal;
using Held = NoitaWorld.Content.Multiplayer.PotionThrowRoleEscrow.Held;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Returns the retained item using the role's native save only after a durable world cancellation.</summary>
internal static class PotionReclaimRole
{
	private const int InventorySlots = 50;
	private sealed record Projection(PlayerFileData File, Held Held, int Slot, Item Item, bool Parked);
	[ThreadStatic] private static Projection _projection;
	[ThreadStatic] private static bool _written;

	internal static Guid ReturnedEpoch(Held held) => NaturalPotionClaim.SourceEpoch(held.Action, held.Container);

	internal static Held Pending(Player player)
	{
		var live = player.GetModPlayer<PotionThrowRoleEscrow>().Current;
		if (live != null) return live;
		var parked = player.GetModPlayer<PotionRoleCustodyLoad>();
		if (!parked.HasUnprovedData || !TryBinding(player, out _, out var path))
			return null;
		var evidence = Journal.Read(path);
		if (evidence.State != Journal.ReadState.Valid) return null;
		Held[] candidates = evidence.Snapshot.Entries.Select(row =>
				PotionRoleCustodyLoad.TryReadOutbound(row, out var held) && parked.HasCanceledProjection(held) ? held : null)
			.Where(row => row != null).ToArray();
		return candidates is [var candidate] ? candidate : null;
	}

	internal static bool TryReturn(Player player, Guid action)
	{
		if (!TryBinding(player, out var file, out var path)) return false;
		lock (player) {
			try {
				var record = Journal.Read(path);
				var entry = record.State == Journal.ReadState.Valid ? record.Snapshot.Find(action) : null;
				if (!PotionRoleCustodyLoad.TryReadOutbound(entry, out var held)) return false;
				var state = player.GetModPlayer<PotionThrowRoleEscrow>();
				var parked = player.GetModPlayer<PotionRoleCustodyLoad>();
				var disk = Read(file, held);
				var matching = disk.GetList<TagCompound>("inventory").Where(row => Matches(row, held)).ToArray();
				if (matching.Length > 1 || player.inventory.Take(InventorySlots).Any(item =>
					item.ModItem is NoitaThing potion && potion.ContainerIdentity == held.Container))
					return false;
				if (matching is not [var saved] || !saved.TryGet("slot", out short priorSlot) ||
					priorSlot is < 0 or >= InventorySlots || !player.inventory[priorSlot].IsAir) {
					bool restoreParked = parked.HasCanceledProjection(held);
					if (state.ReadProvedHeld(action, out _) == null && !restoreParked) return false;
					int slot = player.inventory[held.Slot].IsAir ? held.Slot :
						Array.FindIndex(player.inventory, 0, InventorySlots, item => item.IsAir);
					if (slot < 0 || ItemIO.Load(held.Item) is not { ModItem: NoitaThing restored } item) return false;
					restored.SetOwnershipEpoch(ReturnedEpoch(held));
					try {
						_projection = new(file, held, slot, item, restoreParked);
						_written = false;
						SpellMoveCheckpoint.SavePotionRole(file);
					}
					finally { _projection = null; _written = false; }
					disk = Read(file, held);
					matching = disk.GetList<TagCompound>("inventory").Where(row => Matches(row, held)).ToArray();
				}
				if (matching is not [var actual] || !actual.TryGet("slot", out short actualSlot) ||
					actualSlot is < 0 or >= InventorySlots || !player.inventory[actualSlot].IsAir ||
					NaturalPotionRoleCheckpoint.FindModRecord(disk, nameof(PotionThrowRoleEscrow), required: false) != null ||
					ItemIO.Load(actual) is not { ModItem: NoitaThing } reclaimed ||
					Journal.Commit(path, record, entry with { Stage = Journal.Stage.RoleReclaimed, Active = null }).State != Journal.ReadState.Valid)
					return false;
				parked.ClearCanceledProjection(held);
				state.ClearSettledOnLoad();
				player.inventory[actualSlot] = reclaimed;
				if (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient)
					NetMessage.SendData(Terraria.ID.MessageID.SyncEquipment, -1, -1, null, player.whoAmI, actualSlot);
				return true;
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				NoitaWorldMod.Instance.Logger.Warn("Could not prove the canceled potion's native return.", error);
				return false;
			}
		}
	}

	internal static void Project(PlayerFileData file, TagCompound tags)
	{
		if (_projection is not { } write || !ReferenceEquals(file, write.File)) return;
		var target = file.Player;
		var inventory = tags.GetList<TagCompound>("inventory").ToList();
		if (_written || NaturalPotionRoleCheckpoint.ReadIdentity(tags) != write.Held.Owner ||
			!target.inventory[write.Slot].IsAir || inventory.Any(row => row.GetShort("slot") == write.Slot ||
				Id(row, "containerIdentity") == write.Held.Container))
			throw new InvalidDataException("The role changed before capturing the returned potion.");
		_written = true;
		var modData = tags.GetList<TagCompound>("modData").ToList();
		if (write.Parked)
			PotionRoleCustodyLoad.RemoveCanceledProjection(tags, write.Held);
		else {
			var escrow = NaturalPotionRoleCheckpoint.FindModRecord(tags, nameof(PotionThrowRoleEscrow), required: true);
			var saved = Held.Read(escrow.GetCompound("heldPotion"));
			if (!PotionThrowWorldEscrow.SameReceipt(write.Held, saved))
				throw new InvalidDataException("The native role does not hold the exact canceled outgoing action.");
			modData.RemoveAll(row => row.GetString("mod") == NaturalPotionPayload.ModName &&
				row.GetString("name") == nameof(PotionThrowRoleEscrow));
			tags["modData"] = modData;
		}
		var projected = ItemIO.Save(write.Item);
		projected["slot"] = (short)write.Slot;
		inventory.Add(projected);
		tags["inventory"] = inventory;
	}

	internal static bool Matches(TagCompound row, Held held) =>
		Id(row, "containerIdentity") == held.Container && Id(row, "ownershipEpoch") == ReturnedEpoch(held) &&
		NaturalPotionPayload.ItemDigest(row) == held.Payload;

	private static Guid Id(TagCompound item, string field) =>
		Guid.TryParseExact(item.GetCompound("data").GetString(field), "N", out var value) ? value : Guid.Empty;

	private static TagCompound Read(PlayerFileData file, Held held)
	{
		using var stream = new MemoryStream(File.ReadAllBytes(Path.ChangeExtension(file.Path, ".tplr")), writable: false);
		var tags = NaturalPotionDiskReader.ReadCompleteSidecar(stream);
		if (NaturalPotionRoleCheckpoint.ReadIdentity(tags) != held.Owner)
			throw new InvalidDataException("The actual return belongs to another native role.");
		return tags;
	}

	private static bool TryBinding(Player player, out PlayerFileData file, out Journal.Binding path)
	{
		file = Main.ActivePlayerFileData;
		path = null;
		if (!Program.IsMainThread || Main.dedServ || Main.gameMenu || !ReferenceEquals(player, Main.LocalPlayer) ||
			!SpellMoveCheckpoint.Available(player) || file is not { IsCloudSave: false, ServerSideCharacter: false } ||
			!Path.IsPathFullyQualified(file.Path ?? ""))
			return false;
		var owner = player.GetModPlayer<PerkCharacterIdentity>().Id;
		if (owner == Guid.Empty) return false;
		path = PotionIncomingRole.RoleBinding(file, owner);
		return true;
	}
}
