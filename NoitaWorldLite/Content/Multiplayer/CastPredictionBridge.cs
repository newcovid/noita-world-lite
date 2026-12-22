using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Connects the cast simulator and the renderer to the authenticated wand stream.</summary>
internal static class CastPredictionBridge
{
	internal static Action<CastInputKey, CastStatus> Resolved;
	internal static Action Resetting;
	internal static Action<CastEventKey, int, Vector2> ColourReady;
	internal static Action<CastEventKey> Ended;
	internal static Func<CastEventKey, bool> OwnsColour;
	internal static Action<NetworkPeer, NoitaWand, BinaryWriter> WriteCheckpoint;
	internal static Action<Guid, uint, uint, BinaryReader> ReadCheckpoint;
	internal static Action<BinaryReader> TerrainReceived;
	internal static Func<CellWorld> PrivateMatter;
	internal static CastInputKey? CurrentFormal { get; private set; }
	private readonly record struct Lifetime(int Id, CastEventKey Key, bool End, bool Component, uint Frame);
	private readonly record struct ComponentLife(int Id,bool End,uint Frame);
	private sealed class PeerState
	{
		internal readonly List<Lifetime> Lifetimes = new();
		internal readonly Dictionary<uint, int> Open = new();
		internal readonly HashSet<uint> Changed = new();
		internal uint Published;
		internal Guid Held;
		internal ulong Layout;
		internal long CheckpointAt = long.MinValue;
		internal bool RecoveryDue;
	}
	private static readonly ConditionalWeakTable<NetworkPeer, PeerState> Peers = new();
	private static object _castSession = new();
	private static readonly Dictionary<int, CastEventKey> Remote = new();
	private static readonly Dictionary<CastEventKey, int> RemoteByKey = new();
	private static readonly Dictionary<CastEventKey,ComponentLife> Direct = new();
	private static readonly Dictionary<int, CastEventKey> EndedColours = new();
	private static readonly Dictionary<int, uint> EndedThrough = new();
	private static readonly Dictionary<int, Vector2> Colours = new();
	private static TransferPages _checkpoint = new();
	private static long _requestAt = long.MinValue;
	private static Guid _pendingRequestWand;
	private static CastPresentation _feedback = new();
	private static CastPresentation _lateFx = new();
	private sealed class LateFence
	{
		internal uint Tick, Through, StartThrough;
		internal readonly Dictionary<uint, bool> Changes = new();
	}
	private static readonly Queue<LateFence> LateFences = new();
	private static LateFence _tail;
	private static uint _lateTick, _receivedThrough;

	internal static void LateBirth(CastStamp stamp)
	{
		if (stamp == null) return;
		if (Main.netMode == NetmodeID.Server) RetainFuture(stamp.Key);
		else if (Main.netMode == NetmodeID.MultiplayerClient) {
			stamp.Hidden = OwnerCastReconciliation.Abandoned(stamp) || !_lateFx.Claim(stamp, local: true, live: true);
			Diagnostics.RuntimeTestHooks.CastEffectClaim?.Invoke(stamp, true, !stamp.Hidden);
		}
	}

	private static bool CanShowFormal(CastEventKey key, bool foreign) => foreign || OwnerCastRuntime.World?.SuppressesFormalPresentation(key) != true;

	internal static bool FormalLate(CastStamp stamp)
	{
		if (stamp == null) return true;
		bool foreign=ForeignMaterial(NetworkSession.Client,stamp.Key);
		bool show = CanShowFormal(stamp.Key, foreign) &&
			_lateFx.Claim(stamp,local:false,live:true,foreign:foreign);
		Diagnostics.RuntimeTestHooks.CastEffectClaim?.Invoke(stamp, false, show);
		return show;
	}

	internal static void LateColourCommitted(uint tick)
	{
		_lateTick = Math.Max(_lateTick, tick);
		while (LateFences.TryPeek(out var next) && next.Tick <= _lateTick) {
			foreach (var (input, live) in next.Changes) _lateFx.Lifetime(input, live);
			_lateFx.Advance(next.Through);
			LateFences.Dequeue();
		}
		if (LateFences.Count < 128) _tail = null;
		if (EndedThrough.Count != 0) {
			uint displayed = Math.Min(_lateTick, EntityReplica.LastFrameTick);
			foreach (var (id, end) in EndedThrough)
				if (displayed >= end && !Colours.ContainsKey(id)) Gone(id);
		}
	}

