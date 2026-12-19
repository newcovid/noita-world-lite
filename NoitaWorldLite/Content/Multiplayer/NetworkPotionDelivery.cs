using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Journal = NoitaWorld.Content.Runtime.PotionCustodyJournal;

namespace NoitaWorld.Content.Multiplayer;

public sealed class NetworkPotionDelivery : ModSystem
{
	private enum Message : byte { Offer, Ready, Grant, ReceiptQuery, Acknowledge, Publish }
	private readonly record struct Ticket(Guid World, Guid Source, Guid Owner, Guid Id);
	private sealed record ServerOffer(Ticket Ticket, NetworkPeer Peer, int EntityId, long Expires);
	private sealed record ClientOffer(Ticket Ticket, int Slot, NetworkPeer Peer);
	private sealed record SaveFailure(Guid Transaction, NaturalPotionDeliveryStage Stage, string Detail, int Count, ulong NextRetry);
	private const ulong RetryBaseFrames = 120;
	private const ulong MaxRetryFrames = 1800;
	private static readonly Dictionary<Guid, ServerOffer> Offers = new();
	private static readonly HashSet<Guid> Writing = new();
	private static readonly Dictionary<Guid, SaveFailure> SaveFailures = new();
	private static ClientOffer _clientOffer;
	private static ulong _nextQuery;

	public override void ClearWorld()
	{
		Offers.Clear();
		Writing.Clear();
		SaveFailures.Clear();
		_clientOffer = null;
		_nextQuery = 0;
	}

	internal static bool Offer(NoitaEntity entity, Player player)
	{
		if (!Main.dedServ || !Program.IsMainThread ||
			Main.ActiveWorldFileData?.UniqueId is not { } world || world == Guid.Empty ||
			!NetworkSession.Peers.TryGetValue(player.whoAmI, out var peer) || !Current(peer, peer.PerkCharacter) ||
			!WorldPotionCustody.Readable || WorldPotionCustody.Suppresses(entity.PersistentId) || !NaturalPotionHandoff.OwnsSource(entity) || NaturalPotionClaims.Find(entity.PersistentId) != null)
			return false;
		return OfferTo(peer, world, entity.PersistentId, entity.Id);
	}

	private static bool OfferTo(NetworkPeer peer, Guid world, Guid source, int entity)
	{
		if (Offers.TryGetValue(source, out var prior) && prior.Expires > Environment.TickCount64 &&
			Current(prior.Peer, prior.Ticket.Owner))
			return false;
		var ticket = new Ticket(world, source, peer.PerkCharacter, Guid.NewGuid());
		Offers[source] = new(ticket, peer, entity, Environment.TickCount64 + 6000);
		Send(peer, Message.Offer, writer => WriteTicket(writer, ticket));
		return true;
	}

	internal static void Receive(NetworkPeer peer, BinaryReader reader)
	{
		Message kind = (Message)reader.ReadByte();
		switch (kind) {
			case Message.Offer when Main.netMode == NetmodeID.MultiplayerClient:
				var offered = ReadTicket(reader);
				Protocol.End(reader);
				NetworkSession.QueueClientAction(peer, () => Ready(peer, offered));
				break;
			case Message.Ready when Main.netMode == NetmodeID.Server:
				var ready = ReadTicket(reader);
				int slot = reader.ReadByte();
				Protocol.End(reader);
				NetworkSession.QueuePeerAction(peer, () => Begin(peer, ready, slot));
				break;
			case Message.Grant when Main.netMode == NetmodeID.MultiplayerClient:
				var prepared = ReadTicket(reader);
				var grant = ReadClaim(reader);
				var item = Protocol.Bytes(reader, reader.ReadUInt16());
				Protocol.End(reader);
				NetworkSession.QueueClientAction(peer, () => Apply(peer, prepared, grant, item));
				break;
			case Message.ReceiptQuery when Main.netMode == NetmodeID.MultiplayerClient:
				var query = ReadClaim(reader);
				Protocol.End(reader);
				NetworkSession.QueueClientAction(peer, () => Reconfirm(peer, query));
				break;
			case Message.Acknowledge when Main.netMode == NetmodeID.Server:
				var receipt = ReadClaim(reader);
				Protocol.End(reader);
				NetworkSession.QueuePeerAction(peer, () => Confirm(peer, receipt));
				break;
			case Message.Publish when Main.netMode == NetmodeID.MultiplayerClient:
				var publication = ReadClaim(reader) with { Stage = NaturalPotionDiskReader.Stage.Paid };
				Protocol.End(reader);
				NetworkSession.QueueClientAction(peer, () => Publish(peer, publication));
				break;
			default:
				throw new InvalidDataException("Invalid natural potion delivery message");
		}
	}

