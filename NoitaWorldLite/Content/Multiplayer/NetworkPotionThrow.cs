using NoitaWorld.Content.World;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Multiplayer;

public sealed class NetworkPotionThrow : ModSystem
{
	internal enum Kind : byte { Request, Reply, Settled }
	internal readonly record struct Request(Guid Owner, long Number, byte Slot, int Type, int Prefix, string Payload, Vector2 Aim);
	private sealed record LocalRequest(Request Request, NetworkPeer Peer, PlayerFileData File, Player Player, Item Item);
	private sealed record SlotFence(NetworkPeer Peer, byte Slot, long Number);

	private sealed class AuthorityRequest(Request request, Player owner)
	{
		internal readonly Request Request = request;
		internal readonly Player Owner = owner;
		internal readonly object Life = owner.GetModPlayer<MatterContactPlayer>().Life;
		internal NoitaEntity Candidate;
		internal Item Original;
		internal int? Decision;
	}

	private static readonly Dictionary<NetworkPeer, AuthorityRequest> Requests = new();
	private static readonly ConcurrentDictionary<int, SlotFence> Fences = new();
	private static LocalRequest _pending;
	private static long _lastNumber;
	private static long _sent;

	internal static Func<Request, NetworkPeer, bool> WaitToStart;
	internal static Func<Request, NetworkPeer, bool, int, bool> HoldReply;
	internal static Action<string, Request, NetworkPeer, NoitaEntity> Observe;

	internal static bool Busy => _pending != null;

	public override void Load()
	{
		On_Player.DropSelectedItem += KeepPendingBottle;
		On_Player.ToggleInv += KeepPendingInventory;
	}

	public override void Unload()
	{
		On_Player.DropSelectedItem -= KeepPendingBottle;
		On_Player.ToggleInv -= KeepPendingInventory;
		WaitToStart = null;
		HoldReply = null;
		Observe = null;
	}

	public override void ClearWorld()
	{
		Requests.Clear();
		Fences.Clear();
		_pending = null;
	}

	internal static bool CanBegin(Player player) =>
		Main.netMode == NetmodeID.MultiplayerClient && player == Main.LocalPlayer &&
		NetworkSession.Ready && LocalFile(player) != null && player.active && !player.dead && !player.ghost && !player.shimmering &&
		!Main.playerInventory && player.chest < 0 && player.selectedItem is >= 0 and < 10 &&
		!Busy && !NetworkPerkActions.Busy && !NetworkSpellMoves.Busy;

	private static PlayerFileData LocalFile(Player player) =>
		Main.ActivePlayerFileData is
			{ IsCloudSave: false, ServerSideCharacter: false } file && ReferenceEquals(file.Player, player) ? file : null;

	internal static void Begin(Player player, NoitaThing bottle, Vector2 aim)
	{
		if (!CanBegin(player) || !ReferenceEquals(player.HeldItem, bottle.Item) ||
			NaturalPotionHandoff.PayloadDigest(bottle.Item) is not { } payload)
			return;
		if (bottle.ContainerIdentity != Guid.Empty) {
			NetworkManagedPotionThrow.Begin(player, bottle, aim);
			return;
		}
		Guid owner = player.GetModPlayer<PerkCharacterIdentity>().Id;
		if (owner == Guid.Empty || !float.IsFinite(aim.X) || !float.IsFinite(aim.Y)) return;
		var request = new Request(owner, ++_lastNumber, (byte)player.selectedItem, bottle.Type, bottle.Item.prefix, payload, aim);
		_pending = new(request, NetworkSession.Client, LocalFile(player), player, bottle.Item);
		NetMessage.SendData(MessageID.PlayerControls, number: player.whoAmI);
		SendRequest(_pending);
	}

	private static void SendRequest(LocalRequest pending)
	{
		_sent = Environment.TickCount64;
		Send(pending.Peer, Kind.Request, pending.Request);
	}

	private static void KeepPendingInventory(On_Player.orig_ToggleInv original, Player player)
	{
		if (!Main.playerInventory && (NetworkManagedPotionThrow.LocksInventory(player) || LocalPotionCustody.LocksInventory(player))) return;
		if (!Main.playerInventory && _pending is { } pending && ReferenceEquals(player, pending.Player) &&
			CurrentLocal(pending) && ReferenceEquals(player.inventory[pending.Request.Slot], pending.Item)) {
			Observe?.Invoke("inventory-open-blocked", pending.Request, pending.Peer, null);
			return;
		}
		original(player);
	}

	public override void PostUpdateEverything()
	{
		if (_pending is not { } pending) return;
		if (!CurrentLocal(pending)) _pending = null;
		else if (NetworkSession.Ready && Environment.TickCount64 - _sent >= 750) SendRequest(pending);
	}

