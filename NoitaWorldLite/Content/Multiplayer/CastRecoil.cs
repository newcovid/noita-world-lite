using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Reconciles the wand's local impulse with the authoritative result for the same cast.</summary>
internal static class CastRecoil
{
	private sealed class Stream
	{
		internal uint MotionThrough, LastRecoilInput, LastCheck;
		internal readonly HashSet<uint> Awaiting = new();
		internal HashSet<uint> PendingChecks;
	}

	private static readonly ConditionalWeakTable<NetworkPeer, Stream> Streams = new();
	private static readonly Dictionary<CastInputKey, (Vector2 Requested, Vector2 Applied)> LocalImpulses = new();
	private static readonly Queue<CastInputKey> ImpulseOrder = new();
	internal static uint LocalThrough { get; private set; }

	internal static void Clear()
	{
		Streams.Clear();
		LocalImpulses.Clear();
		ImpulseOrder.Clear();
		LocalThrough = 0;
	}

	internal static void Apply(Player player, CastInputKey key, Vector2 impulse)
	{
		if (impulse == Vector2.Zero || key.Input <= LocalThrough || LocalImpulses.ContainsKey(key)) return;
		var before = CooperativeMovement.Pose(player);
		var applied = NoitaImpulsePlayer.ApplyImpulse(player, impulse);
		LocalImpulses.Add(key, (impulse, applied));
		LocalThrough = key.Input;
		ImpulseOrder.Enqueue(key);
		while (ImpulseOrder.Count > WandUpdateQueue.RetainedResults) LocalImpulses.Remove(ImpulseOrder.Dequeue());
		RuntimeDiagnostics.Observer?.Event("cast_chain_shooter_recoil", new { phase = "predicted", key, impulse, applied, before, after = CooperativeMovement.Pose(player) });
	}

	internal static bool Confirm(DamageOutcome outcome)
	{
		var formal = new Vector2(outcome.ImpulseX, outcome.ImpulseY);
		bool matched = LocalImpulses.Remove(outcome.RecoilCast, out var local) &&
			Vector2.DistanceSquared(formal, local.Requested) <= .0001f;
		if (!matched) NoitaImpulsePlayer.ApplyImpulse(Main.LocalPlayer, formal - local.Applied);
		LocalThrough = Math.Max(LocalThrough, outcome.RecoilCast.Input);
		RuntimeDiagnostics.Observer?.Event("cast_chain_shooter_recoil", new { phase = "received", outcome.Event, key = outcome.RecoilCast,
			matched, local = local.Requested, formal, owner = CooperativeMovement.Pose(Main.LocalPlayer),
			official = new CastPlayerPose(outcome.PositionX, outcome.PositionY, outcome.VelocityX, outcome.VelocityY) });
		return matched;
	}

	internal static void RequestBaseline(CastInputKey key)
	{
		if (LocalImpulses.ContainsKey(key)) NetworkSession.Send(NetworkSession.Client, PacketKind.CastRecoilCheck, key.Write);
	}

	internal static void Receive(NetworkPeer peer, BinaryReader reader)
	{
		var key = CastInputKey.Read(reader);
		Protocol.End(reader);
		if (key.WorldSession != peer.Guard.World.Session || key.ActorSession != peer.Guard.ActorSession)
			throw new InvalidDataException("cast recoil owner");
		var stream = Streams.GetOrCreateValue(peer);
		if (key.Input <= stream.LastCheck || key.Input == stream.LastRecoilInput) return;
		if (NetworkOwnerCasts.TryGetResult(peer, key, out _)) CorrectIfNeeded(peer, stream, key);
		else if (NetworkOwnerCasts.CanDeferRecoil(peer, key) && (stream.PendingChecks ??= new()).Add(key.Input))
			RuntimeDiagnostics.Observer?.Event("cast_chain_recoil_announced", new { key });
	}

	internal static void Resolved(NetworkPeer peer, CastInputKey key)
	{
		if (Streams.TryGetValue(peer, out var stream) && stream.PendingChecks?.Remove(key.Input) == true)
			CorrectIfNeeded(peer, stream, key);
	}

	private static void CorrectIfNeeded(NetworkPeer peer, Stream stream, CastInputKey key)
	{
		if (key.Input <= stream.LastCheck) return;
		stream.LastCheck = key.Input;
		if (key.Input == stream.LastRecoilInput || peer.Damage.Applied < stream.MotionThrough) return;
		var player = Main.player[peer.Guard.Sender];
		if (!player.active || player.dead || player.ghost) return;
		NetworkDamage.Correct(player, player.statLife, recoil: key, ownerOnly: true);
	}

	internal static bool CanTrack(NetworkPeer peer) =>
		!Streams.TryGetValue(peer, out var stream) || stream.Awaiting.Count < WandUpdateQueue.RetainedResults;

	internal static void Issued(NetworkPeer peer, DamageOutcome outcome)
	{
		var stream = Streams.GetOrCreateValue(peer);
		if (outcome.Motion == DamageMotion.WandRecoil) {
			stream.LastRecoilInput = outcome.RecoilCast.Input;
			stream.Awaiting.Add(outcome.Event);
		}
		else {
			stream.MotionThrough = outcome.Event;
			stream.Awaiting.Clear();
		}
		RuntimeDiagnostics.Observer?.Event("cast_chain_motion_authority", new { outcome.Event, kind = outcome.Motion.ToString(),
			key = outcome.RecoilCast, outcome.ImpulseX, outcome.ImpulseY, outcome.PositionX, outcome.PositionY,
			outcome.VelocityX, outcome.VelocityY, outcome.Dead });
	}

	internal static void Acknowledge(NetworkPeer peer, uint id, bool matched)
	{
		if (!Streams.TryGetValue(peer, out var stream)) {
			if (matched) throw new InvalidDataException("unexpected shooter recoil acknowledgement");
			return;
		}
		bool recoil = stream.Awaiting.Remove(id);
		if (matched && !recoil && id > stream.MotionThrough) throw new InvalidDataException("unexpected shooter recoil acknowledgement");
		if (recoil && !matched) stream.MotionThrough = Math.Max(stream.MotionThrough, id);
	}
}