	internal static CastStamp Birth(CastEventSite site, bool ownerOnly = false) =>
		site == CastEventSite.Decoration
			? CastEvents.NextDecorationStamp(ownerOnly)
			: CastEvents.Next(site) is { } key ? new(key) { OwnerOnly = ownerOnly } : null;

	internal static bool Local(CastStamp stamp, bool live = false)
	{
		if (stamp == null || Main.netMode != NetmodeID.MultiplayerClient) return true;
		bool show = !OwnerCastReconciliation.Abandoned(stamp) && _feedback.Claim(stamp, local: true, live);
		stamp.Hidden = !show;
		Diagnostics.RuntimeTestHooks.CastEffectClaim?.Invoke(stamp, true, show);
		return show;
	}

	internal static void RetireBranch(IReadOnlySet<CastEventKey> affected)
	{
		// The reconciliation graph already rejects later local callbacks with an abandoned key.
		// Presentation remembers actual claims and cross-owner material identities.
		_feedback.RetireBranch(affected);
		_lateFx.RetireBranch(affected);
		MatterFlightReplica.RetirePresentationBranch(affected);
		if (EndedColours.Count > 0)
			foreach (var (id, key) in EndedColours) if (affected.Contains(key)) { EndedColours.Remove(id); EndedThrough.Remove(id); }
	}
	internal static bool TryFormalColour(CastEventKey key, out int id, out Vector2 position)
	{
		if (RemoteByKey.TryGetValue(key, out id) && Colours.TryGetValue(id, out position))
			return true;
		id = 0; position = default;
		return false;
	}
	internal static bool NeedsStandby(CastStamp stamp)
	{
		if (stamp == null) return false;
		ForeignMaterial(NetworkSession.Client,stamp.Key);
		return _feedback.NeedsStandby(stamp.Key);
	}
	internal static void Standby(CastStamp stamp, Action restore) => _feedback.Standby(stamp.Key, restore);

	internal static bool Formal(CastStamp stamp)
	{
		if (stamp == null) return true;
		bool foreign=ForeignMaterial(NetworkSession.Client,stamp.Key);
		bool show = CanShowFormal(stamp.Key, foreign) &&
			_feedback.Claim(stamp,local:false,foreign:foreign);
		Diagnostics.RuntimeTestHooks.CastEffectClaim?.Invoke(stamp, false, show);
		return show;
	}

	// Other owners may identify the same chemical event only in presentation packets.
	// Entity, terrain, position, damage and resource admission retain their own strict identity checks.
	internal static bool ForeignMaterial(NetworkPeer peer,CastEventKey key)
	{
		if (key.Cast.WorldSession!=peer.Guard.World.Session) throw new InvalidDataException("cast feedback world");
		if (key.Cast.ActorSession==peer.Guard.ActorSession) {
			if (key.Cast.Input>NetworkWands.LastInput) throw new InvalidDataException("cast feedback input");
			return false;
		}
		if (!key.TryPhysicalEffectIdentity(out _)) throw new InvalidDataException("cast feedback owner");
		return true;
	}
	internal static void Predicting(CastInputKey input)
	{
		_feedback.Predicting(input.Input);
		_lateFx.Predicting(input.Input);
		MatterFlightReplica.Predicting(input.Input);
	}

	internal static bool IsOwnerEntity(int id) => Remote.ContainsKey(id);
	internal static void RejectFeedback(CastInputKey key) { _feedback.Reject(key.Input); _lateFx.Reject(key.Input); MatterFlightReplica.Reject(key.Input); }

	/// <summary>Stack scope for synchronous gun actions, including entities loaded from inside gun.lua.</summary>
	internal readonly struct FormalScope : IDisposable
	{
		private readonly CastInputKey? _previous;
		internal FormalScope(CastInputKey key) { _previous = CurrentFormal; CurrentFormal = key; }
		public void Dispose() => CurrentFormal = _previous;
	}

