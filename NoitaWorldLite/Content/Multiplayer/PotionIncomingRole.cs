using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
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

/// <summary>The role owns a received potion in a non-interactive slot until the world settles its delivery.</summary>
public sealed class PotionIncomingRole : ModPlayer
{
	internal sealed record Held(Claim Claim, int PreferredSlot, TagCompound Item)
	{
		internal TagCompound Save()
		{
			var saved = NaturalPotionRoleReceipt.WriteTable([Claim]);
			saved["slot"] = PreferredSlot;
			saved["item"] = Item;
			return saved;
		}

		internal static Held Read(TagCompound tag)
		{
			if (NaturalPotionRoleReceipt.ReadTable(tag) is not [var claim] ||
				!tag.TryGet("slot", out int slot) || slot is < 0 or >= OrdinarySlots ||
				!tag.TryGet("item", out TagCompound item) || !Matches(ItemIO.Load(item), claim))
				throw new InvalidDataException("The staged role potion does not match its native delivery receipt.");
			return new(claim, slot, item);
		}
	}

	private sealed record NativeStage(string Hash, Held Incoming, List<Claim> Published);
	private sealed record Preparation(PlayerFileData File, string Sidecar, string Before, Held Incoming);
	private const int OrdinarySlots = 50;
	private static readonly object FencesGate = new();
	private static readonly Dictionary<string, Preparation> Fences =
		new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
	[ThreadStatic] private static Preparation _saving;
	[ThreadStatic] private static bool _serializationEntered;

	private Held _incoming;
	private TagCompound _unreadable;
	internal Held Current => _incoming;
	internal Held Awaiting => _incoming ?? Player.GetModPlayer<PotionRoleCustodyLoad>().PendingPublication;
	internal bool Occupied => _incoming != null || _unreadable != null;

	public override void SaveData(TagCompound tag)
	{
		var saved = _unreadable ?? _incoming?.Save();
		if (saved == null) return;
		foreach (var pair in saved) tag[pair.Key] = pair.Value;
	}

	public override void LoadData(TagCompound tag)
	{
		_incoming = null;
		_unreadable = null;
		if (tag.Count == 0) return;
		try { _incoming = Held.Read(tag); }
		catch (Exception ex) when (NaturalPotionRoleCheckpoint.DiskFailure(ex)) { _unreadable = tag; }
	}

	internal bool Stage(Claim claim, Item item, int preferredSlot)
	{
		var player = Player;
		if (!NaturalPotionRoleCheckpoint.TryFile(player, claim, out var file, out var path) ||
			claim.Stage != NaturalPotionDiskReader.Stage.MayDeliver || preferredSlot is < 0 or >= OrdinarySlots ||
			!Matches(item, claim) || _unreadable != null)
			return false;

		lock (player) {
			try {
				var known = ReadNativeStage(path, claim.Owner);
				if (known.Published.Any(receipt => NaturalPotionRoleCheckpoint.SameReceipt(receipt, claim)))
					return ConfirmsPublished(file, claim);
				if (known.Incoming != null)
					return ConfirmStage(file, known.Incoming, claim);
				if (_incoming != null || player.inventory.Any(i =>
					i.ModItem is NoitaThing thing && thing.ContainerIdentity == claim.ContainerKey))
					return false;

				var binding = RoleBinding(file, claim.Owner);
				var journal = Journal.Read(binding);
				if (journal.State == Journal.ReadState.Missing && CanInitialize(player, known))
					journal = Journal.Initialize(binding);
				if (journal.State != Journal.ReadState.Valid || journal.Snapshot.Find(claim.Id) != null)
					return false;

				var existing = Pending(path);
				if (existing != null) {
					if (!NaturalPotionRoleCheckpoint.SameReceipt(existing.Incoming.Claim, claim) || existing.Before != known.Hash)
						return false;
					Forget(existing);
				}

				var incoming = new Held(claim, preferredSlot, ItemIO.Save(item));
				var write = new Preparation(file, path, known.Hash, incoming);
				lock (FencesGate) Fences.Add(path, write);

				try {
					_saving = write;
					_serializationEntered = false;
					SpellMoveCheckpoint.SavePotionRole(file);
				}
				catch (Exception ex) when (NaturalPotionRoleCheckpoint.DiskFailure(ex)) {
					NoitaWorldMod.Instance.Logger.Warn("Could not prove the native potion staging write.", ex);
				}
				finally {
					_saving = null;
					_serializationEntered = false;
				}

				var actual = ReadNativeStage(path, claim.Owner);
				if (actual.Incoming == null && actual.Hash == known.Hash) {
					Forget(write);
					return false;
				}
				return ConfirmStage(file, actual.Incoming, claim);
			}
			catch (Exception ex) when (NaturalPotionRoleCheckpoint.DiskFailure(ex)) {
				return false;
			}
		}
	}

