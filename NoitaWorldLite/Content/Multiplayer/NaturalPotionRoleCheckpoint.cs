#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.IO;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Claim = NoitaWorld.Content.World.NaturalPotionDiskReader.Claim;
using Stage = NoitaWorld.Content.World.NaturalPotionDiskReader.Stage;

namespace NoitaWorld.Content.Multiplayer;

internal static class NaturalPotionRoleCheckpoint
{
	internal enum State { Unavailable, Missing, ProvedOld, ProvedNew, AlreadyCommitted, Unknown }
	internal readonly record struct Result(State State, string Detail, string? SidecarSha256 = null)
	{
		internal bool CanAcknowledge => State is NaturalPotionRoleCheckpoint.State.ProvedNew or NaturalPotionRoleCheckpoint.State.AlreadyCommitted;
	}

	private sealed record Projection(PlayerFileData File, Player Target, string Path, int Slot, Item Item, Claim Claim, string BeforeSha);
	private sealed record RoleFile(string Sha, TagCompound Tags, List<Claim> Receipts);
	// Key by the actual role file, not Player object identity. Reselecting the same path does not bypass an unresolved attempt.
	private static readonly Dictionary<string, Projection> UnknownSaves = new(StringComparer.OrdinalIgnoreCase);
	private static readonly object Sync = new();
	[ThreadStatic] private static Projection? _writing;
	[ThreadStatic] private static bool _serializeEntered;
	private const int OrdinarySlots = 50;

	internal static Result Publish(Player player, Claim claim)
	{
		if (claim.Stage != Stage.Paid || !TryFile(player, claim, out var file, out _))
			return new(State.Unavailable, "The current native role has no verified world publication.");
		if (player.GetModPlayer<PotionRoleCustodyLoad>().TryFinishPublication(file, claim, out Result recovered))
			return recovered;
		var incoming = player.GetModPlayer<PotionIncomingRole>();
		if (!incoming.Prove(claim))
			return new(State.Unknown, "The active role native and independent archives do not prove the same staged potion.");
		if (incoming.Current is not { } staged) {
			var published = ReadReceipt(player, claim);
			return published.CanAcknowledge && PotionIncomingRole.ConfirmsPublished(file, claim)
				? published : new(State.Unknown, "The role does not prove an already published potion.");
		}
		int slot = player.inventory[staged.PreferredSlot].IsAir ? staged.PreferredSlot :
			Array.FindIndex(player.inventory, 0, OrdinarySlots, item => item.IsAir);
		if (slot < 0) return new(State.Unavailable, "No ordinary slot is available for the staged potion.");
		return Commit(player, slot, ItemIO.Load(staged.Item), claim);
	}