	internal static NoitaEntity.CastRegistration Registration(NoitaEntity entity) =>
		entity?.CastBirth is { } binding && ReferenceEquals(binding.Session, _castSession) ? binding : null;

	internal static bool TryKey(NoitaEntity entity, out CastEventKey key)
	{
		if (Registration(entity) is { } binding) { key = binding.Key; return true; }
		key = default;
		return false;
	}

	internal static NoitaEntity.CastRegistration Bind(NoitaEntity entity, CastEventKey key)
	{
		if (entity == null || !key.Cast.IsValid) return null;
		if (Registration(entity) is { } previous) {
			if (previous.Key != key) throw new InvalidOperationException("cast entity changed causal identity");
			return previous;
		}
		var binding = new NoitaEntity.CastRegistration(key, _castSession);
		entity.CastBirth = binding;
		if (entity.World is SpellWorld world) { world.HoldScriptTime(key.Cast,1); world.BindRegistration(entity,key); world.ObserveLifetime?.Invoke(entity,key,false); }
		QueueLifetime(entity.Id, key, end: false);
		return binding;
	}

	internal static void EndEntity(NoitaEntity entity)
	{
		if (!TryKey(entity, out var key)) return;
		entity.CastBirth = null;
		if (entity.World is SpellWorld world) { world.ObserveLifetime?.Invoke(entity,key,true); world.HoldScriptTime(key.Cast,-1); }
		QueueLifetime(entity.Id, key, end: true);
	}

	internal static void ComponentLifetime(int id,CastEventKey key,bool end,bool retain)
	{
		if (retain) ClockWorld?.HoldScriptTime(key.Cast,end ? -1 : 1);
		QueueLifetime(id,key,end,component:true,retain:retain);
	}
	internal static bool DirectBorn(CastEventKey key) => Direct.ContainsKey(key);
	internal static void CheckDirect(SpellWorld world,NoitaComponent component,CastEventKey key)
	{
		if (world is not OwnerSpellWorld local || !Direct.TryGetValue(key,out var note)) return;
		local.ReceiveDirect(key,note.Id,note.End,note.Frame);
	}
	private static void QueueLifetime(int id, CastEventKey key, bool end,bool component=false,bool retain=true)
	{
		if (Main.netMode != NetmodeID.Server) return;
		foreach (var peer in NetworkSession.Peers.Values) {
			if (peer.Guard.World.Session != key.Cast.WorldSession || peer.Guard.ActorSession != key.Cast.ActorSession) continue;
			var state = Peers.GetOrCreateValue(peer);
			if (component && !retain && end && state.Published>=key.Cast.Input && !state.Open.ContainsKey(key.Cast.Input)) return;
			state.Lifetimes.Add(new(id,key,end,component,(uint)Main.GameUpdateCount));
			if (retain) Retain(state, key.Cast.Input, end ? -1 : 1);
			break;
		}
	}

	internal static void RetainFuture(CastEventKey? key) => RetainFuture(key, 1);
	internal static void ReleaseFuture(CastEventKey? key) => RetainFuture(key, -1);
	internal static bool Finished(NetworkPeer peer, CastInputKey key) => Peers.TryGetValue(peer, out var state) &&
		state.Published >= key.Input && !state.Open.ContainsKey(key.Input);
	internal static bool CanSealMatter(NetworkPeer peer, CastInputKey key, bool sealing) =>
		NetworkWandTrigger.LastResolved(peer) >= key.Input &&
		(Peers.TryGetValue(peer, out var state) ? state.Open.GetValueOrDefault(key.Input) : 0) == (sealing ? 1 : 0);
	private static SpellWorld ClockWorld => Main.netMode==NetmodeID.Server ? TWorld.Instance : OwnerCastRuntime.World;
	private static void RetainFuture(CastEventKey? key, int delta)
	{
		if (key is not { } birth) return;
		ClockWorld?.HoldScriptTime(birth.Cast,delta);
		if (Main.netMode != NetmodeID.Server) return;
		foreach (var peer in NetworkSession.Peers.Values)
			if (peer.Guard.World.Session == birth.Cast.WorldSession && peer.Guard.ActorSession == birth.Cast.ActorSession) {
				Retain(Peers.GetOrCreateValue(peer), birth.Cast.Input, delta);
				break;
			}
	}

