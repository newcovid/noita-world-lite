using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.IO;
using Terraria.ModLoader.IO;
using Terraria.Utilities;

namespace NoitaWorld.Content.World;

/// <summary>The world owns the detached original until there is a durable role result.</summary>
internal static class GroundWandClaims
{
	private const string Field = "groundWandClaims";
	private const long CheckpointBaseFrames = 60;
	private const long MaxCheckpointRetryFrames = 1800;
	internal const int MaxPayload = 20_000;
	private static readonly Dictionary<Guid, Claim> Pending = new();
	private static readonly List<TagCompound> Quarantined = new();
	private static readonly HashSet<Guid> QuarantinedWands = new();
	private static readonly HashSet<Guid> QuarantinedOwners = new();
	private static bool _hasUnattributedQuarantine;
	internal static int QuarantinedCount => Quarantined.Count;
	internal static bool IsQuarantined(Guid owner, Guid wand) => _hasUnattributedQuarantine ||
		(owner != Guid.Empty && QuarantinedOwners.Contains(owner)) ||
		(wand != Guid.Empty && QuarantinedWands.Contains(wand));
	private static Task<(SaveRow[] Saved, string Error)> _save;
	private static long _saveAfter;
	private static int _checkpointFailures;
	private static string _lastCheckpointWarning;

	private sealed record Claim(Guid World, Guid Owner, GroundWandKey Key, byte[] Payload, Vector2 Center, Vector2 Velocity, bool FirstPickup)
	{
		internal GroundWandReceipt Receipt = new(GroundWandReceipt.AwaitingRole);
		internal GroundWandReceipt? Durable;
		internal Guid RestoreDrop;
		internal long NextOffer;
		internal bool LoadedCompletion;
	}
	private sealed record SaveRow(Claim Claim, GroundWandReceipt Receipt, TagCompound Tag);

	internal static bool Owns(Guid wand) => _hasUnattributedQuarantine || Pending.Values.Any(c => c.Key.Wand == wand) || QuarantinedWands.Contains(wand);

	internal static bool Begin(NetworkPeer peer, GroundWandKey key)
	{
		Guid owner = peer.PerkCharacter;
		Player player = Main.player[peer.Guard.Sender];
		if (owner == Guid.Empty || Main.ActiveWorldFileData is not { } file || !WorldReplication.InteractionReady(peer) ||
			!player.active || player.dead || player.ghost || Pending.Count >= Main.maxItems ||
			IsQuarantined(owner, key.Wand) ||
			Pending.Values.Any(c => c.Owner == owner || c.Key.Wand == key.Wand) || !GroundWandSlots.Locate(key, out Item item) ||
			item.shimmerTime != 0 || item.noGrabDelay != 0 || !((NoitaWand)item.ModItem).CanPickup(player) ||
			!player.CanAcceptItemIntoInventory(item)) return false;
		// The server has the grounded item, while the owner's native attraction can already have moved its local copy.
		Rectangle reach = player.Hitbox;
		int grab = player.GetItemGrabRange(item);
		reach.Inflate(grab, grab);
		if (item.ownIgnore == player.whoAmI || !reach.Intersects(item.Hitbox)) return false;
		byte[] payload = EncodeItem(item);
		if (payload.Length > MaxPayload) return false;
		var claim = new Claim(file.UniqueId, owner, key, payload, item.Center, item.velocity,
			((NoitaWand)item.ModItem).GroundPickupNoticePending);
		Pending.Add(key.Drop, claim);
		_checkpointFailures = 0;
		_lastCheckpointWarning = null;
		GroundWandSlots.Remove(key);
		RuntimeDiagnostics.Observer?.Event("ground_wand_reserved", new { key.Wand, key.Drop, key.Slot, player = player.whoAmI });
		return true;
	}