	internal static Result Commit(Player player, int slot, Item item, Claim claim)
	{
		if (!TryFile(player, claim, out PlayerFileData file, out string path) || claim.Stage != Stage.Paid ||
			slot < 0 || slot >= OrdinarySlots || slot >= player.inventory.Length)
			return new(State.Unavailable, "Current local role, claim stage or ordinary inventory slot is unavailable");

		lock (player) {
			if (Pending(path) is { } pending) {
				Result previous = Resolve(player, pending);
				if (previous.State is State.Unknown || previous.CanAcknowledge && SameReceipt(pending.Claim, claim))
					return previous;
			}

			try {
				RoleFile before = ReadFile(path, claim.Owner);
				Result prior = CompareReceipt(before, claim);
				if (prior.State != State.Missing)
					return prior.CanAcknowledge && !PotionIncomingRole.ConfirmsPublished(file, claim)
						? new(State.Unknown, "An original receipt has no verified published stage.", before.Sha) : prior;
				if (!player.inventory[slot].IsAir || NetworkSpellMoves.Busy ||
					player.inventory.Any(row => row.ModItem is NoitaThing same && same.ContainerIdentity == claim.ContainerKey) ||
					item.ModItem is not NoitaThing incoming || incoming.ContainerIdentity != claim.ContainerKey || incoming.OwnershipEpoch != claim.PublicationEpoch ||
					!string.Equals(NaturalPotionHandoff.PayloadDigest(item), claim.Payload, StringComparison.Ordinal))
					return new(State.Unavailable, "The intended ordinary slot is no longer free or the proposed item payload differs");

				// A decoded copy isolates the draft from later edits of the packet's Item or its per-material dictionary.
				Item savedItem = ItemIO.Load(ItemIO.Save(item));
				if (savedItem.ModItem is not NoitaThing restored || restored.ContainerIdentity != claim.ContainerKey || restored.OwnershipEpoch != claim.PublicationEpoch ||
					!string.Equals(NaturalPotionHandoff.PayloadDigest(savedItem), claim.Payload, StringComparison.Ordinal))
					return new(State.Unavailable, "The incoming bottle does not preserve the exact payload through ItemIO");
				var attempt = new Projection(file, player, path, slot, savedItem, claim, before.Sha);
				Remember(attempt);

				try {
					_writing = attempt;
					_serializeEntered = false;
					SpellMoveCheckpoint.SavePotionRole(file);
				}
				catch (Exception ex) when (DiskFailure(ex)) {
					// The file may already have changed even when a later part of the host save threw.
					NoitaWorldMod.Instance.Logger.Warn("The natural potion role checkpoint did not return cleanly.", ex);
				}
				finally {
					_writing = null;
					_serializeEntered = false;
				}
				return Resolve(player, attempt);
			}
			catch (Exception ex) when (DiskFailure(ex)) {
				return new(State.Unknown, $"{ex.GetType().Name}: {ex.Message}");
			}
		}
	}

	internal static Result ReadReceipt(Player player, Claim claim)
	{
		if (!TryFile(player, claim, out _, out string path))
			return new(State.Unavailable, "Current local role is unavailable");
		lock (player) {
			if (Pending(path) is { } pending) {
				Result resolved = Resolve(player, pending);
				if (resolved.State == State.Unknown || resolved.CanAcknowledge && SameReceipt(pending.Claim, claim))
					return resolved;
			}
			try {
				return CompareReceipt(ReadFile(path, claim.Owner), claim);
			}
			catch (Exception ex) when (DiskFailure(ex)) {
				return new(State.Unknown, $"{ex.GetType().Name}: {ex.Message}");
			}
		}
	}

	private static Result Resolve(Player player, Projection attempt)
	{
		try {
			if (!TryFile(player, attempt.Claim, out _, out string activePath) ||
				!string.Equals(activePath, attempt.Path, StringComparison.OrdinalIgnoreCase))
				return new(State.Unknown, "The active role changed while its receipt was being checked");
			RoleFile current = ReadFile(attempt.Path, attempt.Claim.Owner);
			Result receipt = CompareReceipt(current, attempt.Claim);
			if (receipt.CanAcknowledge) {
				var active = player.GetModPlayer<NaturalPotionRoleReceipt>();
				var slots = current.Tags.GetList<TagCompound>("inventory").Where(row => row.GetShort("slot") == attempt.Slot).ToList();
				if (slots is not [var row] || NaturalPotionPayload.ItemDigest(row) != attempt.Claim.Payload ||
				ItemIO.Load(row) is not { ModItem: NoitaThing bottle } restored || bottle.ContainerIdentity != attempt.Claim.ContainerKey ||
					bottle.OwnershipEpoch != attempt.Claim.PublicationEpoch ||
					NaturalPotionHandoff.PayloadDigest(restored) != attempt.Claim.Payload ||
					FindModRecord(current.Tags, nameof(PotionIncomingRole), required: false) != null ||
					!PotionIncomingRole.RecordPublished(attempt.File, attempt.Claim))
					return new(State.Unknown, "The actual native slot or independent publication could not be proved", current.Sha);
				// The same file reselected after a crash can already own this one item and receipt.
				if (!ReferenceEquals(player, attempt.Target) && active.Has(attempt.Claim)) {
					Forget(attempt);
					return receipt;
				}
				if (!player.inventory[attempt.Slot].IsAir || !active.TryRemember(attempt.Claim))
					return new(State.Unknown, "Durable receipt exists but the exact projected bottle cannot safely be published", current.Sha);
				player.GetModPlayer<PotionIncomingRole>().Complete(attempt.Claim);
				player.GetModPlayer<PotionThrowRoleEscrow>().ConfirmRePickup(attempt.Claim);
				player.inventory[attempt.Slot] = restored;
				Forget(attempt);
				return new(State.ProvedNew, "The actual role sidecar contains one exact item and its receipt", current.Sha);
			}

			if (receipt.State == State.Missing && current.Sha == attempt.BeforeSha) {
				Forget(attempt);
				return new(State.ProvedOld, "The actual role sidecar still matches the verified predecessor", current.Sha);
			}
			return new(State.Unknown, "The current role sidecar does not prove the projected pair or the previous state", current.Sha);
		}
		catch (Exception ex) when (DiskFailure(ex)) {
			return new(State.Unknown, $"{ex.GetType().Name}: {ex.Message}");
		}
	}

