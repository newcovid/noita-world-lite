using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Journal = NoitaWorld.Content.Runtime.PotionCustodyJournal;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Normal input for an identified potion, with a durable world action before handing off the role's inventory.</summary>
public sealed class NetworkManagedPotionThrow : ModSystem
{
	private enum Message : byte { Request = 16, Prepared, Confirm, Resume, Accepted, Canceled }
	private readonly record struct Key(Guid World, Guid Owner, Guid Action, Guid Container, Guid Epoch, int Slot, string Payload);
	private sealed record Intention(Player Player, PlayerFileData File, Item Item, Key Key, Vector2 Aim);
	private sealed record Challenge(NetworkPeer Peer, Guid Nonce);
	private const uint RetryBaseFrames = 90;
	private const uint MaxRetryFrames = 1800;
	private static readonly Dictionary<Guid, Challenge> Challenges = new();
	private static readonly HashSet<Guid> Writing = new();
	private static readonly Dictionary<Guid, (int Failures, uint RetryAfter, string LastDetail)> SaveRetries = new();
	private static Intention _intent;
	private static uint _nextRetry;

	public override void ClearWorld()
	{
		Challenges.Clear();
		Writing.Clear();
		SaveRetries.Clear();
		_intent = null;
		_nextRetry = 0;
	}

	internal static bool Recognizes(byte message) => message >= (byte)Message.Request;

	internal static bool LocksInventory(Player player) =>
		_intent is { } intent && ReferenceEquals(intent.Player, player) &&
		ReferenceEquals(intent.File, Main.ActivePlayerFileData) &&
		ReferenceEquals(intent.Item, player.inventory[intent.Key.Slot]);

	internal static bool LocksSelected(Player player) =>
		LocksInventory(player) && _intent.Key.Slot == player.selectedItem;

	internal static bool LocksServerSlot(Player player, int slot)
	{
		if (player.inventory[slot].ModItem is not NoitaThing { ContainerIdentity: var container, OwnershipEpoch: var epoch } ||
			container == Guid.Empty || epoch == Guid.Empty ||
			!NetworkSession.Peers.TryGetValue(player.whoAmI, out var peer) ||
			PotionThrowWorldEscrow.FindPrepared(peer.PerkCharacter, container, epoch) is not { } plan)
			return false;
		return plan.Role.Slot == slot;
	}

	internal static void Begin(Player player, NoitaThing bottle, Vector2 aim)
	{
		if (!NetworkSession.Ready || _intent != null || player.shimmering || player.GetModPlayer<PotionThrowRoleEscrow>().Current != null ||
			!PotionOutboundRole.OwnsCurrent(player, bottle) || !float.IsFinite(aim.X) || !float.IsFinite(aim.Y) ||
			NaturalPotionHandoff.PayloadDigest(bottle.Item) is not { } payload)
			return;
		Guid world = NetworkSession.Identity.Key.MainWorld, owner = player.GetModPlayer<PerkCharacterIdentity>().Id;
		if (world == Guid.Empty || owner == Guid.Empty || player.selectedItem is < 0 or >= 10) return;
		var key = new Key(world, owner, Guid.Empty, bottle.ContainerIdentity, bottle.OwnershipEpoch, player.selectedItem, payload);
		_intent = new(player, Main.ActivePlayerFileData, bottle.Item, key, aim);
		NetMessage.SendData(MessageID.PlayerControls, number: player.whoAmI);
		SendRequest(_intent);
	}

