using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Multiplayer;

internal sealed partial class CooperativeMovement
{
	internal static void PredictHookPull(HookPullMotion motion)
	{
		if (!ClientOwns || Main.gameMenu || !Alive(Main.LocalPlayer) || !HookOwner(NetworkSession.Client, motion.Event.Cast)) return;
		bool resolved = NetworkWandTrigger.TryGetLocalResult(motion.Event.Cast, out var status);
		if (resolved && status != CastStatus.Accepted) return;
		var track = Tracks.GetOrCreateValue(NetworkSession.Client);
		if ((track.HookPulls ??= new()).Predict(motion, resolved, Main.GameUpdateCount)) ApplyPredictedHookPull(track, motion);
	}

	private static void ResolveHookPulls(CastInputKey input, CastStatus status)
	{
		if (!ClientOwns || !Tracks.TryGetValue(NetworkSession.Client, out var track) || track.HookPulls is not { } history) return;
		bool accepted = status == CastStatus.Accepted && !Main.gameMenu && Alive(Main.LocalPlayer);
		foreach (var motion in history.Awaiting(input))
			if (history.Resolve(motion.Event, accepted && OwnerCastRuntime.World?.UsesLocalPresentation(motion.Event) == true, Main.GameUpdateCount))
				ApplyPredictedHookPull(track, motion);
	}

	private static void ApplyPredictedHookPull(Track track, HookPullMotion motion)
	{
		ApplyHookVelocity(Main.LocalPlayer, motion);
		track.HookPulls?.ObserveOwner(BodyOf(Main.LocalPlayer));
		track.NeedsReport = true;
		ObserveHookPull("predicted", Main.LocalPlayer, motion, track.Epoch, true);
	}

	internal static HookPullBody BodyOf(Player player) => new(
		new(player.position.X / NoitaScale.Px, player.position.Y / NoitaScale.Px),
		new((player.position.X + player.width) / NoitaScale.Px, (player.position.Y + player.height) / NoitaScale.Px));

	internal static void PublishHookPull(Player player, HookPullMotion motion)
	{
		if (Main.netMode != NetmodeID.Server || !Alive(player) ||
			NetworkSession.Peers.GetValueOrDefault(player.whoAmI) is not { } peer || !Owns(peer) || !HookOwner(peer, motion.Event.Cast)) return;
		Seal(player.whoAmI);
		uint epoch = Epoch(peer);
		ApplyHookVelocity(player, motion);
		var receipt = new HookPullReceipt(epoch, motion);
		// The owner must learn the new epoch and the velocity disposition in the same message.
		NetworkSession.Send(peer, PacketKind.HookPull, receipt.Write);
		PublishEpoch(peer, includeOwner: false);
		ObserveHookPull("formal", player, motion, epoch, true);
	}

	internal static void ReceiveHookPull(NetworkPeer peer, BinaryReader reader)
	{
		var receipt = HookPullReceipt.Read(reader);
		var motion = receipt.Motion;
		if (!ClientOwns || !ReferenceEquals(peer, NetworkSession.Client) || !HookOwner(peer, motion.Event.Cast) ||
			motion.Event.Cast.Input > NetworkWands.LastInput) throw new InvalidDataException("hook pull owner");
		var track = Tracks.GetOrCreateValue(peer);
		if (!receipt.Advances(track.Epoch)) return;
		Player player = Main.LocalPlayer;
		bool live = !Main.gameMenu && Alive(player);
		HookPullBody? body = live ? BodyOf(player) : null;
		var resolution = (track.HookPulls ??= new()).Confirm(motion, body);
		bool write = resolution == HookPullResolution.Apply && live;
		if (write) ApplyHookVelocity(player, motion);
		track.Epoch = receipt.Epoch;
		track.NeedsReport = true;
		ObserveHookPull(resolution.ToString(), player, motion, track.Epoch, write);
	}

	internal static void SupersedeHookPull(Player player)
	{
		if (ClientOwns && player.whoAmI == Main.myPlayer && Tracks.TryGetValue(NetworkSession.Client, out var track))
			track.HookPulls?.Supersede();
	}

	private static bool HookOwner(NetworkPeer peer, CastInputKey input) =>
		input.WorldSession == peer.Guard.World.Session && input.ActorSession == peer.Guard.ActorSession;

	private static void ApplyHookVelocity(Player player, HookPullMotion motion) =>
		NoitaImpulsePlayer.SetVelocity(player, NoitaScale.VelToWorld(new Vector2(motion.Velocity.X, motion.Velocity.Y)));

	private static void ObserveHookPull(string stage, Player player, HookPullMotion motion, uint epoch, bool wrote) =>
		RuntimeDiagnostics.Observer?.Event("cast_chain_hook_pull", new { stage, motion, epoch, wrote, host = Pose(player) });
}