	private static Result CompareReceipt(RoleFile file, Claim claim)
	{
		foreach (Claim saved in file.Receipts)
			if (saved.Id == claim.Id || saved.World == claim.World && saved.Source == claim.Source)
				return SameReceipt(saved, claim) ?
					new(State.AlreadyCommitted, "The actual active role receipt matches this delivery", file.Sha) :
					new(State.Unknown, "The actual role sidecar contains a conflicting source or transaction", file.Sha);
		return new(State.Missing, "No matching positive receipt in the readable current role sidecar", file.Sha);
	}

	internal static bool TryFile(Player player, Claim claim, out PlayerFileData file, out string path)
	{
		file = null!;
		path = "";
		if (!Program.IsMainThread || Main.dedServ || Main.gameMenu || !ReferenceEquals(Main.LocalPlayer, player) ||
			!SpellMoveCheckpoint.Available(player) || Main.ActivePlayerFileData is not { IsCloudSave: false } actual ||
			!Valid(claim) || player.GetModPlayer<PerkCharacterIdentity>().Id != claim.Owner)
			return false;
		file = actual;
		path = Sidecar(file) ?? "";
		return path.Length > 0 && File.Exists(file.Path);
	}

	private static string? Sidecar(PlayerFileData file) => !file.IsCloudSave && !string.IsNullOrWhiteSpace(file.Path) &&
		Path.IsPathFullyQualified(file.Path) && string.Equals(Path.GetExtension(file.Path), ".plr", StringComparison.OrdinalIgnoreCase) ?
		Path.ChangeExtension(Path.GetFullPath(file.Path), ".tplr") : null;

	internal static bool CanSerialize(PlayerFileData file)
	{
		if (Sidecar(file) is not { } path || Pending(path) is not { } pending)
			return true;
		if (!ReferenceEquals(pending, _writing) || !ReferenceEquals(pending.File, file) || _serializeEntered)
			return false;
		_serializeEntered = true;
		return true;
	}