	internal static void Receive(NetworkPeer peer, byte kind, BinaryReader reader)
	{
		var message = (Message)kind;
		var key = ReadKey(reader, request: message == Message.Request);
		switch (message) {
			case Message.Request when Main.netMode == NetmodeID.Server:
				var aim = new Vector2(Protocol.Finite(reader), Protocol.Finite(reader));
				Protocol.End(reader);
				NetworkSession.QueuePeerAction(peer, () => Prepare(peer, key, aim));
				break;
			case Message.Prepared when Main.netMode == NetmodeID.MultiplayerClient:
				Guid nonce = ReadNonce(reader);
				Protocol.End(reader);
				NetworkSession.QueueClientAction(peer, () => ClientPrepared(peer, key, nonce));
				break;
			case Message.Confirm when Main.netMode == NetmodeID.Server:
				Guid receivedNonce = ReadNonce(reader);
				string native = ReadDigest(reader), independent = ReadDigest(reader);
				Protocol.End(reader);
				NetworkSession.QueuePeerAction(peer, () => Confirm(peer, key, receivedNonce, native, independent));
				break;
			case Message.Resume when Main.netMode == NetmodeID.Server:
				Protocol.End(reader);
				NetworkSession.QueuePeerAction(peer, () => Resume(peer, key));
				break;
			case Message.Canceled when Main.netMode == NetmodeID.MultiplayerClient:
				Protocol.End(reader);
				NetworkSession.QueueClientAction(peer, () => ClientCanceled(peer, key));
				break;
			case Message.Accepted when Main.netMode == NetmodeID.MultiplayerClient:
				Protocol.End(reader);
				NetworkSession.QueueClientAction(peer, () => ClientAccepted(peer, key));
				break;
			default:
				throw new InvalidDataException("Invalid managed potion throw message.");
		}
	}

	private static void Prepare(NetworkPeer peer, Key request, Vector2 aim)
	{
		var player = CurrentServer(peer, request);
		if (player == null || player.shimmering || player.selectedItem != request.Slot || !Matches(player.inventory[request.Slot], request))
			return;
		if (!WorldPotionCustody.Readable && !WorldPotionCustody.Initialize(Main.ActiveWorldFileData))
			return;
		if (PotionThrowWorldEscrow.FindPrepared(request.Owner, request.Container, request.Epoch) is { } existing) {
			var existingKey = Source(existing.Role);
			if ((existingKey with { Action = Guid.Empty }) == request) PrepareOrChallenge(peer, existing);
			return;
		}
		var plan = PotionThrowWorldEscrow.Prepare(player, request.Owner, request.Slot, Guid.NewGuid(), aim);
		if (plan != null) PrepareOrChallenge(peer, plan);
	}

	private static void PrepareOrChallenge(NetworkPeer peer, PotionThrowWorldEscrow.Plan plan)
	{
		if (Writing.Contains(plan.Role.Action) || WorldPotionCustody.Suppresses(plan.Role.Action)) return;
		if (WorldPotionCustody.RecordsThrow(plan, Journal.Stage.WorldThrowPrepared)) {
			SendChallenge(peer, Source(plan.Role));
			return;
		}
		if (!CanRetrySave(plan.Role.Action)) return;
		Writing.Add(plan.Role.Action);
		_ = SavePrepared(peer, plan);
	}

	private static async Task SavePrepared(NetworkPeer peer, PotionThrowWorldEscrow.Plan plan)
	{
		var proof = await PotionThrowWorldEscrow.SaveCurrent(plan, prepared: true).ConfigureAwait(false);
		Main.QueueMainThreadAction(() => {
			Writing.Remove(plan.Role.Action);
			if (!SameWorld(plan)) return;
			if (!proof.ProvedHeld || !proof.Prepared ||
				!WorldPotionCustody.Commit(WorldPotionCustody.ThrowEntry(plan, Journal.Stage.WorldThrowPrepared, proof))) {
				RecordSaveFailure(plan.Role.Action, "prepared", proof.ProvedHeld && proof.Prepared
					? "WorldPotionCustody.Commit failed"
					: proof.Detail ?? $"ProvedHeld={proof.ProvedHeld}, Prepared={proof.Prepared}");
				return;
			}
			SaveRetries.Remove(plan.Role.Action);
			var key = Source(plan.Role);
			if (CurrentServer(peer, key) != null) SendChallenge(peer, key);
		});
	}

