using System;
using System.IO;
using System.Linq;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Journal = NoitaWorld.Content.Runtime.PotionCustodyJournal;

namespace NoitaWorld.Content.Items;

public sealed partial class MagicStorageCoreInsertion
{
	private bool ClickCore(TileEntity unit, ModItem core)
	{
		if (!_host.EmptyTier(unit)) return false;
		if (Holds(unit) || _host.Items(unit).Count != 0 || !_host.Inspect(core.Item, unit, out _, out _, out _))
			return true;
		if (Main.netMode == NetmodeID.SinglePlayer) return false;
		if (Main.netMode != NetmodeID.MultiplayerClient || !NetworkSession.Ready || !SpellMoveCheckpoint.Available(Main.LocalPlayer))
			return true;
		var player = Main.LocalPlayer;
		if (player.GetModPlayer<MagicStorageCoreRole>().Pending != null || _click != null) return true;
		int slot = player.selectedItem == 58 ? -1 : player.selectedItem;
		if (slot is < -1 or >= 50 || !MagicStorageCoreMark.IsCore(MagicStorageCoreRole.Selected(player, slot))) return true;
		var selected = MagicStorageCoreRole.Selected(player, slot);
		TagCompound source = ItemIO.Save(selected);
		var pending = new Click(Guid.NewGuid(), unit.Position, slot, Guid.NewGuid(), PotionStorageLedger.Digest(source),
			Environment.TickCount64 + 22_000);
		if (Send(NetworkSession.Client, Step.Request, new TagCompound {
			["action"] = pending.Action.ToString("N"), ["x"] = unit.Position.X, ["y"] = unit.Position.Y, ["slot"] = slot,
			["carrier"] = pending.Carrier.ToString("N"), ["source"] = source
		})) _click = pending;
		return true;
	}

	internal void Receive(NetworkPeer peer, BinaryReader reader)
	{
		var step = (Step)reader.ReadByte();
		bool toServer = Main.netMode == NetmodeID.Server;
		if (!Enum.IsDefined(step) || (step is Step.Request or Step.RolePrepared or Step.Resume) != toServer)
			throw new InvalidDataException("Unexpected Core checkpoint direction.");
		var tag = MagicStorageCorePacket.Read(peer, (byte)step, reader);
		if (tag == null) return;
		if (toServer) NetworkSession.QueuePeerAction(peer, () => Safe(() => Server(peer, step, tag)));
		else NetworkSession.QueueClientAction(peer, () => Safe(() => Client(step, tag)));
	}

	private bool Send(NetworkPeer peer, Step step, TagCompound tag) => peer != null && MagicStorageCorePacket.Send(peer,
		Main.netMode == NetmodeID.Server ? PacketKind.MagicCoreToClient : PacketKind.MagicCoreToServer, (byte)step, tag);
	private void Client(Step step, TagCompound tag)
	{
		if (_host == null || !NetworkSession.Ready || Main.gameMenu) return;
		if (step == Step.Declined) {
			if (_click?.Action == MagicStorageCorePlan.Id(tag, "action")) _click = null;
			return;
		}
		var plan = MagicStorageCorePlan.Read(tag);
		var role = Main.LocalPlayer.GetModPlayer<MagicStorageCoreRole>();
		if (step == Step.Offer) {
			if (_click is { } click && click.Action == plan.Action && click.Carrier == plan.Carrier &&
				click.Slot == plan.Slot && click.Where == plan.Where &&
				role.Prepare(plan, click.Item) is { } proof) {
				_click = null;
				Send(NetworkSession.Client, Step.RolePrepared, new() { ["action"] = plan.Action.ToString("N"), ["proof"] = proof });
			}
			return;
		}
		if (role.Finish(plan, step == Step.Inserted) && step == Step.Inserted)
			MagicStorageCoreHost.Success(plan.Where);
	}

	private void Server(NetworkPeer peer, Step step, TagCompound tag)
	{
		if (_host == null || peer.PerkCharacter == Guid.Empty || Main.ActiveWorldFileData is not { IsCloudSave: false } file ||
			TWorld.Instance is not { } world || !Path.IsPathFullyQualified(file.Path ?? "") ||
			(uint)peer.Guard.Sender >= Main.maxPlayers || Main.player[peer.Guard.Sender] is not { active: true } player)
			return;
		Guid id = MagicStorageCorePlan.Id(tag, "action");
		if (step == Step.Request) {
			if (ActorReady(peer) && Begin(peer, player, file, world, id, tag)) return;
			Send(peer, Step.Declined, new() { ["action"] = id.ToString("N") });
			return;
		}
		if (step == Step.Resume) {
			Resume(peer, file, world, MagicStorageCorePlan.Read(tag));
			return;
		}
		if (!_actions.TryGetValue(id, out Move move) || !ReferenceEquals(move.Actor, peer) ||
			move.State != Phase.Offered || !Current(move)) return;
		TagCompound proof = tag.GetCompound("proof");
		if (!Digest(proof.GetString("native")) || !Digest(proof.GetString("sidecar")) || proof.GetInt("slot") != move.Plan.Slot)
			throw new InvalidDataException("The Core role confirmation is invalid.");
		if (!ActorReady(peer) || move.Until <= Environment.TickCount64 || !Before(move) || !_host.Access(player, move.Unit)) {
			move.State = Phase.Cancel;
			return;
		}
		var (binding, log) = ReadWorld(file);
		if (log.State != Journal.ReadState.Valid || Journal.Commit(binding, log,
			move.Plan.Record(Journal.Stage.WorldCorePrepared, Evidence(move.Before, proof))).State != Journal.ReadState.Valid)
			return;
		move.State = Phase.Recover;
		RuntimeDiagnostics.Observer?.Event("magic_core_world_prepared", new { move.Plan.Action, move.Plan.Where.X, move.Plan.Where.Y });
		RecoverApplied(move);
	}

	private static bool ActorReady(NetworkPeer peer) => peer?.Guard.Ready == true && WorldReplication.InteractionReady(peer) &&
		NetworkSession.Peers.TryGetValue(peer.Guard.Sender, out var active) && ReferenceEquals(peer, active);

	private static bool Digest(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
}