	internal static void ReceiveReceipt(NetworkPeer peer, GroundWandKey key, GroundWandReceipt receipt)
	{
		if (peer.PerkCharacter == Guid.Empty || IsQuarantined(peer.PerkCharacter, key.Wand)) return;
		if (!Pending.TryGetValue(key.Drop, out var claim)) {
			// A settlement can be lost during disconnect after the world committed it.
			if (!GroundWandSlots.Locate(key, out _)) NetworkGroundWands.Settle(peer, key, receipt);
			return;
		}
		if (claim.Owner != peer.PerkCharacter || claim.Key != key || claim.Durable == null || !claim.Receipt.CanRecord(receipt)) return;
		if (claim.Receipt == receipt) return;
		claim.Receipt = receipt;
		_checkpointFailures = 0;
		_lastCheckpointWarning = null;
		if (!receipt.Accepted) claim.RestoreDrop = Guid.NewGuid();
		RuntimeDiagnostics.Observer?.Event("ground_wand_role_receipt", new { key.Wand, key.Drop, slot = receipt.Slot });
	}

	internal static void Tick()
	{
		if (_save is { IsCompleted: true }) {
			var (saved, error) = _save.GetAwaiter().GetResult();
			foreach (SaveRow row in saved)
				if (Pending.GetValueOrDefault(row.Claim.Key.Drop) == row.Claim && row.Claim.Receipt == row.Receipt)
					row.Claim.Durable = row.Receipt;
			_save = null;
			if (saved.Length > 0) {
				_checkpointFailures = 0;
				_lastCheckpointWarning = null;
				_saveAfter = NoitaWand.Frame + CheckpointBaseFrames;
			}
			else {
				_checkpointFailures++;
				long delay = Math.Min(CheckpointBaseFrames << Math.Min(_checkpointFailures - 1, 5), MaxCheckpointRetryFrames);
				_saveAfter = NoitaWand.Frame + delay;
				if (error != null && _lastCheckpointWarning != error) {
					_lastCheckpointWarning = error;
					NoitaWorldMod.Instance.Logger.Warn($"Could not verify the ground-wand world checkpoint: {error}");
				}
			}
		}
		if (Pending.Count == 0) return;
		foreach (Claim claim in Pending.Values.ToArray()) {
			if (IsQuarantined(claim.Owner, claim.Key.Wand)) continue;
			if (claim.Durable != claim.Receipt) continue;
			var peer = NetworkSession.Peers.Values.FirstOrDefault(p => p.PerkCharacter == claim.Owner && p.Projection.InitialReady);
			if (claim.Receipt.Complete) Finish(claim, peer);
			else if (peer != null && NoitaWand.Frame >= claim.NextOffer) {
				claim.NextOffer = NoitaWand.Frame + 120;
				NetworkGroundWands.Offer(peer, claim.Key, claim.Payload);
			}
		}
		if (_save != null || NoitaWand.Frame < _saveAfter || Main.ActiveWorldFileData is not { } file) return;
		SaveRow[] dirty = Pending.Values.Where(c => c.Durable != c.Receipt).Select(c => new SaveRow(c, c.Receipt, Write(c))).ToArray();
		if (dirty.Length > 0) _save = Task.Run(() => Checkpoint(file, dirty));
	}

	private static void Finish(Claim claim, NetworkPeer peer)
	{
		if (!claim.Receipt.Accepted) {
			if (!Ledger.HasRoomForDrops(1)) return;
			Item item = DecodeItem(claim.Payload, claim.Key);
			((NoitaWand)item.ModItem).GroundDropId = claim.RestoreDrop;
			if (Ledger.ReturnToGround(new EntitySource_Sync(), claim.Center, NoitaPersistence.MarkLoot(item)) is { } placed) {
				placed.velocity = claim.Velocity;
				NetMessage.SendData(Terraria.ID.MessageID.SyncItem, -1, -1, null, placed.whoAmI);
			}
		} else if (claim.FirstPickup && !claim.LoadedCompletion) {
			WandPickupVisuals.PublishClaim(peer, claim.Center);
		}
		Pending.Remove(claim.Key.Drop);
		RuntimeDiagnostics.Observer?.Event("ground_wand_settled", new { claim.Key.Wand, claim.Key.Drop, claim.RestoreDrop, slot = claim.Receipt.Slot });
		if (peer != null) NetworkGroundWands.Settle(peer, claim.Key, claim.Receipt);
	}