	private static void SendChallenge(NetworkPeer peer, Key key)
	{
		if (!Challenges.TryGetValue(key.Action, out var current) || !ReferenceEquals(current.Peer, peer)) {
			current = new(peer, Guid.NewGuid());
			Challenges[key.Action] = current;
		}
		Send(peer, Message.Prepared, key, writer => writer.Write(current.Nonce.ToByteArray()));
	}

	private static void ClientPrepared(NetworkPeer peer, Key key, Guid nonce)
	{
		if (!CurrentClient(peer, key)) return;
		Player player = Main.LocalPlayer;
		var role = player.GetModPlayer<PotionThrowRoleEscrow>();
		if (role.Current == null && _intent is { } intent && ReferenceEquals(intent.File, Main.ActivePlayerFileData) &&
			(key with { Action = Guid.Empty }) == intent.Key && ReferenceEquals(player.inventory[key.Slot], intent.Item) &&
			Matches(intent.Item, key)) {
			if (!PotionOutboundRole.OwnsCurrent(player, (NoitaThing)intent.Item.ModItem)) return;
			role.Hold(key.Slot, intent.Item, key.World, key.Action);
		}
		var proof = PotionOutboundRole.Attest(player, key.Action);
		if (proof == null || Source(proof.Held) != key) return;
		_intent = null;
		Send(peer, Message.Confirm, key, writer => {
			writer.Write(nonce.ToByteArray());
			writer.Write(proof.NativeSidecar);
			writer.Write(proof.IndependentRecord);
		});
	}