	private static void Retain(PeerState state, uint input, int delta)
	{
		int previous = state.Open.GetValueOrDefault(input);
		int count = previous + delta;
		if (count < 0) throw new InvalidOperationException("cast feedback lifetime underflow");
		if (count == 0) state.Open.Remove(input);
		else state.Open[input] = count;
		if (count == 0 || previous == 0) state.Changed.Add(input);
	}

	internal static void FlushFeedback(NetworkPeer peer)
	{
		var state = Peers.GetOrCreateValue(peer);
		uint through = NetworkWandTrigger.LastResolved(peer);
		if (state.Published == through && state.Changed.Count == 0) return;
		var changes = new List<uint>(state.Changed);
		const int max = 2048;
		for (int start = 0; start < changes.Count || start == 0; start += max) {
			int count = Math.Min(max, changes.Count - start);
			uint watermark = start + count == changes.Count ? through : state.Published;
			NetworkSession.Send(peer, PacketKind.CastFeedback, w => {
				w.Write((uint)Main.GameUpdateCount);
				w.Write(watermark);
				w.Write((ushort)count);
				for (int i = start; i < start + count; i++) {
					w.Write(changes[i]); w.Write(state.Open.ContainsKey(changes[i]));
				}
			});
		}
		state.Published = through;
		state.Changed.Clear();
	}

	internal static void ReadFeedback(BinaryReader r, OwnerSpellWorld world)
	{
		uint tick = r.ReadUInt32(), through = r.ReadUInt32(); int count = r.ReadUInt16();
		if (through > NetworkWands.LastInput || count > 2048) throw new InvalidDataException("cast feedback bounds");
		// A slow or missing texture can delay complete views. Coalesce the unsent decisions at the tail.
		// Earlier complete views still advance the other entries in order.
		var late = _tail;
		if (late == null) { late = new() { StartThrough = _receivedThrough }; LateFences.Enqueue(late); if (LateFences.Count == 128) _tail = late; }
		late.Tick = tick; late.Through = through;
		_receivedThrough = through;
		for (int i = 0; i < count; i++) {
			uint input = r.ReadUInt32(); byte live = r.ReadByte();
			if (input == 0 || input > NetworkWands.LastInput || live > 1) throw new InvalidDataException("cast feedback lifetime");
			Runtime.OwnerCastReconciliation.Lifetime(input, live != 0);
			bool keepPresentation = live != 0 || CastOwnerGround.HasPresentation(input);
			_feedback.Lifetime(input, keepPresentation);
			// A root opened and closed entirely within this coalesced interval retires with Through.
			if (!keepPresentation && input > late.StartThrough && late.Changes.GetValueOrDefault(input))
				late.Changes.Remove(input);
			else late.Changes[input] = keepPresentation;
			MatterFlightReplica.Lifetime(input, live != 0);
			world?.ApplyLifetime(input, live != 0, tick);
		}
		Runtime.OwnerCastReconciliation.Advance(through);
		foreach (var item in Direct)
			if (OwnerCastReconciliation.Closed(item.Key.Cast)) Direct.Remove(item.Key);
		foreach (var (id, key) in EndedColours)
			if (!EndedThrough.ContainsKey(id) && Runtime.OwnerCastReconciliation.Closed(key.Cast)) EndedThrough.Add(id, tick);
		_feedback.Advance(through);
		MatterFlightReplica.Advance(through);
		world?.AdvanceReceipts(through);
		LateColourCommitted(_lateTick);
	}

	internal static void ReleaseOwnerPresentation(uint input)
	{
		_feedback.Lifetime(input, false);
		_lateFx.Lifetime(input, false);
		foreach (var transition in LateFences)
			if (transition.Changes.ContainsKey(input)) transition.Changes[input] = false;
	}

