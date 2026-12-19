using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Observers follow reported cooperative movement only after its shared foreground is present.</summary>
internal static class CastMovementReplica
{
	private const int CatchUpStep = 12;
	private readonly record struct Pose(uint Actor, CastPlayerPose Body, uint Epoch = 0);
	private enum Mode : byte { Forget, Follow, Release }
	private readonly record struct Published(byte Slot, Pose Pose, Mode State, uint GroundBatch = 0);
	private readonly record struct Received(ulong Frame, Pose Pose, bool Active);
	private readonly record struct Shown(ulong Frame, CastPlayerPose Body, bool Active);
	private sealed class Delivery
	{
		internal readonly Dictionary<byte, Pose> Sent = new();
		internal readonly List<Published> Pending = new();
	}
	private static readonly Dictionary<byte, Pose> Current = new();
	private static readonly ConditionalWeakTable<NetworkPeer, Delivery> Deliveries = new();
	private static readonly Received[] Remote = new Received[255];
	private static readonly Shown[] ShownBodies = new Shown[255];
	private static readonly (uint Actor, uint Epoch)[] Sealed = new (uint, uint)[255];
	private static readonly Dictionary<byte, (ulong Frame, Published Update)> Waiting = new();

	internal static void Capture(NetworkPeer[] peers)
	{
		Current.Clear();
		if (peers.Length < 2) return;
		foreach (var source in peers) {
			byte slot = (byte)source.Guard.Sender;
			if (Main.player[slot] is not { active: true, dead: false, ghost: false } p ||
				!CooperativeMovement.Owns(source)) continue;
			Current[slot] = new(source.Guard.ActorSession, CooperativeMovement.Pose(p), CooperativeMovement.Epoch(source));
		}
	}

	internal static void Send(NetworkPeer peer)
	{
		if (!Deliveries.TryGetValue(peer, out var state) && Current.Count == 0 || !WorldReplication.CastReady(peer)) return;
		state ??= Deliveries.GetOrCreateValue(peer);
		var pending = state.Pending;
		ChunkRect view = WorldReplication.Interest(peer);
		bool Wants(byte slot) {
			if (slot == peer.Guard.Sender) return false;
			const int size = CellChunk.Size * WorldScale.WorldPixelsPerNoitaPixel;
			var at = Main.player[slot].Center;
			return view.Contains(new((ushort)(Math.Max(0, at.X) / size), (ushort)(Math.Max(0, at.Y) / size)));
		}
		ulong frame = Main.GameUpdateCount;
		foreach (var (slot, prior) in state.Sent) {
			if (Current.ContainsKey(slot)) continue;
			bool present = NetworkSession.Peers.GetValueOrDefault(slot)?.Guard.ActorSession == prior.Actor &&
				Main.player[slot] is { active: true, dead: false, ghost: false };
			var final = present ? CooperativeMovement.Pose(Main.player[slot]) : default;
			pending.Add(new(slot, new(prior.Actor, final), present ? Mode.Release : Mode.Forget));
			state.Sent.Remove(slot);
		}
		foreach (var (slot, pose) in Current) {
			if (slot == peer.Guard.Sender) continue;
			bool near = Wants(slot);
			bool sameActor = state.Sent.TryGetValue(slot, out var last) && last.Actor == pose.Actor;
			bool tracked = sameActor && last.Epoch == pose.Epoch;
			int cadence = near ? 2 : 30;
			if (tracked && (frame % (ulong)cadence != 0 || pose == last)) continue;
			var source = NetworkSession.Peers[slot];
			var player = Main.player[slot];
			var from = sameActor && last.Epoch >= CooperativeMovement.RequiredEpoch(source) ? last.Body : pose.Body;
			if (!CastOwnerGround.SettledThrough(source, CooperativeMovement.GroundThrough(source)) ||
				!CooperativeMovement.GroundSent(peer, view, from, pose.Body, player.width, player.height, out uint groundBatch))
				continue;
			pending.Add(new(slot, pose, Mode.Follow, groundBatch));
			state.Sent[slot] = pose;
		}
		if (pending.Count == 0) return;
		NetworkSession.Send(peer, PacketKind.CastObserverMotion, writer => {
			writer.Write(frame);
			writer.Write((byte)pending.Count);
			foreach (var update in pending) {
				writer.Write(update.Slot);
				writer.Write(update.Pose.Actor);
				writer.Write((byte)update.State);
				if (update.State != Mode.Forget) {
					update.Pose.Body.Write(writer);
					writer.Write(update.Pose.Epoch);
					writer.Write(update.GroundBatch);
				}
			}
		});
		pending.Clear();
	}