	internal bool Prove(Claim claim)
	{
		if (!NaturalPotionRoleCheckpoint.TryFile(Player, claim, out var file, out var path) || _unreadable != null)
			return false;
		lock (Player) {
			try {
				var known = ReadNativeStage(path, claim.Owner);
				return known.Published.Any(receipt => NaturalPotionRoleCheckpoint.SameReceipt(receipt, claim))
					? ConfirmsPublished(file, claim) || Player.GetModPlayer<PotionRoleCustodyLoad>().ProveAwaitingPublication(file, claim)
					: ConfirmStage(file, known.Incoming, claim);
			}
			catch (Exception ex) when (NaturalPotionRoleCheckpoint.DiskFailure(ex)) {
				return false;
			}
		}
	}

	private bool ConfirmStage(PlayerFileData file, Held actual, Claim expected)
	{
		if (actual == null || !NaturalPotionRoleCheckpoint.SameReceipt(actual.Claim, expected) ||
			!ReferenceEquals(file.Player, Player) ||
			Player.inventory.Any(item => item.ModItem is NoitaThing thing && thing.ContainerIdentity == expected.ContainerKey))
			return false;
		var binding = RoleBinding(file, expected.Owner);
		var journal = Journal.Read(binding);
		var entry = Entry(actual, Journal.Stage.RoleIncomingStaged);
		if (journal.State != Journal.ReadState.Valid || Journal.Commit(binding, journal, entry).State != Journal.ReadState.Valid)
			return false;

		_incoming = actual;
		if (Pending(Sidecar(file)) is { } pending && NaturalPotionRoleCheckpoint.SameReceipt(pending.Incoming.Claim, expected))
			Forget(pending);
		return true;
	}

	internal static bool ConfirmsPublished(PlayerFileData file, Claim claim)
	{
		var existing = Journal.Read(RoleBinding(file, claim.Owner));
		return existing.State == Journal.ReadState.Valid && existing.Snapshot.Find(claim.Id) is { Stage: Journal.Stage.RolePublished } entry &&
			Journal.SameTransaction(entry, Entry(claim, Journal.Stage.RolePublished, null));
	}

	internal static bool RecordPublished(PlayerFileData file, Claim claim)
	{
		var binding = RoleBinding(file, claim.Owner);
		var journal = Journal.Read(binding);
		return journal.State == Journal.ReadState.Valid &&
			Journal.Commit(binding, journal, Entry(claim, Journal.Stage.RolePublished, null)).State == Journal.ReadState.Valid;
	}

	internal bool Complete(Claim claim)
	{
		if (_incoming == null || !NaturalPotionRoleCheckpoint.SameReceipt(_incoming.Claim, claim)) return false;
		_incoming = null;
		return true;
	}

	internal static bool CanSerialize(PlayerFileData file)
	{
		if (Sidecar(file) is not { } path || Pending(path) is not { } write)
			return true;
		if (!ReferenceEquals(write, _saving) || !ReferenceEquals(write.File, file) || _serializationEntered)
			return false;
		_serializationEntered = true;
		return true;
	}