	internal static void FlushBirths(NetworkPeer peer)
	{
		if (!Peers.TryGetValue(peer, out var state) || state.Lifetimes.Count == 0) return;
		const int perPacket = 384;
		for (int first = 0; first < state.Lifetimes.Count; first += perPacket) {
			int count = Math.Min(perPacket, state.Lifetimes.Count - first);
			NetworkSession.Send(peer, PacketKind.CastEntityBindings, writer => {
				writer.Write((ushort)count);
				for (int index = first; index < first + count; index++) {
					var change = state.Lifetimes[index];
					// Entity rows keep their original encoding. Zero introduces a direct component fact.
					if (change.Component) writer.Write(0);
					writer.Write(change.End ? -change.Id : change.Id);
					change.Key.Write(writer);
					if (change.Component) writer.Write(change.Frame);
				}
			});
		}
		state.Lifetimes.Clear();
	}

	internal static void ReceiveBindings(BinaryReader reader, OwnerSpellWorld world)
	{
		int count = reader.ReadUInt16();
		if (count is < 1 or > 384) throw new InvalidDataException("cast birth count");
		var guard = NetworkSession.Client.Guard;
		for (int i = 0; i < count; i++) {
			int change = reader.ReadInt32();
			bool component = change==0;
			if (component) change=reader.ReadInt32();
			int id = checked(Math.Abs(change));
			var key = CastEventKey.Read(reader);
			if (id <= 0 || key.Cast.ActorSession != guard.ActorSession || key.Cast.WorldSession != guard.World.Session)
				throw new InvalidDataException("cast birth identity");
			if (component) {
				uint frame=reader.ReadUInt32();
				if (!OwnerCastReconciliation.Closed(key.Cast)) {
					if (Direct.TryGetValue(key,out var prior) && (prior.Id!=id || prior.End && change>0))
						throw new InvalidDataException("cast direct component changed its registered identity");
					Direct[key]=new(id,change<0,frame);
					OwnerCastReconciliation.Born(key);
					world?.ReceiveDirect(key,id,change<0,frame);
				}
				continue;
			}
			if (change < 0) {
				if (!Remote.Remove(id, out var born) || born != key) throw new InvalidDataException("cast entity end identity");
				RemoteByKey.Remove(born);
				// The displayed ordinary entity can still be before the terminal sample.
				if (world?.EndLevitationColour(key, id) != true && OwnsColour?.Invoke(key) == true) EndedColours[id] = key;
				Ended?.Invoke(key);
			}
			else if (Remote.TryGetValue(id, out var old)) {
				if (old != key) throw new InvalidDataException("conflicting cast birth");
			}
			else {
				Remote.Add(id, key);
				RemoteByKey[key] = id;
				OwnerCastReconciliation.Born(key);
				if (Colours.TryGetValue(id, out var at)) NotifyColourReady(world, key, id, at);
			}
		}
		Protocol.End(reader);
	}

	internal static void Arrived(int id, Vector2 at)
	{
		Colours[id] = at;
		if (Remote.TryGetValue(id, out var key)) NotifyColourReady(OwnerCastRuntime.World, key, id, at);
	}

	private static void NotifyColourReady(OwnerSpellWorld world, CastEventKey key, int id, Vector2 at)
	{
		if (world != null && EntityReplica.HasColour(id)) world.TransferLevitationColour(key);
		ColourReady?.Invoke(key, id, at);
	}

	internal static bool OwnsPresentation(int id) => EndedColours.ContainsKey(id) || Remote.TryGetValue(id, out var key) && OwnsColour?.Invoke(key) == true;
	internal static void ReleaseTerminalColour(int id, CastEventKey key)
	{
		if (!EndedColours.TryGetValue(id, out var found) || found != key) return;
		EndedColours.Remove(id);
		EndedThrough.Remove(id);
	}
	internal static void Gone(int id) { Colours.Remove(id); EndedColours.Remove(id); EndedThrough.Remove(id); }