	internal static void Receive(BinaryReader reader)
	{
		ulong frame = reader.ReadUInt64();
		int count = reader.ReadByte();
		var batch = new Published[count];
		Span<bool> seen = stackalloc bool[255];
		seen.Clear();
		for (int i = 0; i < count; i++) {
			byte slot = reader.ReadByte();
			uint actor = reader.ReadUInt32();
			var state = (Mode)reader.ReadByte();
			if (slot == 255 || slot == Main.myPlayer || actor == 0 || seen[slot] || state > Mode.Release)
				throw new InvalidDataException("cast observer movement");
			seen[slot] = true;
			batch[i] = state == Mode.Forget ? new(slot, new(actor, default), state) :
				new(slot, new(actor, CastPlayerPose.Read(reader), reader.ReadUInt32()), state, reader.ReadUInt32());
		}
		Protocol.End(reader);
		foreach (var update in batch) {
			byte slot = update.Slot;
			var old = Remote[slot];
			var seal = Sealed[slot];
			if (old.Frame >= frame || update.State != Mode.Follow && old.Pose.Actor != update.Pose.Actor ||
				update.State == Mode.Follow && seal.Actor == update.Pose.Actor && seal.Epoch > update.Pose.Epoch) continue;
			uint ground = update.GroundBatch;
			if (Waiting.TryGetValue(slot, out var pending)) {
				if (pending.Frame >= frame) continue;
				if (update.State == Mode.Follow && pending.Update.Pose.Actor == update.Pose.Actor)
					ground = Math.Max(ground, pending.Update.GroundBatch);
				Waiting.Remove(slot);
			}
			if (ground != 0 && !HasGround(ground)) Waiting[slot] = (frame, update with { GroundBatch = ground });
			else Apply(frame, update);
		}
	}

	private static bool HasGround(uint batch) => NetworkSession.Replica?.Revision >= batch;

	internal static void ApplyPending()
	{
		foreach (var (slot, pending) in Waiting) {
			if (!HasGround(pending.Update.GroundBatch)) continue;
			Waiting.Remove(slot);
			Apply(pending.Frame, pending.Update);
		}
	}

	private static void Apply(ulong frame, Published update)
	{
		var (slot, pose, state, groundBatch) = update;
		var old = Remote[slot];
		bool following = state == Mode.Follow;
		bool continuing = following && old.Active && old.Pose.Actor == pose.Actor;
		if (!continuing || !ShownBodies[slot].Active)
			ShownBodies[slot] = following ? new(Main.GameUpdateCount, continuing ? old.Pose.Body : pose.Body, true) : default;
		Remote[slot] = new(frame, pose, following);
		if ((following || state == Mode.Release && old.Active) && Main.player[slot] is { active: true, dead: false, ghost: false } p)
			CooperativeMovement.Apply(p, Sample(slot, Remote[slot]));
		RuntimeDiagnostics.Observer?.Event("cast_chain_observer_pose", new { slot, pose.Actor, pose.Epoch, frame, state, groundBatch,
			appliedGroundBatch = NetworkSession.Replica?.Revision, body = pose.Body });
	}

	internal static bool ReadNativeControls(On_MessageBuffer.orig_GetData orig, MessageBuffer buffer, int start, int length, out int messageType)
	{
		messageType = 0;
		if (buffer.whoAmI != 256 || length < 2 || buffer.readBuffer[start] != MessageID.PlayerControls) return false;
		int slot = buffer.readBuffer[start + 1];
		if (slot == 255 || slot == Main.myPlayer || Main.player[slot] is not { active: true } player) return false;
		var before = CooperativeMovement.Pose(player);
		try { orig(buffer, start, length, out messageType); }
		finally { CooperativeMovement.Apply(player, before); }
		return true;
	}

	internal static bool TryPose(int slot, out CastPlayerPose pose)
	{
		var current = Remote[slot];
		pose = Sample(slot, current);
		return current.Active;
	}

	private static CastPlayerPose Sample(int slot, Received current)
	{
		var to = current.Pose.Body;
		ref var shown = ref ShownBodies[slot];
		if (!current.Active || !shown.Active) return to;
		ulong frame = Main.GameUpdateCount;
		if (frame > shown.Frame) {
			var from = shown.Body;
			float gap = Math.Max(Math.Abs(to.X - from.X), Math.Abs(to.Y - from.Y));
			float step = Math.Max(CatchUpStep, Math.Max(Math.Abs(to.VX), Math.Abs(to.VY)));
			// A foreground receipt can release several ordinary reports at once. They share
			// one movement allowance from the body actually shown on the last update.
			float allowance = step * (frame - shown.Frame);
			if (gap > allowance) {
				float portion = allowance / gap;
				to = to with { X = MathHelper.Lerp(from.X, to.X, portion), Y = MathHelper.Lerp(from.Y, to.Y, portion) };
			}
			shown = new(frame, to, true);
		}
		return shown.Body with { VX = to.VX, VY = to.VY };
	}

	internal static void NativeIdentityChanged(int slot)
	{
		if (slot is < 0 or >= 255) return;
		Remote[slot] = Remote[slot] with { Active = false };
		ShownBodies[slot] = default;
		Waiting.Remove((byte)slot);
	}

	internal static void Seal(byte slot, uint actor, uint epoch)
	{
		var old = Sealed[slot];
		if (old.Actor == actor && old.Epoch >= epoch) return;
		Sealed[slot] = (actor, epoch);
		if (Waiting.TryGetValue(slot, out var pending) && pending.Update.Pose.Actor == actor && pending.Update.Pose.Epoch < epoch)
			Waiting.Remove(slot);
	}

	internal static void Clear()
	{
		Current.Clear();
		Deliveries.Clear();
		Array.Clear(Remote);
		Array.Clear(ShownBodies);
		Array.Clear(Sealed);
		Waiting.Clear();
	}
}