	internal static void Project(PlayerFileData file, TagCompound tags)
	{
		if (_saving is not { } pending || !ReferenceEquals(file, pending.File)) return;
		if (NaturalPotionRoleCheckpoint.ReadIdentity(tags) != pending.Incoming.Claim.Owner ||
			NaturalPotionRoleCheckpoint.FindModRecord(tags, nameof(PotionIncomingRole), required: false) != null)
			throw new InvalidDataException("The staging capture found another player or an existing incoming potion.");
		var mods = tags.GetList<TagCompound>("modData").ToList();
		mods.Add(new TagCompound {
			["mod"] = NaturalPotionPayload.ModName, ["name"] = nameof(PotionIncomingRole), ["data"] = pending.Incoming.Save(),
		});
		tags["modData"] = mods;
	}

	internal static void RemoveFromPublication(TagCompound tags, Claim claim)
	{
		var raw = NaturalPotionRoleCheckpoint.FindModRecord(tags, nameof(PotionIncomingRole), required: true);
		var staged = Held.Read(raw);
		if (!NaturalPotionRoleCheckpoint.SameReceipt(staged.Claim, claim))
			throw new InvalidDataException("The publication capture references a different staged potion.");
		tags["modData"] = tags.GetList<TagCompound>("modData").Where(row =>
			row.GetString("mod") != NaturalPotionPayload.ModName || row.GetString("name") != nameof(PotionIncomingRole)).ToList();
	}

	private static NativeStage ReadNativeStage(string path, Guid owner)
	{
		var bytes = File.ReadAllBytes(path);
		using var input = new MemoryStream(bytes, writable: false);
		var tags = NaturalPotionDiskReader.ReadCompleteSidecar(input);
		if (NaturalPotionRoleCheckpoint.ReadIdentity(tags) != owner)
			throw new InvalidDataException("The current native potion staging file belongs to another role.");
		var incoming = NaturalPotionRoleCheckpoint.FindModRecord(tags, nameof(PotionIncomingRole), required: false);
		var published = NaturalPotionRoleReceipt.ReadTable(
			NaturalPotionRoleCheckpoint.FindModRecord(tags, nameof(NaturalPotionRoleReceipt), required: false));
		return new(Convert.ToHexString(SHA256.HashData(bytes)), incoming == null ? null : Held.Read(incoming), published);
	}

	private static bool CanInitialize(Player player, NativeStage state) =>
		state.Incoming == null && state.Published.Count == 0 && !player.GetModPlayer<PotionThrowRoleEscrow>().HasNativeCustody &&
		!player.GetModPlayer<PotionRoleCustodyLoad>().HasUnprovedData &&
		player.inventory.All(item => item.ModItem is not NoitaThing bottle || bottle.ContainerIdentity == Guid.Empty);

	private static bool Matches(Item item, Claim claim) => item?.ModItem is NoitaThing { IsPotion: true } bottle &&
		bottle.ContainerIdentity == claim.ContainerKey && bottle.OwnershipEpoch == claim.PublicationEpoch &&
		NaturalPotionHandoff.PayloadDigest(item) == claim.Payload;

	internal static Journal.Binding RoleBinding(PlayerFileData file, Guid owner) =>
		Journal.Bind(Journal.Scope.Role, file.Path, owner);

	private static Journal.Entry Entry(Held held, Journal.Stage stage) => Entry(held.Claim, stage, held.Save());
	private static Journal.Entry Entry(Claim claim, Journal.Stage stage, TagCompound active) =>
		new(claim.Id, claim.World, claim.Owner, claim.ContainerKey, claim.BeforeEpoch, claim.PublicationEpoch,
			stage, claim.Payload, active);

	private static string Sidecar(PlayerFileData file) => !file.IsCloudSave && Path.IsPathFullyQualified(file.Path ?? "")
		? Path.ChangeExtension(Path.GetFullPath(file.Path), ".tplr") : null;

	private static Preparation Pending(string path)
	{
		if (path == null) return null;
		lock (FencesGate) return Fences.GetValueOrDefault(path);
	}

	private static void Forget(Preparation write)
	{
		lock (FencesGate)
			if (ReferenceEquals(Fences.GetValueOrDefault(write.Sidecar), write)) Fences.Remove(write.Sidecar);
	}
}