	private static (SaveRow[] Saved, string Error) Checkpoint(WorldFileData file, SaveRow[] rows)
	{
		lock (WorldPotionCustody.NativeSaveGate) {
			if (!ReferenceEquals(file, Main.ActiveWorldFileData) || Main.netMode != Terraria.ID.NetmodeID.Server) return ([], null);
			try {
				WorldFile.SaveWorld();
				if (!ReferenceEquals(file, Main.ActiveWorldFileData)) return ([], null);
				using var stream = new MemoryStream(FileUtilities.ReadAllBytes(Path.ChangeExtension(file.Path, ".twld"), file.IsCloudSave), writable: false);
				TagCompound spawns = NaturalPotionDiskReader.ReadSpawns(NaturalPotionDiskReader.ReadCompleteSidecar(stream));
				var onDisk = spawns.GetList<TagCompound>(Field);
				var ground = spawns.GetList<TagCompound>("items").Select(row => ItemId(row.GetCompound("item"))).ToHashSet();
				return (rows.Where(row => !ground.Contains(row.Claim.Key.Wand) &&
					onDisk.Count(saved => Same(saved, row.Tag)) == 1).ToArray(), null);
			}
			catch (Exception ex) when (NaturalPotionRoleCheckpoint.DiskFailure(ex)) {
				return ([], $"{ex.GetType().Name}: {ex.Message}");
			}
		}
	}

	private static bool Same(TagCompound a, TagCompound b) =>
		a.GetString("world") == b.GetString("world") && a.GetString("owner") == b.GetString("owner") &&
		a.GetString("wand") == b.GetString("wand") && a.GetString("drop") == b.GetString("drop") &&
		a.GetInt("slot") == b.GetInt("slot") && a.GetInt("receipt") == b.GetInt("receipt") &&
		a.GetString("restore") == b.GetString("restore") && a.GetByteArray("item").AsSpan().SequenceEqual(b.GetByteArray("item"));

	private static TagCompound Write(Claim c) => new() {
		["world"] = c.World.ToString("N"), ["owner"] = c.Owner.ToString("N"), ["slot"] = (int)c.Key.Slot,
		["wand"] = c.Key.Wand.ToString("N"), ["drop"] = c.Key.Drop.ToString("N"), ["item"] = c.Payload,
		["x"] = c.Center.X, ["y"] = c.Center.Y, ["vx"] = c.Velocity.X, ["vy"] = c.Velocity.Y,
		["first"] = c.FirstPickup, ["receipt"] = c.Receipt.Slot, ["restore"] = c.RestoreDrop.ToString("N"),
	};

	internal static void Save(TagCompound tag)
	{
		if (Pending.Count == 0 && Quarantined.Count == 0) return;
		var rows = Pending.Values.Select(Write).Concat(Quarantined).ToList();
		if (rows.Count > 0) tag[Field] = rows;
	}