	private static void KeepPendingBottle(On_Player.orig_DropSelectedItem original, Player player)
	{
		if (NetworkManagedPotionThrow.LocksSelected(player) || LocalPotionCustody.LocksSelected(player)) return;
		if (_pending is { } pending && ReferenceEquals(player, pending.Player) &&
			player.selectedItem == pending.Request.Slot && ReferenceEquals(player.HeldItem, pending.Item)) {
			Observe?.Invoke("drop-blocked", pending.Request, pending.Peer, null);
			return;
		}
		original(player);
	}

	internal static bool Locked(int sender, int slot) =>
		Fences.TryGetValue(sender, out SlotFence fence) && slot == fence.Slot &&
		ReferenceEquals(NetworkSession.Peers.GetValueOrDefault(sender), fence.Peer);

	internal static void Receive(NetworkPeer peer, BinaryReader reader)
	{
		byte message = reader.ReadByte();
		if (NetworkManagedPotionThrow.Recognizes(message)) {
			NetworkManagedPotionThrow.Receive(peer, message, reader);
			return;
		}
		var kind = (Kind)message;
		var request = new Request(Protocol.Guid(reader), reader.ReadInt64(), reader.ReadByte(), reader.ReadInt32(),
			reader.ReadInt32(), reader.ReadString(), new(Protocol.Finite(reader), Protocol.Finite(reader)));
		if (request.Owner == Guid.Empty || request.Number <= 0 || request.Slot >= 10 ||
			request.Type <= 0 || request.Prefix < 0 || request.Payload.Length != 64 || !request.Payload.All(Uri.IsHexDigit))
			throw new InvalidDataException("Invalid potion throw request");
		switch (kind) {
			case Kind.Request when Main.netMode == NetmodeID.Server:
				Protocol.End(reader);
				NetworkSession.QueuePeerAction(peer, () => Register(peer, request));
				break;
			case Kind.Reply when Main.netMode == NetmodeID.MultiplayerClient:
				int runtimeId = reader.ReadInt32();
				if (runtimeId < 0) throw new InvalidDataException("Invalid potion throw decision");
				Protocol.End(reader);
				NetworkSession.QueueClientAction(peer, () => Apply(peer, request, runtimeId));
				break;
			case Kind.Settled when Main.netMode == NetmodeID.Server:
				Protocol.End(reader);
				NetworkSession.QueuePeerAction(peer, () => Settle(peer, request));
				break;
			default:
				throw new InvalidDataException("Invalid potion throw message");
		}
	}

	private static Player CurrentServer(NetworkPeer peer, Request request)
	{
		int sender = peer.Guard.Sender;
		return peer.Guard.World != NetworkSession.Identity || !ReferenceEquals(NetworkSession.Peers.GetValueOrDefault(sender), peer) ||
			peer.PerkCharacter != request.Owner
			? null : Main.player[sender];
	}

	private static void Register(NetworkPeer peer, Request request)
	{
		if (!Main.dedServ || CurrentServer(peer, request) is not { } player) return;
		if (Requests.TryGetValue(peer, out var prior)) {
			if (prior.Request == request) {
				if (prior.Decision is int id) Reply(peer, request, id);
				return;
			}
			if (prior.Request.Number >= request.Number || prior.Decision == null ||
				Fences.TryGetValue(player.whoAmI, out SlotFence fence) && ReferenceEquals(fence.Peer, peer))
				return;
		}
		Requests[peer] = new(request, player);
		Fences[player.whoAmI] = new(peer, request.Slot, request.Number);
		Observe?.Invoke("queued", request, peer, null);
	}

	internal static void StartBuilds()
	{
		if (!Main.dedServ || !Authority.Write()) return;
		foreach (var (peer, state) in Requests.ToArray()) {
			Request request = state.Request;
			if (CurrentServer(peer, request) is not { } player) {
				Requests.Remove(peer);
				Release(peer, request);
				continue;
			}
			if (state.Decision != null || WaitToStart?.Invoke(request, peer) == true)
				continue;
			if (TWorld.Instance == null || PhysicsSystem.World == null || MatterSystem.World == null ||
				player != state.Owner || !ReferenceEquals(player.GetModPlayer<MatterContactPlayer>().Life, state.Life) ||
				!player.active || player.dead || player.ghost || player.shimmering ||
				!WorldReplication.InteractionReady(peer) ||
				player.selectedItem != request.Slot || !Matches(player.inventory[request.Slot], request) ||
				NetworkPerkActions.Locked(player.whoAmI, request.Slot) ||
				NetworkSpellMoves.Locked(player.whoAmI, request.Slot) ||
				player.inventory[request.Slot].ModItem is not NoitaThing bottle || !NetworkStory.ThrowReady(player, bottle)) {
				Complete(peer, state, 0);
				continue;
			}
			state.Original = bottle.Item;
			NetworkStory.NoteThrowAttempt(player);
			state.Candidate = Pickups.Throw(player, bottle, request.Aim);
			Observe?.Invoke("before-build", request, peer, state.Candidate);
			if (state.Candidate == null) Complete(peer, state, 0);
		}
	}

