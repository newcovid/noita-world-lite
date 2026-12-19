using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Journal = NoitaWorld.Content.Runtime.PotionCustodyJournal;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>A local potion reserved for transfer. The real role save owns its item and exclusive slot change.</summary>
public sealed class PotionThrowRoleEscrow : ModPlayer
{
	internal sealed record Held(Guid World, Guid Owner, Guid Action, Guid Container, Guid Epoch, int Slot, string Payload, TagCompound Item)
	{
		internal TagCompound Save() => new() {
			["world"] = World.ToString("N"), ["owner"] = Owner.ToString("N"), ["action"] = Action.ToString("N"),
			["container"] = Container.ToString("N"), ["epoch"] = Epoch.ToString("N"), ["slot"] = Slot,
			["payload"] = Payload, ["item"] = Item
		};

		internal static Held Read(TagCompound tag)
		{
			var record = new Held(ReadGuid(tag, "world"), ReadGuid(tag, "owner"), ReadGuid(tag, "action"),
				ReadGuid(tag, "container"), ReadGuid(tag, "epoch"), tag.GetInt("slot"), tag.GetString("payload"), tag.GetCompound("item"));
			if (record.Slot is < 0 or >= 10 || !Matches(ItemIO.Load(record.Item), record.Container, record.Epoch, record.Payload))
				throw new InvalidDataException("The role's held potion does not preserve the original finite inventory.");
			return record;
		}
	}

	internal enum State { Rejected, ProvedOld, ProvedHeld, Unknown }
	internal readonly record struct Result(State Status, Held Receipt, string FileHash);
	private sealed record SlotWrite(PlayerFileData File, Item Original, Held Held, string Before);
	private sealed record RoleFile(string Hash, TagCompound Tags);

	private const string EscrowTag = "heldPotion";
	[ThreadStatic] private static SlotWrite _writing;
	[ThreadStatic] private static bool _serializationEntered;
	private Held _held;
	private SlotWrite _unconfirmed;
	private TagCompound _unreadable;
	private bool _hiddenOnLoad, _needsRestoredNativeWrite;

	internal Held Current => _hiddenOnLoad ? null : _held;
	internal Held LoadedHold => _held;
	internal bool HasNativeCustody => _held != null || _unreadable != null;

	internal void HideLoadedCustody()
	{
		_hiddenOnLoad = true;
		_needsRestoredNativeWrite = false;
	}

	internal void AdoptLoadedCustody(Held held, bool needsNativeWrite)
	{
		if (_unreadable != null) return;
		_held = held;
		_hiddenOnLoad = false;
		_needsRestoredNativeWrite = needsNativeWrite;
	}

	internal void ClearSettledOnLoad()
	{
		_held = null;
		_needsRestoredNativeWrite = false;
	}

	public override void SaveData(TagCompound tag)
	{
		if (_unreadable != null) {
			foreach (var pair in _unreadable) tag[pair.Key] = pair.Value;
		}
		else if (_held is { } held)
			tag[EscrowTag] = held.Save();
	}