	private static void Confirm(NetworkPeer peer, Key key, Guid nonce, string native, string independent)
	{
		var player = CurrentServer(peer, key);
		if (player == null || !Challenges.TryGetValue(key.Action, out var challenge) ||
			!ReferenceEquals(challenge.Peer, peer) || challenge.Nonce != nonce ||
			PotionThrowWorldEscrow.Current(key.Action) is not { } plan || Source(plan.Role) != key || Writing.Contains(key.Action))
			return;
		if (WorldPotionCustody.RecordsThrow(plan, Journal.Stage.WorldThrowHeld)) {
			ResumeHeld(peer, plan);
			return;
		}
		if (!WorldPotionCustody.RecordsThrow(plan, Journal.Stage.WorldThrowPrepared) || !PotionThrowWorldEscrow.PromotePrepared(plan, plan.Role))
			return;
		if (Matches(player.inventory[key.Slot], key)) {
			player.inventory[key.Slot].TurnToAir();
			NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, player.whoAmI, key.Slot);
		}
		Writing.Add(key.Action);
		_ = SaveHeld(peer, plan, native, independent);
	}

	private static async Task SaveHeld(NetworkPeer peer, PotionThrowWorldEscrow.Plan plan, string native, string independent)
	{
		var proof = await PotionThrowWorldEscrow.SaveCurrent(plan).ConfigureAwait(false);
		Main.QueueMainThreadAction(() => {
			Writing.Remove(plan.Role.Action);
			if (!SameWorld(plan)) return;
			if (!proof.ProvedHeld || proof.Prepared ||
				!WorldPotionCustody.Commit(WorldPotionCustody.ThrowEntry(plan, Journal.Stage.WorldThrowHeld, proof, native, independent))) {
				RecordSaveFailure(plan.Role.Action, "held", proof.ProvedHeld && !proof.Prepared
					? "WorldPotionCustody.Commit failed"
					: proof.Detail ?? $"ProvedHeld={proof.ProvedHeld}, Prepared={proof.Prepared}");
				return;
			}
			SaveRetries.Remove(plan.Role.Action);
			PotionThrowWorldEscrow.Arm(plan, proof);
		});
	}

	private static bool CanRetrySave(Guid action) =>
		!SaveRetries.TryGetValue(action, out var retry) || Main.GameUpdateCount >= retry.RetryAfter;

	private static void RecordSaveFailure(Guid action, string phase, string detail)
	{
		SaveRetries.TryGetValue(action, out var previous);
		int failures = previous.Failures + 1;
		uint delay = Math.Min(RetryBaseFrames << Math.Min(failures - 1, 5), MaxRetryFrames);
		SaveRetries[action] = (failures, Main.GameUpdateCount + delay, detail);
		if (previous.LastDetail != detail)
			NoitaWorldMod.Instance?.Logger.Warn($"Managed potion throw {phase} checkpoint did not complete ({action}): {detail}");
	}

	private static void Resume(NetworkPeer peer, Key key)
	{
		if (CurrentServer(peer, key) == null || Writing.Contains(key.Action) || WorldPotionCustody.Suppresses(key.Action))
			return;
		if (WorldPotionCustody.Find(key.Action) is { Stage: Journal.Stage.WorldCanceled } end && end.World == key.World &&
			end.Owner == key.Owner && end.Container == key.Container && end.BeforeEpoch == key.Epoch && end.Payload == key.Payload) {
			Send(peer, Message.Canceled, key);
			return;
		}
		if (PotionThrowWorldEscrow.Current(key.Action) is not { } plan || Source(plan.Role) != key)
			return;
		if (PotionThrowWorldEscrow.IsCanceled(key.Action)) PotionThrowWorldEscrow.StoreCanceled(plan);
		else if (WorldPotionCustody.RecordsThrow(plan, Journal.Stage.WorldThrowHeld)) ResumeHeld(peer, plan);
		else if (WorldPotionCustody.RecordsThrow(plan, Journal.Stage.WorldThrowPrepared)) SendChallenge(peer, key);
	}

	private static void ResumeHeld(NetworkPeer peer, PotionThrowWorldEscrow.Plan plan)
	{
		if (PotionThrowWorldEscrow.WorldPhysicalStepFinished(plan.Role.Action)) {
			SendAccepted(peer, Source(plan.Role));
			return;
		}
		PotionThrowWorldEscrow.QueueRecoveredHold(plan);
	}

	internal static void WorldCanceled(PotionThrowRoleEscrow.Held held)
	{
		var key = Source(held);
		if (Challenges.TryGetValue(key.Action, out var attempt) && CurrentServer(attempt.Peer, key) != null)
			Send(attempt.Peer, Message.Canceled, key);
		Challenges.Remove(key.Action);
	}

	private static void ClientCanceled(NetworkPeer peer, Key key)
	{
		if (!CurrentClient(peer, key)) return;
		var player = Main.LocalPlayer;
		if (PotionReclaimRole.Pending(player) is { } held && Source(held) == key)
			PotionReclaimRole.TryReturn(player, key.Action);
	}

	internal static void BodyBuilt(PotionThrowWorldEscrow.Plan plan)
	{
		var key = Source(plan.Role);
		if (!WorldPotionCustody.RecordsThrow(plan, Journal.Stage.WorldThrowHeld)) return;
		NetworkStory.NoteThrown();
		Ledger.Retire("potion thrown", ItemIO.Load(plan.Role.Item).type);
		if (Challenges.TryGetValue(key.Action, out var attempt) && CurrentServer(attempt.Peer, key) != null)
			SendAccepted(attempt.Peer, key);
		Challenges.Remove(key.Action);
	}

	private static void SendAccepted(NetworkPeer peer, Key key) => Send(peer, Message.Accepted, key);
	private static void ClientAccepted(NetworkPeer peer, Key key)
	{
		if (!CurrentClient(peer, key)) return;
		var player = Main.LocalPlayer;
		if (player.GetModPlayer<PotionThrowRoleEscrow>().Current is { } held && Source(held) == key)
			PotionOutboundRole.Finish(player, key.Action);
	}

	public override void PostUpdateEverything()
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || Main.gameMenu || Main.GameUpdateCount < _nextRetry)
			return;
		_nextRetry = Main.GameUpdateCount + 90;
		if (!NetworkSession.Ready) return;
		if (PotionReclaimRole.Pending(Main.LocalPlayer) is { } held &&
			CurrentClient(NetworkSession.Client, Source(held))) {
			Send(NetworkSession.Client, Message.Resume, Source(held));
			return;
		}
		if (_intent is { } intent && LocksInventory(Main.LocalPlayer))
			SendRequest(intent);
		else
			_intent = null;
	}

	private static void SendRequest(Intention intent) =>
		Send(NetworkSession.Client, Message.Request, intent.Key, writer => {
			writer.Write(intent.Aim.X);
			writer.Write(intent.Aim.Y);
		});

	private static Player CurrentServer(NetworkPeer peer, Key key)
	{
		int sender = peer.Guard.Sender;
		return peer.Guard.World == NetworkSession.Identity && ReferenceEquals(NetworkSession.Peers.GetValueOrDefault(sender), peer) &&
			peer.PerkCharacter == key.Owner && Main.ActiveWorldFileData?.UniqueId == key.World &&
			WorldReplication.InteractionReady(peer) && Main.player[sender] is { active: true, dead: false, ghost: false } player
			? player : null;
	}

	private static bool CurrentClient(NetworkPeer peer, Key key) => ReferenceEquals(NetworkSession.Client, peer) &&
		NetworkSession.Ready && !Main.gameMenu && NetworkSession.Identity.Key.MainWorld == key.World &&
		Main.LocalPlayer is { active: true, dead: false, ghost: false } player &&
		player.GetModPlayer<PerkCharacterIdentity>().Id == key.Owner;

	private static bool Matches(Item item, Key key) =>
		item.ModItem is NoitaThing { IsPotion: true } thing && thing.ContainerIdentity == key.Container &&
		thing.OwnershipEpoch == key.Epoch && NaturalPotionHandoff.PayloadDigest(item) == key.Payload;

	private static bool SameWorld(PotionThrowWorldEscrow.Plan plan) =>
		Main.ActiveWorldFileData?.UniqueId == plan.Role.World && PotionThrowWorldEscrow.Current(plan.Role.Action) == plan;


	private static Key Source(PotionThrowRoleEscrow.Held held) =>
		new(held.World, held.Owner, held.Action, held.Container, held.Epoch, held.Slot, held.Payload);

	private static void Send(NetworkPeer peer, Message message, Key key, Action<BinaryWriter> tail = null) =>
		NetworkSession.Send(peer, Main.netMode == NetmodeID.Server ? PacketKind.PotionThrowToClient : PacketKind.PotionThrowToServer, writer => {
			writer.Write((byte)message);
			writer.Write(key.World.ToByteArray());
			writer.Write(key.Owner.ToByteArray());
			writer.Write(key.Action.ToByteArray());
			writer.Write(key.Container.ToByteArray());
			writer.Write(key.Epoch.ToByteArray());
			writer.Write((byte)key.Slot);
			writer.Write(key.Payload);
			tail?.Invoke(writer);
		});

	private static Key ReadKey(BinaryReader reader, bool request)
	{
		var key = new Key(Protocol.Guid(reader), Protocol.Guid(reader), Protocol.Guid(reader), Protocol.Guid(reader),
			Protocol.Guid(reader), reader.ReadByte(), ReadDigest(reader));
		if (key.World == Guid.Empty || key.Owner == Guid.Empty || key.Container == Guid.Empty ||
			key.Epoch == Guid.Empty || key.Slot >= 10 || (key.Action == Guid.Empty) != request)
			throw new InvalidDataException("Invalid potion custody world action.");
		return key;
	}

	private static Guid ReadNonce(BinaryReader reader)
	{
		Guid nonce = Protocol.Guid(reader);
		if (nonce == Guid.Empty) throw new InvalidDataException("Missing potion custody challenge.");
		return nonce;
	}

	private static string ReadDigest(BinaryReader reader)
	{
		string value = reader.ReadString();
		if (value.Length != 64 || !value.All(Uri.IsHexDigit))
			throw new InvalidDataException("Invalid potion custody receipt digest.");
		return value;
	}
}