	internal static void FinishBuilds()
	{
		if (!Main.dedServ || !Authority.Write()) return;
		foreach (var (peer, state) in Requests) {
			if (state.Decision != null || state.Candidate is not { } candidate) continue;
			Request request = state.Request;
			var player = CurrentServer(peer, request);
			if (player == state.Owner && ReferenceEquals(player.GetModPlayer<MatterContactPlayer>().Life, state.Life) &&
				ReferenceEquals(player.inventory[request.Slot], state.Original) &&
				Matches(state.Original, request) && candidate is { Alive: true, Dying: false } &&
				candidate.First<PhysicsBodyBehaviour>() is { TypeName: "PhysicsBodyComponent", OwnedBody: { } body } &&
				body.GetFixtureList() != null) {
				Ledger.Retire(state.Original.ModItem is NoitaThing { IsPowderStash: true } ? "powder pouch thrown" : "potion thrown", state.Original.type);
				state.Original.TurnToAir();
				NetworkStory.NoteThrown();
				NetMessage.SendData(MessageID.SyncEquipment, -1, player.whoAmI, null, player.whoAmI, request.Slot);
				Complete(peer, state, candidate.Id);
			}
			else {
				if (candidate.Alive) candidate.World.Unload(candidate);
				Complete(peer, state, 0);
			}
		}
	}

	private static void Complete(NetworkPeer peer, AuthorityRequest state, int id)
	{
		state.Decision = id;
		if (id == 0) {
			Release(peer, state.Request);
			NetworkStory.NoteThrowRefused();
		}
		Observe?.Invoke(id == 0 ? "refused" : "committed", state.Request, peer, state.Candidate);
		state.Candidate = null;
		state.Original = null;
		Reply(peer, state.Request, id);
	}

	private static void Reply(NetworkPeer peer, Request request, int id)
	{
		if (HoldReply?.Invoke(request, peer, id != 0, id) != true) Send(peer, Kind.Reply, request, id);
	}

	private static bool CurrentLocal(LocalRequest pending) =>
		Main.netMode == NetmodeID.MultiplayerClient && ReferenceEquals(NetworkSession.Client, pending.Peer) &&
		pending.Peer.Guard.World == NetworkSession.Identity && ReferenceEquals(Main.LocalPlayer, pending.Player) &&
		ReferenceEquals(LocalFile(pending.Player), pending.File) &&
		pending.Player.GetModPlayer<PerkCharacterIdentity>().Id == pending.Request.Owner;

	private static bool Matches(Item item, Request request) =>
		item != null && item.type == request.Type && item.prefix == request.Prefix &&
		NaturalPotionHandoff.PayloadDigest(item) == request.Payload;

	private static void Apply(NetworkPeer peer, Request request, int runtimeId)
	{
		if (_pending is not { } pending || pending.Request != request || !ReferenceEquals(pending.Peer, peer) ||
			!CurrentLocal(pending))
			return;
		if (runtimeId != 0) {
			if (!ReferenceEquals(pending.Player.inventory[request.Slot], pending.Item) || !Matches(pending.Item, request))
				return;
			pending.Item.TurnToAir();
			Send(peer, Kind.Settled, request);
			NetMessage.SendData(MessageID.SyncEquipment, number: pending.Player.whoAmI, number2: request.Slot);
		}
		_pending = null;
		Observe?.Invoke("client-applied", request, peer, null);
	}

	private static void Settle(NetworkPeer peer, Request request)
	{
		if (Requests.TryGetValue(peer, out var prior) && prior.Request == request && prior.Decision is > 0)
			Release(peer, request);
	}

	private static void Release(NetworkPeer peer, Request request) =>
		Fences.TryRemove(new KeyValuePair<int, SlotFence>(peer.Guard.Sender, new(peer, request.Slot, request.Number)));

	private static void Send(NetworkPeer peer, Kind kind, Request request, int id = 0) =>
		NetworkSession.Send(peer, Main.netMode == NetmodeID.Server ? PacketKind.PotionThrowToClient : PacketKind.PotionThrowToServer, writer => {
			writer.Write((byte)kind);
			writer.Write(request.Owner.ToByteArray());
			writer.Write(request.Number);
			writer.Write(request.Slot);
			writer.Write(request.Type);
			writer.Write(request.Prefix);
			writer.Write(request.Payload);
			writer.Write(request.Aim.X);
			writer.Write(request.Aim.Y);
			if (kind == Kind.Reply) writer.Write(id);
		});
}