	private static bool Current(NetworkPeer peer, Guid owner)
	{
		int index = peer.Guard.Sender;
		return owner != Guid.Empty && peer.PerkCharacter == owner &&
			peer.Guard.World == NetworkSession.Identity && ReferenceEquals(NetworkSession.Peers.GetValueOrDefault(index), peer) &&
			Main.player[index] is { active: true, dead: false } && WorldReplication.InteractionReady(peer);
	}

	private static bool CurrentClient(Guid world, Guid owner) =>
		NetworkSession.Identity.Key.MainWorld == world && !Main.gameMenu && Main.LocalPlayer is { active: true, dead: false } player &&
		Main.ActivePlayerFileData is { IsCloudSave: false, ServerSideCharacter: false } &&
		player.GetModPlayer<PerkCharacterIdentity>().Id == owner;

	private static void Ready(NetworkPeer peer, Ticket ticket)
	{
		if (!CurrentClient(ticket.World, ticket.Owner) || !SpellMoveCheckpoint.Available(Main.LocalPlayer)) return;
		int slot = Array.FindIndex(Main.LocalPlayer.inventory, 0, 50, item => item.IsAir);
		if (slot < 0) return;
		_clientOffer = new(ticket, slot, peer);
		Send(peer, Message.Ready, writer => { WriteTicket(writer, ticket); writer.Write((byte)slot); });
	}

	private static void Begin(NetworkPeer peer, Ticket ticket, int slot)
	{
		if ((uint)slot >= 50 || !Current(peer, ticket.Owner) || Main.ActiveWorldFileData?.UniqueId != ticket.World ||
			!WorldPotionCustody.Readable || !Offers.TryGetValue(ticket.Source, out var offer) || offer.Ticket != ticket || !ReferenceEquals(offer.Peer, peer) ||
			offer.Expires < Environment.TickCount64 || TWorld.Instance is not { } world)
			return;
		Offers.Remove(ticket.Source);
		var player = Main.player[peer.Guard.Sender];
		NaturalPotionClaim held;
		if (offer.EntityId == 0) {
			held = NaturalPotionClaims.Find(ticket.Source);
			if (held == null || held.Owner != ticket.Owner || held.World != ticket.World)
				return;
			if (held.Stage == NaturalPotionDeliveryStage.MayDeliver) {
				if (WorldPotionCustody.RecordsOffer(held, Journal.Stage.WorldOfferReserved)) SendGrant(peer, ticket, held);
				return;
			}
			if (held.Stage != NaturalPotionDeliveryStage.Reserved || !NearReservation(held, player))
				return;
		}
		else {
			if (world.Get(offer.EntityId) is not { } bottle || bottle.PersistentId != ticket.Source ||
				Vector2.DistanceSquared(NoitaScale.ToWorld(bottle), player.Center) > Pickups.Reach * Pickups.Reach)
				return;
			held = NaturalPotionHandoff.Hold(world, bottle, ticket.Owner);
		}
		if (held == null || NaturalPotionClaims.Advance(held, NaturalPotionDeliveryStage.MayDeliver) is not { } delivery)
			return;
		Writing.Add(ticket.Source);
		_ = SaveAndSend(peer, ticket, delivery);
	}