	internal static void Project(PlayerFileData file, TagCompound tags)
	{
		if (_writing is not { } pending || !ReferenceEquals(pending.File, file))
			return;
		if (!file.Player.inventory[pending.Slot].IsAir || ReadIdentity(tags) != pending.Claim.Owner)
			throw new InvalidDataException("Potion checkpoint selected another character or the ordinary slot changed");
		var items = tags.GetList<TagCompound>("inventory").ToList();
		if (items.Any(tag => tag.GetShort("slot") == pending.Slot))
			throw new InvalidDataException("The intended ordinary slot already occurs in the host item snapshot");

		var modData = tags.GetList<TagCompound>("modData").ToList();
		var existing = FindModRecord(tags, nameof(NaturalPotionRoleReceipt), required: false);
		var receipts = NaturalPotionRoleReceipt.ReadTable(existing);
		if (receipts.Any(claim => claim.Id == pending.Claim.Id ||
			claim.World == pending.Claim.World && claim.Source == pending.Claim.Source))
			throw new InvalidDataException("The host snapshot already includes the natural potion source or transaction");
		receipts.Add(pending.Claim);
		modData.RemoveAll(entry => IsModRecord(entry, nameof(NaturalPotionRoleReceipt)));
		modData.Add(new TagCompound {
			["mod"] = NoitaWorldMod.Instance.Name, ["name"] = nameof(NaturalPotionRoleReceipt),
			["data"] = NaturalPotionRoleReceipt.WriteTable(receipts)
		});
		var item = ItemIO.Save(pending.Item);
		item["slot"] = (short)pending.Slot;
		items.Add(item);
		tags["inventory"] = items;
		tags["modData"] = modData;
		PotionIncomingRole.RemoveFromPublication(tags, pending.Claim);
		PotionThrowRoleEscrow.ProjectRePickup(file, tags, pending.Claim);
	}

	private static RoleFile ReadFile(string path, Guid expectedOwner)
	{
		byte[] data = File.ReadAllBytes(path);
		using var stream = new MemoryStream(data, writable: false);
		TagCompound tags = NaturalPotionDiskReader.ReadCompleteSidecar(stream);
		if (ReadIdentity(tags) != expectedOwner)
			throw new InvalidDataException("The actual active character sidecar belongs to a different role");
		var receipts = NaturalPotionRoleReceipt.ReadTable(FindModRecord(tags, nameof(NaturalPotionRoleReceipt), required: false));
		if (receipts.Any(receipt => receipt.Owner != expectedOwner))
			throw new InvalidDataException("The actual role sidecar contains a receipt for another character");
		return new(Convert.ToHexString(SHA256.HashData(data)), tags, receipts);
	}

	internal static Guid ReadIdentity(TagCompound tags) =>
		Guid.TryParse(FindModRecord(tags, nameof(PerkCharacterIdentity), required: true)?.GetString("id"), out Guid id) &&
		id != Guid.Empty ? id : throw new InvalidDataException("No valid character identity in the host snapshot");

	internal static TagCompound? FindModRecord(TagCompound tags, string name, bool required)
	{
		var matches = tags.GetList<TagCompound>("modData").Where(entry => IsModRecord(entry, name)).ToList();
		if (!required && matches.Count == 0)
			return null;
		if (matches is not [var record] || record.ContainsKey("error") || !record.TryGet("data", out TagCompound data))
			throw new InvalidDataException($"The host snapshot has a missing, failed or duplicated {name} row");
		return data;
	}

	private static bool IsModRecord(TagCompound tag, string name) =>
		tag.GetString("mod") == NaturalPotionPayload.ModName && tag.GetString("name") == name;

	private static Projection? Pending(string path)
	{
		lock (Sync) return UnknownSaves.GetValueOrDefault(path);
	}

	private static void Remember(Projection attempt)
	{
		lock (Sync) UnknownSaves.Add(attempt.Path, attempt);
	}

	private static void Forget(Projection attempt)
	{
		lock (Sync)
			if (ReferenceEquals(UnknownSaves.GetValueOrDefault(attempt.Path), attempt))
				UnknownSaves.Remove(attempt.Path);
	}

	internal static bool Valid(Claim claim) =>
		claim.World != Guid.Empty && claim.Source != Guid.Empty && claim.Owner != Guid.Empty && claim.Id != Guid.Empty && claim.Container != claim.Source &&
		claim.BeforeEpoch == NaturalPotionClaim.SourceEpoch(claim.Source, claim.Container) &&
		claim.Payload is { Length: 64 } && claim.Payload.All(Uri.IsHexDigit) && claim.Payload == claim.Payload.ToUpperInvariant();