	internal static void RecoverGun(NetworkPeer peer, NoitaWand wand)
	{
		var state = Peers.GetOrCreateValue(peer);
		state.RecoveryDue = true;
		if (state.CheckpointAt == long.MinValue || Environment.TickCount64 - state.CheckpointAt >= 200)
			Checkpoint(peer, wand, true);
	}
	internal static bool HasActiveInput(NetworkPeer peer) => Peers.TryGetValue(peer, out var state) && state.Open.Count > 0;
	internal static void Checkpoint(NetworkPeer peer, NoitaWand wand, bool required = false)
	{
		if (WriteCheckpoint == null || !peer.Guard.Ready || wand == null) return;
		var state = Peers.GetOrCreateValue(peer);
		ulong layout = CastLayout.Fingerprint(wand.State);
		if (!required && state.Held == wand.NetworkId && state.Layout == layout &&
			(!state.RecoveryDue || Environment.TickCount64 - state.CheckpointAt < 200)) return;
		using var data = new MemoryStream();
		using var writer = new BinaryWriter(data);
		writer.Write(wand.NetworkId.ToByteArray());
		writer.Write(wand.NetworkRevision);
		writer.Write(NetworkWandTrigger.LastResolved(peer));
		WriteCheckpoint(peer, wand, writer);
		foreach (var page in TransferPages.Split(Guid.NewGuid(), data.ToArray()))
			NetworkSession.Send(peer, PacketKind.CastCheckpoint, page.Write);
		state.Held = wand.NetworkId;
		state.Layout = layout;
		state.CheckpointAt = Environment.TickCount64;
		state.RecoveryDue = false;
	}

	internal static void InvalidateHeld(NetworkPeer peer, Guid wandId)
	{
		if (peer != null && wandId != Guid.Empty && Peers.TryGetValue(peer, out var state) && state.Held == wandId)
			state.Held = Guid.Empty;
	}

	internal static void InvalidateAnyHeld(NetworkPeer peer)
	{
		if (peer != null && Peers.TryGetValue(peer, out var state))
			state.Held = Guid.Empty;
	}

	internal static void DeferCheckpointRequest(Guid wand)
	{
		if (NetworkSession.Ready && wand != Guid.Empty)
			_pendingRequestWand = wand;
	}

	internal static void RequestCheckpoint(Guid wand)
	{
		if (!NetworkSession.Ready || wand == Guid.Empty) return;
		long now = Environment.TickCount64;
		if (_requestAt != long.MinValue && now - _requestAt < 250) {
			_pendingRequestWand = wand;
			return;
		}
		_pendingRequestWand = Guid.Empty;
		_requestAt = now;
		NetworkSession.Send(NetworkSession.Client, PacketKind.CastCheckpointRequest, w => w.Write(wand.ToByteArray()));
	}

	internal static void FlushPendingCheckpointRequest()
	{
		if (_pendingRequestWand == Guid.Empty) return;
		if (Main.LocalPlayer?.HeldItem?.ModItem is NoitaWand held && held.NetworkId == _pendingRequestWand)
			RequestCheckpoint(_pendingRequestWand);
		else
			_pendingRequestWand = Guid.Empty;
	}

	internal static void ReceiveCheckpointRequest(NetworkPeer peer, BinaryReader reader)
	{
		var id = Protocol.Guid(reader);
		Protocol.End(reader);
		if (Main.player[peer.Guard.Sender].HeldItem.ModItem is NoitaWand wand && wand.NetworkId == id)
			RecoverGun(peer, wand);
	}

	internal static void ReceiveCheckpoint(BinaryReader reader)
	{
		var page = TransferPages.Page.Read(reader);
		Protocol.End(reader);
		if (_checkpoint.Accept(page, Environment.TickCount64) is not { } bytes) return;
		using var packet = Protocol.Reader(bytes);
		Guid wand = Protocol.Guid(packet);
		uint revision = packet.ReadUInt32(), applied = packet.ReadUInt32();
		if (wand == Guid.Empty) throw new InvalidDataException("wand checkpoint");
		if (wand == _pendingRequestWand) _pendingRequestWand = Guid.Empty;
		if (ReadCheckpoint != null) {
			ReadCheckpoint(wand, revision, applied, packet);
			Protocol.End(packet);
		}
	}

	internal static void Clear()
	{
		CastHandleExceptions.Reset();
		CurrentFormal = null;
		_castSession = new();
		Peers.Clear();
		Remote.Clear(); RemoteByKey.Clear(); Direct.Clear();
		EndedColours.Clear();
		EndedThrough.Clear();
		Colours.Clear();
		_checkpoint = new();
		_requestAt = long.MinValue;
		_pendingRequestWand = Guid.Empty;
		_feedback = new();
		_lateFx = new(); LateFences.Clear(); _lateTick = _receivedThrough = 0; _tail = null;
		Resetting?.Invoke();
	}
}