	private static async Task SaveAndSend(NetworkPeer peer, Ticket ticket, NaturalPotionClaim claim)
	{
		var result = await NaturalPotionWorldCheckpoint.Save(claim).ConfigureAwait(false);
		Main.QueueMainThreadAction(() => {
			Writing.Remove(claim.Source);
			if (Main.ActiveWorldFileData?.UniqueId != ticket.World || NaturalPotionClaims.Find(claim.Source) != claim)
				return;
			if (result.State == NaturalPotionDiskReader.State.ProvedOld && result.RecoverablePrior is { } prior &&
				WorldPotionCustody.TryRead(out _, out var current) && current.Snapshot.Find(claim.Transaction) == null &&
				NaturalPotionWorldCheckpoint.IsCurrentOld(claim, prior) && NaturalPotionClaims.ReturnToReserved(claim) is { } reserved) {
				SaveFailures.Remove(claim.Source);
				if (prior.Claim == null) NaturalPotionHandoff.RestoreHeldReservation(reserved);
				return;
			}
			if (result.State != NaturalPotionDiskReader.State.ProvedNew ||
				!WorldPotionCustody.Commit(WorldPotionCustody.OfferEntry(claim, Journal.Stage.WorldOfferReserved))) {
				RecordSaveFailure(claim, result);
				return;
			}
			SaveFailures.Remove(claim.Source);
			if (ticket.Id != Guid.Empty && Current(peer, ticket.Owner)) SendGrant(peer, ticket, claim);
		});
	}


	private static void SendGrant(NetworkPeer peer, Ticket ticket, NaturalPotionClaim claim)
	{
		using var tags = new MemoryStream();
		TagIO.ToStream(claim.Item, tags, compress: false);
		if (tags.Length > Protocol.MaxBody - 192) return;
		byte[] bytes = tags.ToArray();
		var expected = NaturalPotionWorldCheckpoint.Expect(claim);
		Send(peer, Message.Grant, writer => {
			WriteTicket(writer, ticket);
			WriteClaim(writer, expected);
			writer.Write((ushort)bytes.Length);
			writer.Write(bytes);
		});
	}

	private static void Apply(NetworkPeer peer, Ticket ticket, NaturalPotionDiskReader.Claim claim, byte[] bytes)
	{
		if (_clientOffer is not { } offer || offer.Ticket != ticket || !ReferenceEquals(offer.Peer, peer) ||
			!CurrentClient(claim.World, claim.Owner) || ticket.World != claim.World || ticket.Source != claim.Source ||
			ticket.Owner != claim.Owner)
			return;
		using var data = new MemoryStream(bytes, writable: false);
		Item item = ItemIO.Load(TagIO.FromStream(data, compressed: false));
		if (Main.LocalPlayer.GetModPlayer<PotionIncomingRole>().Stage(claim, item, offer.Slot))
			SendAcknowledgement(peer, claim);
	}

	private static void Reconfirm(NetworkPeer peer, NaturalPotionDiskReader.Claim claim)
	{
		if (CurrentClient(claim.World, claim.Owner) && Main.LocalPlayer.GetModPlayer<PotionIncomingRole>().Prove(claim))
			SendAcknowledgement(peer, claim);
	}