	internal static bool SameReceipt(Claim left, Claim right) =>
		left.World == right.World && left.Source == right.Source && left.Owner == right.Owner &&
		left.Id == right.Id && left.Payload == right.Payload && left.Container == right.Container && left.BeforeEpoch == right.BeforeEpoch;

	internal static bool DiskFailure(Exception ex) =>
		ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or
			IndexOutOfRangeException or FormatException or OverflowException or NotSupportedException or System.Security.SecurityException;
}

/// <summary>Positive portable evidence that one natural potion was written to this character with its inventory.</summary>
public sealed class NaturalPotionRoleReceipt : ModPlayer
{
	private List<Claim> _receipts = new();
	private TagCompound? _unreadable;

	internal bool Has(Claim claim) => _unreadable == null && _receipts.Any(r => NaturalPotionRoleCheckpoint.SameReceipt(r, claim));

	internal bool TryRemember(Claim claim)
	{
		if (_unreadable != null || _receipts.Any(old => old.Id == claim.Id || old.World == claim.World && old.Source == claim.Source))
			return false;
		_receipts.Add(claim);
		return true;
	}

	public override void SaveData(TagCompound tag)
	{
		foreach (var pair in _unreadable ?? WriteTable(_receipts))
			tag[pair.Key] = pair.Value;
	}

	public override void LoadData(TagCompound tag)
	{
		_receipts.Clear();
		_unreadable = null;
		try {
			_receipts = ReadTable(tag);
		}
		catch (Exception ex) when (NaturalPotionRoleCheckpoint.DiskFailure(ex)) {
			// Preserve an unreadable historical row in ordinary saves without invoking host backup recovery.
			_unreadable = tag;
		}
	}

	internal static TagCompound WriteTable(List<Claim> receipts)
	{
		var tag = new TagCompound();
		if (receipts.Count > 0)
			tag["receipts"] = receipts.Select(claim => {
				var row = new TagCompound {
					["world"] = claim.World.ToString("N"), ["source"] = claim.Source.ToString("N"),
					["owner"] = claim.Owner.ToString("N"), ["id"] = claim.Id.ToString("N"), ["payload"] = claim.Payload,
					["beforeEpoch"] = claim.BeforeEpoch.ToString("N")
				};
				if (claim.Container != Guid.Empty) row["container"] = claim.Container.ToString("N");
				return row;
			}).ToList();
		return tag;
	}

	internal static List<Claim> ReadTable(TagCompound? tag)
	{
		var read = new List<Claim>();
		if (tag == null || tag.Count == 0)
			return read;
		if (!tag.TryGet("receipts", out List<TagCompound> records))
			throw new InvalidDataException("The natural potion receipt table is unreadable");
		var sources = new HashSet<(Guid World, Guid Source)>();
		var transactions = new HashSet<Guid>();
		foreach (TagCompound row in records) {
			if (!Guid.TryParse(row.GetString("world"), out Guid world) ||
				!Guid.TryParse(row.GetString("source"), out Guid source) ||
				!Guid.TryParse(row.GetString("owner"), out Guid owner) ||
				!Guid.TryParse(row.GetString("id"), out Guid id) ||
				!Guid.TryParseExact(row.GetString("beforeEpoch"), "N", out Guid beforeEpoch))
				throw new InvalidDataException("The natural potion receipt contains a malformed identity");
			Claim claim = new(world, source, owner, id, Stage.MayDeliver, row.GetString("payload"), NaturalPotionClaim.ReadContainer(row, source), beforeEpoch);
			if (!NaturalPotionRoleCheckpoint.Valid(claim) || !sources.Add((world, source)) || !transactions.Add(id))
				throw new InvalidDataException("The natural potion receipt contains an invalid payload or duplicate identity");
			read.Add(claim);
		}
		return read;
	}
}