	public override void LoadData(TagCompound tag)
	{
		_held = null;
		_unconfirmed = null;
		_unreadable = null;
		_hiddenOnLoad = false;
		_needsRestoredNativeWrite = false;
		if (tag.Count == 0) return;
		try { _held = tag.ContainsKey(EscrowTag) ? Held.Read(tag.GetCompound(EscrowTag)) : null; }
		catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) { _unreadable = tag; }
	}

	internal Result Hold(int slot, Item source, Guid world, Guid action)
	{
		var player = Player;
		if (!Available(player, out var file) || world == Guid.Empty || action == Guid.Empty || slot is < 0 or >= 10 ||
			!ReferenceEquals(player.inventory[slot], source) || source.ModItem is not NoitaThing { IsPotion: true } bottle ||
			(bottle.ContainerIdentity == Guid.Empty || bottle.OwnershipEpoch == Guid.Empty) || NaturalPotionHandoff.PayloadDigest(source) is not { } digest ||
			HasNativeCustody || _unconfirmed != null || player.GetModPlayer<PotionRoleCustodyLoad>().HasUnprovedData)
			return new(State.Rejected, null, null);

		Guid owner = player.GetModPlayer<PerkCharacterIdentity>().Id;
		if (owner == Guid.Empty)
			return new(State.Rejected, null, null);
		lock (player) {
			try {
				RoleFile before = ReadFile(file, owner);
				if (ReadHeld(before.Tags) != null)
					return new(State.Rejected, null, before.Hash);
				var held = new Held(world, owner, action, bottle.ContainerIdentity, bottle.OwnershipEpoch, slot, digest, ItemIO.Save(source));
				_unconfirmed = new(file, source, held, before.Hash);
				try {
					_writing = _unconfirmed;
					_serializationEntered = false;
					SpellMoveCheckpoint.SavePotionRole(file);
				}
				catch (Exception error) when (DiskError(error)) {
					NoitaWorldMod.Instance.Logger.Warn("The local potion transfer could not finish writing.", error);
				}
				finally { _writing = null; _serializationEntered = false; }
				return Resolve();
			}
			catch (Exception error) when (DiskError(error)) {
				return new(State.Unknown, null, null);
			}
		}
	}

	internal Result Resolve()
	{
		if (_unconfirmed is not { } pending || !Available(Player, out var file) || !ReferenceEquals(file, pending.File))
			return new(State.Rejected, null, null);
		lock (Player) {
			try {
				RoleFile current = ReadFile(file, pending.Held.Owner);
				var held = ReadHeld(current.Tags);
				if (held == null && current.Hash == pending.Before) {
					_unconfirmed = null;
					return new(State.ProvedOld, null, current.Hash);
				}
				var inventory = current.Tags.GetList<TagCompound>("inventory");
				if (held == null || !Same(held, pending.Held) ||
					inventory.Any(row => row.GetShort("slot") == held.Slot || StoredContainer(row) == held.Container) ||
					!ReferenceEquals(Player.inventory[held.Slot], pending.Original))
					return new(State.Unknown, null, current.Hash);
				AdoptLoadedCustody(held, needsNativeWrite: false);
				pending.Original.TurnToAir();
				_unconfirmed = null;
				return new(State.ProvedHeld, held, current.Hash);
			}
			catch (Exception error) when (DiskError(error)) {
				return new(State.Unknown, null, null);
			}
		}
	}

	internal static bool CanSerialize(PlayerFileData file)
	{
		var reserved = file.Player.GetModPlayer<PotionThrowRoleEscrow>()._unconfirmed;
		if (reserved == null) return true;
		if (!ReferenceEquals(_writing, reserved) || !ReferenceEquals(file, reserved.File) || _serializationEntered)
			return false;
		_serializationEntered = true;
		return true;
	}

	internal Held ReadProvedHeld(Guid action, out string sidecarHash)
	{
		sidecarHash = null;
		if (!Available(Player, out var file)) return null;
		lock (Player) {
			try {
				if (_unconfirmed is { } attempt && attempt.Held.Action == action) Resolve();
				if (Current is not { } held || held.Action != action) return null;
				RoleFile current = ReadFile(file, held.Owner);
				var disk = ReadHeld(current.Tags);
				if (disk == null && _needsRestoredNativeWrite) {
					var independent = Journal.Read(PotionIncomingRole.RoleBinding(file, held.Owner));
					if (!PotionRoleCustodyLoad.TryReadOutbound(independent.Snapshot?.Find(action), out var archived) || !Same(archived, held) ||
						current.Tags.GetList<TagCompound>("inventory").Count(row => StoredContainer(row) == held.Container &&
							Guid.TryParseExact(row.GetCompound("data").GetString("ownershipEpoch"), "N", out var epoch) &&
							epoch == held.Epoch) != 1)
						return null;
					SpellMoveCheckpoint.SavePotionRole(file);
					current = ReadFile(file, held.Owner);
					disk = ReadHeld(current.Tags);
				}
				if (disk == null || !Same(held, disk) || current.Tags.GetList<TagCompound>("inventory")
					.Any(row => StoredContainer(row) == held.Container))
					return null;
				_needsRestoredNativeWrite = false;
				sidecarHash = current.Hash;
				return disk;
			}
			catch (Exception error) when (DiskError(error)) { return null; }
		}
	}

	internal bool ReleaseSettledHold(Guid action)
	{
		if (!Available(Player, out var file) || _held is not { } held || held.Action != action || _unconfirmed != null)
			return false;
		lock (Player) {
			try {
				if (ReadHeld(ReadFile(file, held.Owner).Tags) is not { } disk || !Same(disk, held))
					return false;
				_held = null;
				SpellMoveCheckpoint.SavePotionRole(file);
				if (ReadHeld(ReadFile(file, held.Owner).Tags) == null)
					return true;
			}
			catch (Exception error) when (DiskError(error)) {
				NoitaWorldMod.Instance.Logger.Warn("Could not prove the released role potion hold.", error);
			}
			_held = held;
			return false;
		}
	}

	internal static void Project(PlayerFileData file, TagCompound tags)
	{
		if (_writing is not { } pending || !ReferenceEquals(file, pending.File))
			return;
		var held = pending.Held;
		if (ReadOwner(tags) != held.Owner || ReadHeld(tags) != null ||
			!ReferenceEquals(file.Player.inventory[held.Slot], pending.Original))
			throw new InvalidDataException("Actual role or live potion changed before the host capture.");
		var items = tags.GetList<TagCompound>("inventory").ToList();
		var slots = items.Where(row => row.GetShort("slot") == held.Slot).ToArray();
		if (slots is not [var item] || !Matches(ItemIO.Load(item), held.Container, held.Epoch, held.Payload) ||
			items.Count(row => StoredContainer(row) == held.Container) != 1)
			throw new InvalidDataException("The native inventory did not capture the one expected potion.");
		items.Remove(item);
		tags["inventory"] = items;
		var mods = tags.GetList<TagCompound>("modData").ToList();
		mods.Add(new TagCompound {
			["mod"] = NaturalPotionPayload.ModName, ["name"] = nameof(PotionThrowRoleEscrow),
			["data"] = new TagCompound { [EscrowTag] = held.Save() }
		});
		tags["modData"] = mods;
	}

	internal static void ProjectRePickup(PlayerFileData file, TagCompound tags, NaturalPotionDiskReader.Claim claim)
	{
		if (claim.Container == Guid.Empty || ReadHeld(tags) is not { } current || current.Action != claim.Source) return;
		if (!IsRePickup(current, claim) || file.Player.GetModPlayer<PotionThrowRoleEscrow>()._held is not { } active ||
			!Same(current, active))
			throw new InvalidDataException("The returning bottle is not bound to the held local action.");
		tags["modData"] = tags.GetList<TagCompound>("modData").Where(row =>
			row.GetString("mod") != NaturalPotionPayload.ModName || row.GetString("name") != nameof(PotionThrowRoleEscrow)).ToList();
	}

	internal void ConfirmRePickup(NaturalPotionDiskReader.Claim claim)
	{
		if (_held is { } held && IsRePickup(held, claim)) _held = null;
	}

	private static bool IsRePickup(Held held, NaturalPotionDiskReader.Claim claim) =>
		claim.Container != Guid.Empty && held.Action == claim.Source && held.World == claim.World &&
		held.Owner == claim.Owner && held.Container == claim.Container;

	private static bool Available(Player player, out PlayerFileData file)
	{
		file = Main.ActivePlayerFileData;
		return Program.IsMainThread && !Main.dedServ && !Main.gameMenu && ReferenceEquals(Main.LocalPlayer, player) &&
			SpellMoveCheckpoint.Available(player) &&
			file is { IsCloudSave: false, ServerSideCharacter: false } && File.Exists(file.Path) &&
			Path.IsPathFullyQualified(file.Path) && string.Equals(Path.GetExtension(file.Path), ".plr", StringComparison.OrdinalIgnoreCase);
	}

	private static RoleFile ReadFile(PlayerFileData file, Guid owner)
	{
		byte[] bytes = File.ReadAllBytes(Path.ChangeExtension(file.Path, ".tplr"));
		using var stream = new MemoryStream(bytes, writable: false);
		var tags = NaturalPotionDiskReader.ReadCompleteSidecar(stream);
		if (ReadOwner(tags) != owner)
			throw new InvalidDataException("The native character file changed ownership.");
		return new(Convert.ToHexString(SHA256.HashData(bytes)), tags);
	}

	private static TagCompound ReadMod(TagCompound tags, string name)
	{
		var found = tags.GetList<TagCompound>("modData").Where(e =>
			e.GetString("mod") == NaturalPotionPayload.ModName && e.GetString("name") == name).ToList();
		if (found.Count == 0) return null;
		if (found is not [var row] || row.ContainsKey("error") || !row.ContainsKey("data"))
			throw new InvalidDataException($"Character sidecar has an invalid {name} row.");
		return row.GetCompound("data");
	}

	private static Guid ReadOwner(TagCompound tags) => ReadGuid(ReadMod(tags, nameof(PerkCharacterIdentity)), "id");

	private static Held ReadHeld(TagCompound tags)
	{
		var escrow = ReadMod(tags, nameof(PotionThrowRoleEscrow));
		return escrow != null ? Held.Read(escrow.GetCompound(EscrowTag)) : null;
	}

	private static bool Same(Held a, Held b) => a.World == b.World && a.Owner == b.Owner && a.Action == b.Action &&
		a.Container == b.Container && a.Epoch == b.Epoch && a.Slot == b.Slot && a.Payload == b.Payload;

	private static Guid StoredContainer(TagCompound item) =>
		Guid.TryParseExact(item.GetCompound("data").GetString("containerIdentity"), "N", out var id) ? id : Guid.Empty;

	private static bool Matches(Item item, Guid container, Guid epoch, string payload) =>
		item.ModItem is NoitaThing { IsPotion: true } bottle && bottle.ContainerIdentity == container && bottle.OwnershipEpoch == epoch &&
		NaturalPotionHandoff.PayloadDigest(item) is { } actual && actual == payload;

	private static Guid ReadGuid(TagCompound tag, string key) =>
		Guid.TryParse(tag?.GetString(key), out var guid) && guid != Guid.Empty ? guid :
			throw new InvalidDataException($"Missing potion custody identity {key}.");

	private static bool DiskError(Exception error) => error is IOException or UnauthorizedAccessException or InvalidDataException;
}