	private static void Publish(NetworkPeer peer, NaturalPotionDiskReader.Claim claim)
	{
		if (!CurrentClient(claim.World, claim.Owner)) return;
		var player = Main.LocalPlayer;
		var outcome = NaturalPotionRoleCheckpoint.Publish(player, claim);
		if (!outcome.CanAcknowledge) return;
		int slot = Array.FindIndex(player.inventory, 0, 50, item =>
			item.ModItem is NoitaWorld.Content.Items.NoitaThing thing && thing.ContainerIdentity == claim.ContainerKey &&
			thing.OwnershipEpoch == claim.PublicationEpoch);
		if (slot >= 0)
			NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, Main.myPlayer, slot);
	}

	private static void SendAcknowledgement(NetworkPeer peer, NaturalPotionDiskReader.Claim claim) =>
		Send(peer, Message.Acknowledge, writer => WriteClaim(writer, claim));

	private static void Confirm(NetworkPeer peer, NaturalPotionDiskReader.Claim receipt)
	{
		if (!Current(peer, receipt.Owner) || Main.ActiveWorldFileData?.UniqueId != receipt.World ||
			NaturalPotionClaims.Find(receipt.Source) is not { } claim ||
			(NaturalPotionWorldCheckpoint.Expect(claim) with { Stage = NaturalPotionDiskReader.Stage.MayDeliver }) != receipt ||
			Writing.Contains(claim.Source))
			return;
		if (claim.Stage == NaturalPotionDeliveryStage.Paid && WorldPotionCustody.RecordsOffer(claim, Journal.Stage.WorldOfferPaid)) {
			SendPublication(peer, claim);
			return;
		}
		if (!WorldPotionCustody.RecordsOffer(claim, Journal.Stage.WorldOfferReserved))
			return;

		var granted = claim.Stage == NaturalPotionDeliveryStage.MayDeliver
			? NaturalPotionClaims.Advance(claim, NaturalPotionDeliveryStage.Paid) : claim;
		if (granted is not { Stage: NaturalPotionDeliveryStage.Paid } || !CanRetrySave(granted)) return;
		Writing.Add(claim.Source);
		_ = SaveAndPublish(peer, granted, claim.Item);
	}

	private static async Task SaveAndPublish(NetworkPeer peer, NaturalPotionClaim paid, TagCompound delivered)
	{
		var native = await NaturalPotionWorldCheckpoint.Save(paid).ConfigureAwait(false);
		Main.QueueMainThreadAction(() => {
			Writing.Remove(paid.Source);
			if (Main.ActiveWorldFileData?.UniqueId != paid.World || NaturalPotionClaims.Find(paid.Source) != paid)
				return;
			if (native.State != NaturalPotionDiskReader.State.ProvedNew ||
				!WorldPotionCustody.Commit(WorldPotionCustody.OfferEntry(paid, Journal.Stage.WorldOfferPaid))) {
				RecordSaveFailure(paid, native);
				return;
			}
			SaveFailures.Remove(paid.Source);
			if (delivered != null) Ledger.Note("natural potion pickup", ItemIO.Load(delivered));
			NetworkStory.PickupsDone++;
			if (Current(peer, paid.Owner)) SendPublication(peer, paid);
		});
	}

	private static void RecordSaveFailure(NaturalPotionClaim claim, NaturalPotionDiskReader.Result result)
	{
		string detail = result.State == NaturalPotionDiskReader.State.ProvedNew
			? "WorldPotionCustody.Commit failed"
			: $"{result.State}: {result.Detail}";
		bool same = SaveFailures.TryGetValue(claim.Source, out var prior) &&
			prior.Transaction == claim.Transaction && prior.Stage == claim.Stage;
		int count = same ? prior.Count + 1 : 1;
		ulong delay = Math.Min(RetryBaseFrames << Math.Min(count - 1, 4), MaxRetryFrames);
		SaveFailures[claim.Source] = new(claim.Transaction, claim.Stage, detail, count, Main.GameUpdateCount + delay);
		if (!same || prior.Detail != detail)
			NoitaWorldMod.Instance.Logger.Warn(
				$"Potion delivery {claim.Transaction} ({claim.Stage}) retains its staged world state: {detail}");
	}

	private static bool CanRetrySave(NaturalPotionClaim claim) =>
		!SaveFailures.TryGetValue(claim.Source, out var failed) ||
		failed.Transaction != claim.Transaction || failed.Stage != claim.Stage ||
		Main.GameUpdateCount >= failed.NextRetry;

	private static void SendPublication(NetworkPeer peer, NaturalPotionClaim paid) =>
		Send(peer, Message.Publish, writer => WriteClaim(writer, NaturalPotionWorldCheckpoint.Expect(paid)));

	public override void PostUpdateEverything()
	{
		if (Main.gameMenu || Main.GameUpdateCount < _nextQuery) return;
		_nextQuery = Main.GameUpdateCount + RetryBaseFrames;
		if (Main.netMode == NetmodeID.MultiplayerClient) {
			if (NetworkSession.Ready && Main.LocalPlayer?.GetModPlayer<PotionIncomingRole>().Awaiting is { } held &&
				CurrentClient(held.Claim.World, held.Claim.Owner) && Main.LocalPlayer.GetModPlayer<PotionIncomingRole>().Prove(held.Claim))
				SendAcknowledgement(NetworkSession.Client, held.Claim);
			return;
		}
		if (!Main.dedServ || !WorldPotionCustody.Readable) return;
		foreach (var claim in NaturalPotionClaims.Waiting()) {
			if (Writing.Contains(claim.Source) || WorldPotionCustody.Suppresses(claim.Source)) continue;
			var peer = NetworkSession.Peers.Values.FirstOrDefault(peer => Current(peer, claim.Owner));
			if (peer == null) continue;
			if (claim.Stage == NaturalPotionDeliveryStage.Reserved) {
				if (NearReservation(claim, Main.player[peer.Guard.Sender]))
					OfferTo(peer, claim.World, claim.Source, 0);
				continue;
			}
			if (!WorldPotionCustody.RecordsOffer(claim, Journal.Stage.WorldOfferReserved)) {
				if (CanRetrySave(claim)) {
					Writing.Add(claim.Source);
					_ = SaveAndSend(peer, new Ticket(claim.World, claim.Source, claim.Owner, Guid.Empty), claim);
				}
				continue;
			}
			Send(peer, Message.ReceiptQuery, writer => WriteClaim(writer, NaturalPotionWorldCheckpoint.Expect(claim)));
			OfferTo(peer, claim.World, claim.Source, 0);
		}
	}

	private static bool NearReservation(NaturalPotionClaim claim, Player player)
	{
		var at = NoitaScale.ToWorld(claim.Bottle.GetFloat("x"), claim.Bottle.GetFloat("y"));
		return Vector2.DistanceSquared(at, player.Center) <= Pickups.Reach * Pickups.Reach;
	}

	private static void Send(NetworkPeer peer, Message message, Action<BinaryWriter> data) =>
		NetworkSession.Send(peer, Main.netMode == NetmodeID.Server ? PacketKind.PotionToClient : PacketKind.PotionToServer,
			writer => { writer.Write((byte)message); data(writer); });

	private static void WriteTicket(BinaryWriter writer, Ticket ticket)
	{
		writer.Write(ticket.World.ToByteArray()); writer.Write(ticket.Source.ToByteArray());
		writer.Write(ticket.Owner.ToByteArray()); writer.Write(ticket.Id.ToByteArray());
	}

	private static Ticket ReadTicket(BinaryReader reader) =>
		new(Protocol.Guid(reader), Protocol.Guid(reader), Protocol.Guid(reader), Protocol.Guid(reader));

	private static void WriteClaim(BinaryWriter writer, NaturalPotionDiskReader.Claim claim)
	{
		WriteTicket(writer, new(claim.World, claim.Source, claim.Owner, claim.Id));
		writer.Write(Convert.FromHexString(claim.Payload));
		writer.Write(claim.Container.ToByteArray());
		writer.Write(claim.BeforeEpoch.ToByteArray());
	}

	private static NaturalPotionDiskReader.Claim ReadClaim(BinaryReader reader)
	{
		var ticket = ReadTicket(reader);
		return new(ticket.World, ticket.Source, ticket.Owner, ticket.Id, NaturalPotionDiskReader.Stage.MayDeliver,
			Convert.ToHexString(Protocol.Bytes(reader, 32)), Protocol.Guid(reader), Protocol.Guid(reader));
	}
}