	internal static void Load(TagCompound tag, Guid world)
	{
		Quarantined.Clear();
		QuarantinedWands.Clear();
		QuarantinedOwners.Clear();
		_hasUnattributedQuarantine = false;
		var owners = new HashSet<Guid>();
		var wands = new HashSet<Guid>();
		int quarantined = 0;
		foreach (TagCompound saved in tag.GetList<TagCompound>(Field)) {
			Guid owner = Guid.Empty, wand = Guid.Empty;
			bool hasOwner = false, hasWand = false;
			if (saved != null) {
				try { hasOwner = Guid.TryParseExact(saved.GetString("owner"), "N", out owner); }
				catch (Exception ex) when (ex is IOException or FormatException or ArgumentException or InvalidOperationException) { }
				try { hasWand = Guid.TryParseExact(saved.GetString("wand"), "N", out wand); }
				catch (Exception ex) when (ex is IOException or FormatException or ArgumentException or InvalidOperationException) { }
			}
			try {
				if (saved == null) throw new InvalidDataException("null ground wand claim");
				bool hasDrop = Guid.TryParseExact(saved.GetString("drop"), "N", out Guid drop);
				bool hasRestore = Guid.TryParseExact(saved.GetString("restore"), "N", out Guid restore);
				bool hasWorld = Guid.TryParseExact(saved.GetString("world"), "N", out Guid savedWorld);
				int slot = saved.GetInt("slot"), result = saved.GetInt("receipt");
				byte[] payload = saved.GetByteArray("item");
				float x = saved.GetFloat("x"), y = saved.GetFloat("y"), vx = saved.GetFloat("vx"), vy = saved.GetFloat("vy");
				if (!hasWorld || !hasOwner || !hasWand || !hasDrop || !hasRestore ||
					savedWorld != world || world == Guid.Empty || owner == Guid.Empty || wand == Guid.Empty ||
					drop == Guid.Empty || (uint)slot >= Main.maxItems || result < GroundWandReceipt.AwaitingRole ||
					(result >= 0 && !GroundWandRole.ValidSlot(result)) || payload == null || payload.Length is <= 0 or > MaxPayload ||
					(result == GroundWandReceipt.Declined) != (restore != Guid.Empty) || restore == drop ||
					!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(vx) || !float.IsFinite(vy) ||
					owners.Contains(owner) || wands.Contains(wand) || Pending.ContainsKey(drop)) {
					quarantined++;
					Quarantined.Add(saved);
					if (hasOwner && owner != Guid.Empty) QuarantinedOwners.Add(owner);
					if (hasWand && wand != Guid.Empty) QuarantinedWands.Add(wand);
					if (hasDrop && drop != Guid.Empty && Pending.TryGetValue(drop, out var dupClaim)) {
						QuarantinedOwners.Add(dupClaim.Owner);
						QuarantinedWands.Add(dupClaim.Key.Wand);
					}
					if ((!hasOwner || owner == Guid.Empty) && (!hasWand || wand == Guid.Empty))
						_hasUnattributedQuarantine = true;
					continue;
				}
				var key = new GroundWandKey((ushort)slot, wand, drop);
				DecodeItem(payload, key);
				owners.Add(owner);
				wands.Add(wand);
				var receipt = new GroundWandReceipt(result);
				Pending[drop] = new(world, owner, key, payload, new(x, y), new(vx, vy), saved.GetBool("first")) {
					Receipt = receipt, Durable = receipt, RestoreDrop = restore, LoadedCompletion = receipt.Complete,
				};
			}
			catch (Exception ex) when (ex is InvalidDataException or IOException or FormatException or ArgumentException or InvalidOperationException) {
				quarantined++;
				Quarantined.Add(saved);
				if (hasOwner && owner != Guid.Empty) QuarantinedOwners.Add(owner);
				if (hasWand && wand != Guid.Empty) QuarantinedWands.Add(wand);
				if ((!hasOwner || owner == Guid.Empty) && (!hasWand || wand == Guid.Empty))
					_hasUnattributedQuarantine = true;
			}
		}
		if (quarantined > 0)
			NoitaWorldMod.Instance?.Logger.Warn($"GroundWandClaims: quarantined {quarantined} unreadable or conflicting saved ground-wand receipts.");
	}

	internal static void Clear()
	{
		Pending.Clear();
		Quarantined.Clear();
		QuarantinedWands.Clear();
		QuarantinedOwners.Clear();
		_hasUnattributedQuarantine = false;
		_save = null;
		_saveAfter = 0;
		_checkpointFailures = 0;
		_lastCheckpointWarning = null;
	}

	internal static Guid ItemId(TagCompound item) => item.GetString("name") == nameof(NoitaWand) &&
		Guid.TryParse(item.GetCompound("data").GetString("networkId"), out Guid id) ? id : Guid.Empty;

	private static byte[] EncodeItem(Item item)
	{
		using var stream = new MemoryStream();
		TagIO.ToStream(ItemIO.Save(item), stream);
		return stream.ToArray();
	}

	internal static Item DecodeItem(byte[] bytes, GroundWandKey key)
	{
		using var stream = new MemoryStream(bytes, writable: false);
		Item item = ItemIO.Load(TagIO.FromStream(stream));
		if (item.stack != 1 || item.ModItem is not NoitaWand { GroundWandFile: not null } wand ||
			!key.Matches(key.Slot, wand.NetworkId, wand.GroundDropId) || wand.GroundDeliveryId != Guid.Empty)
			throw new InvalidDataException("ground wand item payload");
		return item;
	}
}
